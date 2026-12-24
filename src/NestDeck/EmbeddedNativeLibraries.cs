using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NestDeck;

internal static class EmbeddedNativeLibraries
{
#if NESTDECK_EMBEDDED_NATIVE_LIBRARIES
    private const string ResourcePrefix = "NestDeck.Native.";
    private static bool _initialized;
#endif

    internal static void Initialize(bool smokeTest)
    {
#if NESTDECK_EMBEDDED_NATIVE_LIBRARIES
        if (_initialized)
        {
            return;
        }

        var assembly = typeof(EmbeddedNativeLibraries).Assembly;
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (resourceNames.Length == 0)
        {
            throw new InvalidDataException("The AOT executable contains no embedded native libraries.");
        }

        var assets = new List<(string ResourceName, string FileName, byte[] Hash)>();
        using var cacheHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var resourceName in resourceNames)
        {
            var fileName = resourceName[ResourcePrefix.Length..];
            ValidateFileName(fileName);
            using var source = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidDataException($"Embedded library '{resourceName}' is unavailable.");
            var hash = SHA256.HashData(source);
            assets.Add((resourceName, fileName, hash));
            cacheHash.AppendData(Encoding.UTF8.GetBytes(fileName + '\0'));
            cacheHash.AppendData(hash);
        }

        var cacheRoot = smokeTest ? Environment.GetEnvironmentVariable("REMOTE_NATIVE_CACHE") : null;
        cacheRoot ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify),
            "Remote", "native", RuntimeInformation.RuntimeIdentifier);
        if (!Path.IsPathFullyQualified(cacheRoot))
        {
            throw new InvalidOperationException("The native library cache must have an absolute path.");
        }

        cacheRoot = Path.GetFullPath(cacheRoot);
        CreatePrivateDirectory(cacheRoot);
        var directory = Path.Combine(cacheRoot, Convert.ToHexString(cacheHash.GetHashAndReset()));
        CreatePrivateDirectory(directory);
        var handles = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in assets)
        {
            var path = Path.Combine(directory, asset.FileName);
            if (!File.Exists(path))
            {
                var temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var source = assembly.GetManifestResourceStream(asset.ResourceName)
                               ?? throw new InvalidDataException($"Embedded library '{asset.ResourceName}' is unavailable."))
                    using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                               FileShare.None, 81920, FileOptions.WriteThrough))
                    {
                        source.CopyTo(destination);
                        destination.Flush(flushToDisk: true);
                    }

                    ValidateHash(temporaryPath, asset.Hash);
                    try
                    {
                        File.Move(temporaryPath, path);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Another launch can publish the same verified library first.
                        ValidateHash(path, asset.Hash);
                    }
                }
                finally
                {
                    File.Delete(temporaryPath);
                }
            }

            ValidateHash(path, asset.Hash);
            nint handle;
            try
            {
                handle = NativeLibrary.Load(path);
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException)
            {
                throw new InvalidOperationException($"Embedded native library '{asset.FileName}' could not be loaded.", exception);
            }
            handles.Add(asset.FileName, handle);
            var name = Path.GetFileNameWithoutExtension(asset.FileName);
            handles.Add(name, handle);
            if (name.StartsWith("lib", StringComparison.Ordinal))
            {
                handles.Add(name[3..], handle);
            }
        }

        // Unrelated system libraries use the runtime's normal resolver.
        DllImportResolver resolver = (name, _, _) => handles.GetValueOrDefault(name);
        NativeLibrary.SetDllImportResolver(typeof(SkiaSharp.SKBitmap).Assembly, resolver);
        NativeLibrary.SetDllImportResolver(typeof(HarfBuzzSharp.Buffer).Assembly, resolver);
        NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, resolver);
        NativeLibrary.SetDllImportResolver(typeof(Avalonia.AvaloniaNativePlatformOptions).Assembly, resolver);
        // Ghostty's resolver explicitly permits a host resolver to be registered first.
        NativeLibrary.SetDllImportResolver(typeof(TKCode.Terminal.Core.TerminalCore).Assembly, resolver);
        if (!OperatingSystem.IsWindows())
        {
            NativeLibrary.SetDllImportResolver(typeof(Porta.Pty.PtyProvider).Assembly, resolver);
        }
        _initialized = true;
#endif
    }

#if NESTDECK_EMBEDDED_NATIVE_LIBRARIES
    private static void ValidateFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name != Path.GetFileName(name) || name.Contains('/') || name.Contains('\\') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException($"Invalid embedded native library name '{name}'.");
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The native library cache cannot be a symbolic link.");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void ValidateHash(string path, byte[] expectedHash)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"Native library '{path}' cannot be a symbolic link.");
        }

        using var stream = File.OpenRead(path);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), expectedHash))
        {
            throw new InvalidDataException($"Native library '{path}' failed its SHA256 integrity check.");
        }
    }
#endif
}
