using System.Diagnostics;
using System.Text;
using NestDeck.Ssh;

namespace NestDeck.Ssh.Tests;

[TestClass]
public sealed class CompletionStartupTests
{
    private const string LegacyPromptCondition =
        "if ((BASH_VERSINFO[0] < 5 || (BASH_VERSINFO[0] == 5 && BASH_VERSINFO[1] == 0))); then";

    [TestMethod]
    [Timeout(15000)]
    public async Task StartupScript_EmitsOsc133AndPreservesPromptHooks()
    {
        var result = await RunHookScriptAsync(forceLegacyStringBranch: false);

        Assert.AreEqual(1, result.Status);
        StringAssert.Contains(result.Output, "\u001b]133;A\aUSER> \u001b]133;B\a");
        StringAssert.Contains(result.Output, "PS0=\u001b]133;C\a\n");
        StringAssert.Contains(result.Output, "\u001b]133;D;1\a");
        StringAssert.Contains(result.Output, "USERHOOK\n");
        StringAssert.Contains(result.Output, "COUNT=1\n");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task StartupScript_LegacyStringPromptPreservesScalarPromptCommand()
    {
        var result = await RunHookScriptAsync(forceLegacyStringBranch: true);

        Assert.AreEqual(1, result.Status);
        StringAssert.Contains(result.Output, "declare -- PROMPT_COMMAND=");
        StringAssert.Contains(result.Output, "\u001b]133;A\aUSER> \u001b]133;B\a");
        StringAssert.Contains(result.Output, "PS0=\u001b]133;C\a\n");
        StringAssert.Contains(result.Output, "\u001b]133;D;1\a");
        StringAssert.Contains(result.Output, "USERHOOK\n");
        StringAssert.Contains(result.Output, "COUNT=1\n");
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task StartupScript_ToleratesNounsetAndMissingPromptCommand()
    {
        foreach (var legacy in new[] { false, true })
        {
            var result = await RunHookScriptAsync(
                forceLegacyStringBranch: legacy,
                nounset: true,
                unsetPromptCommand: true);

            Assert.AreEqual(1, result.Status);
            StringAssert.Contains(result.Output, "\u001b]133;A\aUSER> \u001b]133;B\a");
            StringAssert.Contains(result.Output, "PS0=\u001b]133;C\a\n");
            StringAssert.Contains(result.Output, "\u001b]133;D;1\a");
            StringAssert.Contains(result.Output, "COUNT=1\n");
        }
    }

    private static async Task<(int Status, string Output)> RunHookScriptAsync(
        bool forceLegacyStringBranch,
        bool nounset = false,
        bool unsetPromptCommand = false)
    {
        var bash = FindBashExecutable();
        if (bash is null)
        {
            Assert.Inconclusive("Bash 4.4 or newer is required to execute the completion startup script.");
        }

        var hookStart = SshSession.CompletionStartup.IndexOf(
            "if ((BASH_VERSINFO[0]",
            StringComparison.Ordinal);
        Assert.IsTrue(hookStart >= 0, "The completion hook block was not found.");
        var hookScript = SshSession.CompletionStartup[hookStart..];
        if (forceLegacyStringBranch)
        {
            Assert.IsTrue(
                hookScript.Contains(LegacyPromptCondition, StringComparison.Ordinal),
                "The Bash 4.4 to 5.0 PROMPT_COMMAND branch was not found.");
            hookScript = hookScript.Replace(
                LegacyPromptCondition,
                "if true; then",
                StringComparison.Ordinal);
        }

        var directory = Path.Combine(
            Path.GetTempPath(),
            $"remote-completion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var hookPath = Path.Combine(directory, "hooks.sh");
        await File.WriteAllTextAsync(hookPath, hookScript, new UTF8Encoding(false));
        try
        {
            var driver = "__user_prompt_hook() { printf 'USERHOOK\\n'; }\n" +
                         (unsetPromptCommand ? string.Empty : "PROMPT_COMMAND='__user_prompt_hook'\n") +
                         (nounset ? "set -u\n" : string.Empty) + """
                PS1='USER> '
                source "$1"
                false
                __remote_completion_keep
                __user_prompt_hook
                true
                __remote_completion_prompt
                status=$?
                printf '\nSTATUS=%s\n' "$status"
                printf 'PS1=%s\n' "${PS1@P}"
                printf 'PS0=%s\n' "$PS0"
                count=0
                for item in "${PROMPT_COMMAND[@]}"; do
                    [[ $item == *__remote_completion_prompt* ]] && ((count++))
                done
                printf 'COUNT=%s\n' "$count"
                source "$1" >/dev/null
                count=0
                for item in "${PROMPT_COMMAND[@]}"; do
                    [[ $item == *__remote_completion_prompt* ]] && ((count++))
                done
                printf 'COUNT_AFTER_SOURCE=%s\n' "$count"
                declare -p PROMPT_COMMAND
                """;

            var startInfo = new ProcessStartInfo(bash)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            startInfo.ArgumentList.Add("--noprofile");
            startInfo.ArgumentList.Add("--norc");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(driver);
            startInfo.ArgumentList.Add("remote-completion-test");
            startInfo.ArgumentList.Add(hookPath);

            using var process = Process.Start(startInfo)
                ?? throw new AssertFailedException("Bash could not be started.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            var output = await outputTask;
            var error = await errorTask;
            Assert.AreEqual(0, process.ExitCode, $"Bash failed: {error}");

            var status = ExtractInt(output, "STATUS=");
            Assert.AreEqual(
                "COUNT_AFTER_SOURCE=1\n",
                ExtractLine(output, "COUNT_AFTER_SOURCE="),
                "Sourcing the startup script twice installed duplicate prompt hooks.");
            return (status, output);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static int ExtractInt(string output, string prefix)
    {
        var line = ExtractLine(output, prefix);
        StringAssert.StartsWith(line, prefix);
        return int.Parse(
            line[prefix.Length..].Trim(),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string ExtractLine(string output, string prefix)
    {
        var index = output.LastIndexOf(prefix, StringComparison.Ordinal);
        Assert.IsTrue(index >= 0, $"Missing '{prefix}' in Bash output: {output}");
        var end = output.IndexOf('\n', index);
        return end < 0 ? output[index..] : output[index..(end + 1)];
    }

    private static string? FindBashExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("REMOTE_BASH_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                candidates.Add(Path.Combine(programFiles, "Git", "bin", "bash.exe"));
                candidates.Add(Path.Combine(programFiles, "Git", "usr", "bin", "bash.exe"));
            }
        }
        else
        {
            candidates.Add("/bin/bash");
            candidates.Add("/usr/bin/bash");
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
