using System.Diagnostics;
using System.Text;
using NestDeck.Core.Security;
using NestDeck.Security;

namespace NestDeck.Security.Tests;

[TestClass]
public sealed class SecretStoreTests
{
    [TestMethod]
    public void SecretMaterial_CopiesAreIndependent()
    {
        var original = SecretMaterial.FromString("original-secret");
        var copy = original.Copy();
        try
        {
            var bytes = original.CopyBytes();
            bytes[0] = (byte)'X';

            Assert.AreEqual("original-secret", original.CopyAsString());
            Assert.AreEqual("original-secret", copy.CopyAsString());

            original.Dispose();

            Assert.AreEqual("original-secret", copy.CopyAsString());
            Assert.ThrowsExactly<ObjectDisposedException>(() => original.CopyBytes());
        }
        finally
        {
            original.Dispose();
            copy.Dispose();
        }
    }

    [TestMethod]
    public void HostSecretReferences_EnforcesCanonicalHostAndPurpose()
    {
        var hostId = Guid.NewGuid();
        var secretId = Guid.NewGuid();
        var login = HostSecretReferences.CreateSshLogin(hostId, secretId);
        var passphrase = HostSecretReferences.CreateSshPrivateKeyPassphrase(hostId, secretId);

        Assert.AreEqual($"ssh/{hostId:N}/login/{secretId:N}", login.Value);
        Assert.AreEqual($"ssh/{hostId:N}/key-passphrase/{secretId:N}", passphrase.Value);
        Assert.IsTrue(HostSecretReferences.IsSshSecretReference(login.Value));
        Assert.IsTrue(HostSecretReferences.IsSshSecretReference(passphrase.Value));
        Assert.IsFalse(HostSecretReferences.IsSshSecretReference(login.Value.ToUpperInvariant()));
        Assert.IsFalse(HostSecretReferences.IsSshSecretReference(
            $"ssh/{hostId:N}/unknown/{secretId:N}"));
        Assert.IsFalse(HostSecretReferences.IsSshSecretReference("legacy/login"));
        Assert.IsTrue(HostSecretReferences.TryGetSshLogin(hostId, login.Value, out var parsedLogin));
        Assert.AreEqual(login, parsedLogin);
        Assert.IsTrue(HostSecretReferences.TryGetSshPrivateKeyPassphrase(
            hostId,
            passphrase.Value,
            out var parsedPassphrase));
        Assert.AreEqual(passphrase, parsedPassphrase);

        Assert.IsFalse(HostSecretReferences.TryGetSshLogin(hostId, passphrase.Value, out _));
        Assert.IsFalse(HostSecretReferences.TryGetSshPrivateKeyPassphrase(
            hostId,
            login.Value,
            out _));
        Assert.IsFalse(HostSecretReferences.TryGetSshLogin(
            Guid.NewGuid(),
            login.Value,
            out _));
        Assert.IsFalse(HostSecretReferences.TryGetSshLogin(
            hostId,
            login.Value.ToUpperInvariant(),
            out _));
        Assert.IsFalse(HostSecretReferences.TryGetSshLogin(hostId, "legacy/login", out _));
        Assert.ThrowsExactly<ArgumentException>(
            () => HostSecretReferences.CreateSshLogin(Guid.Empty, secretId));
        Assert.ThrowsExactly<ArgumentException>(
            () => HostSecretReferences.CreateSshLogin(hostId, Guid.Empty));
    }

    [TestMethod]
    public void HostSecretReferences_RdpLoginIsLoginOnlyAndNotSsh()
    {
        var hostId = Guid.NewGuid();
        var secretId = Guid.NewGuid();
        var login = HostSecretReferences.CreateRdpLogin(hostId, secretId);

        Assert.AreEqual($"rdp/{hostId:N}/login/{secretId:N}", login.Value);
        Assert.IsTrue(HostSecretReferences.IsHostSecretReference(login.Value));
        Assert.IsFalse(HostSecretReferences.IsSshSecretReference(login.Value));
        Assert.IsTrue(HostSecretReferences.TryGetRdpLogin(hostId, login.Value, out var parsedLogin));
        Assert.AreEqual(login, parsedLogin);
        Assert.IsFalse(HostSecretReferences.TryGetRdpLogin(
            hostId,
            $"rdp/{hostId:N}/key-passphrase/{secretId:N}",
            out _));
        Assert.IsFalse(HostSecretReferences.TryGetSshLogin(hostId, login.Value, out _));
    }

    [TestMethod]
    public void SystemSecretStore_StorageKeysStayInTheRemoteNamespace()
    {
        var reference = new SecretReference("ssh/example/login/example");

        Assert.AreEqual(
            "Remote/ssh/example/login/example",
            SystemSecretStore.GetStorageKey(reference));
        Assert.ThrowsExactly<ArgumentNullException>(
            () => SystemSecretStore.GetStorageKey(default));
    }

