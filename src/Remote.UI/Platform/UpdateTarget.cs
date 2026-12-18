using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Remote.UI.Platform;

internal enum UpdateKind { Windows, MacBundle, Portable, AppImage, Deb, Rpm }

internal sealed partial record UpdateTarget(UpdateKind Kind, Architecture Architecture, string Destination)
{
    private string Cpu => Architecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        _ => throw new PlatformNotSupportedException(),
    };

    internal string AssetName(string version)
    {
        var arch = Cpu == "x64" ? "x86_64" : "aarch64";
        return Kind switch
        {
            UpdateKind.Windows => ApplicationUpdateService.WindowsInstallerName(version, Architecture),
            UpdateKind.MacBundle => $"Remote-{version}-osx-{Cpu}.tar.gz",
            UpdateKind.Portable => $"Remote-{version}-linux-{Cpu}.tar.gz",
            UpdateKind.AppImage => $"Remote-{version}-{arch}.AppImage",
            UpdateKind.Deb => $"remote_{version}_{(Cpu == "x64" ? "amd64" : "arm64")}.deb",
            UpdateKind.Rpm => $"remote-{version}-1.{arch}.rpm",
            _ => throw new PlatformNotSupportedException(),
        };
    }

    internal static async Task<UpdateTarget> DetectAsync(CancellationToken token)
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        var path = Environment.ProcessPath ?? throw new PlatformNotSupportedException();
        var target = new UpdateTarget(UpdateKind.Windows, arch, path);
        if (OperatingSystem.IsWindows())
        {
            return target;
        }

        if (new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } resolved)
        {
            path = resolved.FullName;
        }

        if (OperatingSystem.IsMacOS() && path.EndsWith($"/Remote.app/Contents/MacOS/Remote-osx-{target.Cpu}", StringComparison.Ordinal))
        {
            var bundle = new FileInfo(path).Directory!.Parent!.Parent!;
            return new(UpdateKind.MacBundle, arch, bundle.FullName);
        }

        var binary = $"Remote-linux-{target.Cpu}";
        if (!OperatingSystem.IsLinux() || Path.GetFileName(path) != binary)
        {
            throw new PlatformNotSupportedException();
        }

        if (Environment.GetEnvironmentVariable("APPDIR") is { } mount &&
            path == Path.Combine(mount, "usr/bin", binary))
        {
            var image = Environment.GetEnvironmentVariable("APPIMAGE");
            if (string.IsNullOrEmpty(image) || !Path.IsPathFullyQualified(image) ||
                !File.Exists(image) || File.GetAttributes(image).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidDataException("Invalid AppImage location.");
            }

            return new(UpdateKind.AppImage, arch, image);
        }

        if (path != "/opt/remote/" + binary)
        {
            return new(UpdateKind.Portable, arch, path);
        }

        if (File.Exists("/usr/bin/dpkg-query") &&
            await IsOwnerAsync(new("/usr/bin/dpkg-query") { ArgumentList = { "-S", path } }, "remote: " + path, token))
        {
            return new(UpdateKind.Deb, arch, path);
        }

        if (File.Exists("/usr/bin/rpm") &&
            await IsOwnerAsync(new("/usr/bin/rpm") { ArgumentList = { "-qf", "--qf", "%{NAME}", path } }, "remote", token))
        {
            return new(UpdateKind.Rpm, arch, path);
        }

        throw new PlatformNotSupportedException("Unknown package owner.");
    }

    private static async Task<bool> IsOwnerAsync(ProcessStartInfo start, string expected, CancellationToken token)
    {
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new IOException("Package query failed.");
        var output = await process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        return process.ExitCode == 0 && output.Trim() == expected;
    }

    internal async Task<ProcessStartInfo> InstallUnixAsync(FileStream file, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var restart = new ProcessStartInfo(Destination);
        if (Kind is UpdateKind.Deb or UpdateKind.Rpm)
        {
            token.ThrowIfCancellationRequested();
            var manager = Kind == UpdateKind.Deb ? "/usr/bin/dpkg" : "/usr/bin/rpm";
            await RunAsync(new("/usr/bin/pkexec")
            {
                ArgumentList = { manager, Kind == UpdateKind.Deb ? "--install" : "-U", file.Name },
            });
            return restart;
        }

        var parent = Path.GetDirectoryName(Destination)!;
        var stage = Directory.CreateDirectory(Path.Combine(parent, $".remote-update-{Guid.NewGuid():N}"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var staged = Path.Combine(stage.FullName, Path.GetFileName(Destination));
            if (Kind == UpdateKind.AppImage)
            {
                await using var output = File.Open(staged, FileMode.CreateNew);
                await file.CopyToAsync(output, token);
                restart.Environment.Remove("APPIMAGE");
                restart.Environment.Remove("APPDIR");
            }
            else
            {
                await ExtractAsync(file, stage.FullName, token);
            }

            if (Kind == UpdateKind.MacBundle)
            {
                await RunAsync(new("/usr/bin/codesign") { ArgumentList = { "--verify", "--strict", staged } });
                token.ThrowIfCancellationRequested();
                const uint renameSwap = 2;
                if (RenameSwap(staged, Destination, renameSwap) != 0)
                {
                    throw new IOException(Marshal.GetLastPInvokeErrorMessage());
                }

                return new("/usr/bin/open") { ArgumentList = { "-n", Destination } };
            }

            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            token.ThrowIfCancellationRequested();
            File.Move(staged, Destination, overwrite: true);
            return restart;
        }
        finally
        {
            try
            {
                stage.Delete(recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Could not remove temporary update files: {exception.Message}");
            }
        }
    }

    [LibraryImport("libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameSwap(string source, string destination, uint flags);

    private static async Task RunAsync(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException("Could not start update tool.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new IOException($"{start.FileName} failed with exit code {process.ExitCode}.");
        }
    }

    internal async Task ExtractAsync(FileStream file, string stage, CancellationToken token)
    {
        var mac = Kind == UpdateKind.MacBundle;
        var binary = mac ? $"Remote.app/Contents/MacOS/Remote-osx-{Cpu}" : $"Remote-linux-{Cpu}";
        var portableDirectory = Path.GetFileName(file.Name)[..^".tar.gz".Length];
        using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
        using var archive = new TarReader(gzip);
        long remaining = 1024L * 1024 * 1024;
        var count = 0;
        while (await archive.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (++count > 256 || (remaining -= entry.Length) < 0)
            {
                throw new InvalidDataException("Oversized update archive.");
            }

            if (entry.EntryType == TarEntryType.Directory ||
                (mac ? entry.Name == "LICENSES.txt" : entry.Name != $"{portableDirectory}/{binary}"))
            {
                continue;
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                (mac && (!entry.Name.StartsWith("Remote.app/Contents/", StringComparison.Ordinal) ||
                    entry.Name.Contains('\\') || entry.Name.Split('/').Any(part => part is ".." or "." or ""))))
            {
                throw new InvalidDataException("Unexpected update archive entry.");
            }

            var path = Path.Combine(stage, mac ? entry.Name : binary);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var output = File.Open(path, FileMode.CreateNew);
            if (entry.DataStream is { } data)
            {
                await data.CopyToAsync(output, token);
            }
        }

        var executable = Path.Combine(stage, binary);
        if (!File.Exists(executable) || new FileInfo(executable).Length == 0)
        {
            throw new InvalidDataException("Missing application executable.");
        }

        if (mac && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
