using NestDeck.Core.Connections;

namespace NestDeck.Ssh;

public sealed partial class SshSession
{
    private const string CompletionShellProbeMarker = "remote-completion-bash";
    private const string CompletionShellProbeCommand =
        "case \"$SHELL\" in */bash) " +
        "[ -x /bin/bash ] && [ -d /dev/fd ] && " +
        "/bin/bash -c '(( BASH_VERSINFO[0] > 4 || (BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] >= 4) ))' && " +
        "printf '\\n%s\\n' " + CompletionShellProbeMarker + ";; " +
        "esac";
    private readonly Lock _completionShellProbeGate = new();
    private Task<bool>? _completionShellProbe;
    private int _completionShellRejected;

    internal const string CompletionStartup = """
        [[ ! -r /etc/profile ]] || source /etc/profile
        for __remote_profile in "$HOME/.bash_profile" "$HOME/.bash_login" "$HOME/.profile"; do
            if [[ -r $__remote_profile ]]; then
                source "$__remote_profile"
                break
            fi
        done
        unset __remote_profile

        if ((BASH_VERSINFO[0] < 4 || (BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] < 4))) ||
           [[ -v PROMPT_COMMAND && ${PROMPT_COMMAND@a} == *[Ar]* ]] ||
           [[ -v PS0 && ${PS0@a} == *r* ]] ||
           [[ -v PS1 && ${PS1@a} == *r* ]]; then
            printf '\033]9;remote-completion-ready\007'
            return
        fi
        __remote_completion_keep() { __remote_status=$?; return "$__remote_status"; }
        __remote_completion_prompt() {
            local LC_ALL=C path= char i
            for ((i = 0; i < ${#PWD}; i++)); do
                char=${PWD:i:1}
                case "$char" in
                    [a-zA-Z0-9._~/-]) path+=$char ;;
                    *) printf -v path '%s%%%02X' "$path" "'$char" ;;
                esac
            done
            printf '\033]133;D;%d\007\033]7;file://%s\007' "$__remote_status" "$path"
            case ${PS1-} in
                *'133;A'*'133;B'*) ;;
                *) PS1='\[\033]133;A\007\]'"${PS1-}"'\[\033]133;B\007\]' ;;
            esac
            return "$__remote_status"
        }
        if [[ "${PROMPT_COMMAND[*]-}" != *'__remote_completion_prompt'* ]]; then
            # PROMPT_COMMAND is a string through Bash 5.0 and an indexed array from 5.1.
            if ((BASH_VERSINFO[0] < 5 || (BASH_VERSINFO[0] == 5 && BASH_VERSINFO[1] == 0))); then
                PROMPT_COMMAND=$'__remote_completion_keep\n'"${PROMPT_COMMAND-}"$'\n__remote_completion_prompt'
            else
                PROMPT_COMMAND=(__remote_completion_keep ${PROMPT_COMMAND[@]+"${PROMPT_COMMAND[@]}"} __remote_completion_prompt)
            fi
            PS0=$'\033]133;C\007'"${PS0-}"
        fi
        printf '\033]9;remote-completion-ready\007'
        """;

    private static readonly string CompletionShellCommand =
        "if [ -d /dev/fd ] && [ -x /bin/bash ]; then\n" +
        "exec /bin/bash --noprofile --rcfile /dev/fd/3 -i 3<<'__REMOTE_COMPLETION_RC__'\n" +
        CompletionStartup.ReplaceLineEndings("\n") + "\n" +
        "__REMOTE_COMPLETION_RC__\n" +
        "else\n" +
        "exec \"${SHELL:-/bin/sh}\" -l\n" +
        "fi";

    private async ValueTask<ISshTerminalChannel> OpenTerminalWithCompletionAsync(
        PtySize size,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _completionShellRejected) == 0 &&
            await GetCompletionShellProbeAsync()
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false))
        {
            try
            {
                return await OpenTerminalAsync(size, CompletionShellCommand, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HostConnectionException exception)
                when (exception.Error == HostConnectionError.Configuration)
            {
                Interlocked.Exchange(ref _completionShellRejected, 1);
            }
        }

        return await OpenTerminalAsync(size, command: null, cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<bool> GetCompletionShellProbeAsync()
    {
        lock (_completionShellProbeGate)
        {
            return _completionShellProbe ??= ProbeCompletionShellAsync();
        }
    }

    private async Task<bool> ProbeCompletionShellAsync()
    {
        try
        {
            var result = await RunCommandAsync(
                    CompletionShellProbeCommand,
                    TimeSpan.FromSeconds(2),
                    CancellationToken.None)
                .ConfigureAwait(false);
            var output = result.StandardOutput.AsSpan().TrimEnd();
            return result.ExitStatus == 0 && !result.Truncated &&
                   output[(output.LastIndexOf('\n') + 1)..].SequenceEqual(CompletionShellProbeMarker);
        }
        catch (HostConnectionException exception)
            when (exception.Error is HostConnectionError.Protocol or HostConnectionError.Timeout
                or HostConnectionError.Configuration)
        {
            return false;
        }
    }
}