    [TestMethod]
    public async Task ScopedSecretProvider_ReturnsCopiesAndClearsSecretsOnDispose()
    {
        var source = SecretMaterial.FromString("scoped-secret");
        var provider = new ScopedSecretProvider();
        var reference = provider.Add(source);
        var first = await provider.ResolveAsync(reference, CancellationToken.None);
        var second = await provider.ResolveAsync(reference, CancellationToken.None);
        Assert.IsNotNull(first);
        Assert.IsNotNull(second);
        try
        {
            Assert.AreNotSame(first, second);
            first.Dispose();
            Assert.AreEqual("scoped-secret", second.CopyAsString());
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }

        provider.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => source.CopyAsString());
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await provider.ResolveAsync(reference, CancellationToken.None));

        var extra = SecretMaterial.FromString("extra");
        try
        {
            Assert.ThrowsExactly<ObjectDisposedException>(() => provider.Add(extra));
        }
        finally
        {
            extra.Dispose();
        }
    }

    [TestMethod]
    public void LinuxSecretTool_RemovesOnlyTheToolLineFeed()
    {
        AssertLookupValue("stored-secret", "stored-secret\n");
        AssertLookupValue("stored-secret\n", "stored-secret\n\n");
        AssertLookupValue("stored-secret\r\n", "stored-secret\r\n\n");
        AssertLookupValue("stored-secret\r", "stored-secret\r\n");
        AssertLookupValue("line-one\nline-two", "line-one\nline-two\n");

        using var empty = LinuxSecretToolStore.InterpretLookup(
            0,
            [(byte)'\n'],
            []);
        Assert.IsNotNull(empty);
        Assert.IsTrue(empty.IsEmpty);
    }

    [TestMethod]
    public void LinuxSecretTool_InterpretsLookupResultsAndFailures()
    {
        using var found = LinuxSecretToolStore.InterpretLookup(
            0,
            Encoding.UTF8.GetBytes("stored-secret\n"),
            []);
        Assert.IsNotNull(found);
        Assert.AreEqual("stored-secret", found.CopyAsString());

        Assert.IsNull(LinuxSecretToolStore.InterpretLookup(1, [], []));

        var missingTool = Assert.ThrowsExactly<SecretStoreException>(
            () => LinuxSecretToolStore.InterpretLookup(127, [], Encoding.UTF8.GetBytes("not found")));
        Assert.AreEqual(SecretStoreError.Unavailable, missingTool.Error);

        var readFailure = Assert.ThrowsExactly<SecretStoreException>(
            () => LinuxSecretToolStore.InterpretLookup(
                1,
                [],
                Encoding.UTF8.GetBytes("Secret Service is locked")));
        Assert.AreEqual(SecretStoreError.Read, readFailure.Error);

        var unexpectedErrorOutput = Assert.ThrowsExactly<SecretStoreException>(
            () => LinuxSecretToolStore.InterpretLookup(
                0,
                Encoding.UTF8.GetBytes("stored-secret\n"),
                Encoding.UTF8.GetBytes("warning")));
        Assert.AreEqual(SecretStoreError.Read, unexpectedErrorOutput.Error);

        var invalidUtf8 = Assert.ThrowsExactly<SecretStoreException>(
            () => LinuxSecretToolStore.InterpretLookup(0, [0x80, (byte)'\n'], []));
        Assert.AreEqual(SecretStoreError.Read, invalidUtf8.Error);

        var nullByte = Assert.ThrowsExactly<SecretStoreException>(
            () => LinuxSecretToolStore.InterpretLookup(
                0,
                [(byte)'a', 0, (byte)'b', (byte)'\n'],
                []));
        Assert.AreEqual(SecretStoreError.Read, nullByte.Error);

        var oversized = Assert.ThrowsExactly<SecretStoreException>(
            () => LinuxSecretToolStore.InterpretLookup(
                0,
                new byte[SystemSecretStore.MaximumSecretBytes + 1],
                []));
        Assert.AreEqual(SecretStoreError.Read, oversized.Error);
    }

    [TestMethod]
    public void LinuxSecretTool_InterpretsClearResults()
    {
        Assert.IsTrue(LinuxSecretToolStore.InterpretClear(0, []));
        Assert.IsTrue(LinuxSecretToolStore.InterpretClear(1, []));
        Assert.IsFalse(LinuxSecretToolStore.InterpretClear(
            0,
            Encoding.UTF8.GetBytes("unexpected failure")));
        Assert.IsFalse(LinuxSecretToolStore.InterpretClear(
            1,
            Encoding.UTF8.GetBytes("Secret Service is locked")));
        Assert.IsFalse(LinuxSecretToolStore.InterpretClear(2, []));
    }

    [TestMethod]
    public async Task LinuxSecretTool_RejectsValuesItCannotRoundTrip()
    {
        var store = new LinuxSecretToolStore("missing-secret-tool-executable");
        LinuxSecretToolStore.ValidateStoreValue([]);
        LinuxSecretToolStore.ValidateStoreValue(Encoding.UTF8.GetBytes("line-one\nline-two\n"));

        using var nullByteValue = SecretMaterial.FromUtf8Bytes([(byte)'a', 0, (byte)'b']);
        var nullByteFailure = await Assert.ThrowsExactlyAsync<SecretStoreException>(
            async () => await store.SaveAsync(
                new SecretReference("test/null"),
                nullByteValue,
                CancellationToken.None));
        Assert.AreEqual(SecretStoreError.Write, nullByteFailure.Error);

        using var invalidUtf8Value = SecretMaterial.FromUtf8Bytes([0x80]);
        var invalidUtf8Failure = await Assert.ThrowsExactlyAsync<SecretStoreException>(
            async () => await store.SaveAsync(
                new SecretReference("test/invalid-utf8"),
                invalidUtf8Value,
                CancellationToken.None));
        Assert.AreEqual(SecretStoreError.Write, invalidUtf8Failure.Error);
    }

    [TestMethod]
    public void LinuxSecretTool_ResultBuffersAreCleared()
    {
        var standardOutput = Encoding.UTF8.GetBytes("standard-output-secret");
        var standardError = Encoding.UTF8.GetBytes("standard-error-secret");
        var result = new LinuxSecretToolProcessResult(0, standardOutput, standardError);

        result.Dispose();

        Assert.IsTrue(standardOutput.All(value => value == 0));
        Assert.IsTrue(standardError.All(value => value == 0));
    }

    [TestMethod]
    public async Task LinuxSecretTool_KillsAndWaitsForTimedOutProcess()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Process cleanup checks require a Linux test host.");
            return;
        }

        var executable = CreateLinuxFixture("printf 'partial-secret\\n'");
        var processIdPath = executable + ".pid";
        try
        {
            var store = new LinuxSecretToolStore(
                executable,
                TimeSpan.FromMilliseconds(250));
            var failure = await Assert.ThrowsExactlyAsync<SecretStoreException>(
                async () => await store.ResolveAsync(
                    new SecretReference("test/timeout"),
                    CancellationToken.None));

            Assert.AreEqual(SecretStoreError.Read, failure.Error);
            Assert.IsFalse(failure.Message.Contains("partial-secret", StringComparison.Ordinal));
            await AssertFixtureProcessStoppedAsync(processIdPath);
        }
        finally
        {
            await DeleteLinuxFixtureAsync(executable);
        }
    }

    [TestMethod]
    public async Task LinuxSecretTool_KillsProcessAfterOutputLimit()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Process cleanup checks require a Linux test host.");
            return;
        }

        var executable = CreateLinuxFixture("yes A | head -c 5000");
        var processIdPath = executable + ".pid";
        try
        {
            var store = new LinuxSecretToolStore(
                executable,
                TimeSpan.FromSeconds(10));
            var failure = await Assert.ThrowsExactlyAsync<SecretStoreException>(
                async () => await store.ResolveAsync(
                    new SecretReference("test/output-limit"),
                    CancellationToken.None));

            Assert.AreEqual(SecretStoreError.Read, failure.Error);
            await AssertFixtureProcessStoppedAsync(processIdPath);
        }
        finally
        {
            await DeleteLinuxFixtureAsync(executable);
        }
    }

    [TestMethod]
    public async Task LinuxSecretTool_CancellationKillsAndWaitsForProcess()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Process cleanup checks require a Linux test host.");
            return;
        }

        var executable = CreateLinuxFixture("printf 'ready\\n'");
        var processIdPath = executable + ".pid";
        try
        {
            var store = new LinuxSecretToolStore(
                executable,
                TimeSpan.FromSeconds(10));
            using var cancellation = new CancellationTokenSource();
            var resolveTask = store.ResolveAsync(
                new SecretReference("test/cancel"),
                cancellation.Token).AsTask();
            await WaitForFixtureProcessAsync(processIdPath);
            cancellation.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await resolveTask);
            await AssertFixtureProcessStoppedAsync(processIdPath);
        }
        finally
        {
            await DeleteLinuxFixtureAsync(executable);
        }
    }

    [TestMethod]
    public async Task SystemSecretStore_ForwardsOperationsAndRejectsUseAfterDispose()
    {
        var backend = new RecordingSecretStore();
        var reference = new SecretReference("test/credential");
        var stored = SecretMaterial.FromString("stored-secret");
        backend.Values[reference] = stored;
        var facade = new SystemSecretStore(backend);
        try
        {
            using var resolved = await facade.ResolveAsync(reference, CancellationToken.None);
            Assert.IsNotNull(resolved);
            Assert.AreEqual("stored-secret", resolved.CopyAsString());
            Assert.IsTrue(await facade.ExistsAsync(reference, CancellationToken.None));

            using var replacement = SecretMaterial.FromString("replacement");
            await facade.SaveAsync(reference, replacement, CancellationToken.None);
            await facade.DeleteAsync(reference, CancellationToken.None);

            Assert.AreEqual(1, backend.ResolveCount);
            Assert.AreEqual(1, backend.ExistsCount);
            Assert.AreEqual(1, backend.SaveCount);
            Assert.AreEqual(1, backend.DeleteCount);

            var failure = new SecretStoreException(SecretStoreError.Locked, "locked");
            backend.ResolveFailure = failure;
            var actual = await Assert.ThrowsExactlyAsync<SecretStoreException>(
                async () => await facade.ResolveAsync(reference, CancellationToken.None));
            Assert.AreSame(failure, actual);
        }
        finally
        {
            facade.Dispose();
            stored.Dispose();
        }

        Assert.IsTrue(backend.IsDisposed);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await facade.ResolveAsync(reference, CancellationToken.None));
    }

    private static void AssertLookupValue(string expected, string standardOutput)
    {
        using var secret = LinuxSecretToolStore.InterpretLookup(
            0,
            Encoding.UTF8.GetBytes(standardOutput),
            []);
        Assert.IsNotNull(secret);
        Assert.AreEqual(expected, secret.CopyAsString());
    }

    private static string CreateLinuxFixture(string outputCommand)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"remote-secret-store-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var executable = Path.Combine(directory, "secret-tool-fixture.sh");
        var contents =
            "#!/bin/sh\n" +
            "pid_file=\"$0.pid\"\n" +
            "printf '%s\\n' \"$$\" > \"$pid_file\"\n" +
            outputCommand + "\n" +
            "exec sleep 30\n";
        File.WriteAllText(executable, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetUnixFileMode(
            executable,
            UnixFileMode.UserRead |
            UnixFileMode.UserWrite |
            UnixFileMode.UserExecute);
        return executable;
    }

    private static async Task DeleteLinuxFixtureAsync(string executable)
    {
        var processIdPath = executable + ".pid";
        await StopFixtureProcessAsync(processIdPath);
        var directory = Path.GetDirectoryName(executable);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WaitForFixtureProcessAsync(string processIdPath)
    {
        var processId = await WaitForFixtureProcessIdAsync(processIdPath);
        Assert.IsNotNull(processId);
    }

    private static async Task AssertFixtureProcessStoppedAsync(string processIdPath)
    {
        var processId = await WaitForFixtureProcessIdAsync(processIdPath);
        Assert.IsNotNull(processId);

        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (!IsProcessRunning(processId.Value))
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("The credential store fixture process remained alive after cleanup.");
    }

    private static async Task<int?> WaitForFixtureProcessIdAsync(string processIdPath)
    {
        for (var attempt = 0; attempt < 250; attempt++)
        {
            var processId = TryReadProcessId(processIdPath);
            if (processId.HasValue)
            {
                return processId;
            }

            await Task.Delay(20);
        }

        return null;
    }

    private static async Task StopFixtureProcessAsync(string processIdPath)
    {
        var processId = TryReadProcessId(processIdPath);
        if (!processId.HasValue)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId.Value);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process
                    .WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static int? TryReadProcessId(string processIdPath)
    {
        try
        {
            if (!File.Exists(processIdPath))
            {
                return null;
            }

            var text = File.ReadAllText(processIdPath).Trim();
            return int.TryParse(text, out var processId) ? processId : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class RecordingSecretStore : ISecretStore, IDisposable
    {
        public Dictionary<SecretReference, SecretMaterial> Values { get; } = [];

        public SecretStoreException? ResolveFailure { get; set; }

        public int ResolveCount { get; private set; }

        public int ExistsCount { get; private set; }

        public int SaveCount { get; private set; }

        public int DeleteCount { get; private set; }

        public bool IsDisposed { get; private set; }

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResolveCount++;
            if (ResolveFailure is not null)
            {
                throw ResolveFailure;
            }

            return ValueTask.FromResult<SecretMaterial?>(
                Values.TryGetValue(reference, out var value) ? value.Copy() : null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExistsCount++;
            return ValueTask.FromResult(Values.ContainsKey(reference));
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SaveCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteCount++;
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}
