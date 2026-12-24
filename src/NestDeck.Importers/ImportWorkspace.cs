using System.Security.Cryptography;
using System.Text;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal sealed class ImportWorkspace
{
    private readonly ImportReadBudget budget;

    public ImportWorkspace(string path, ImportReadBudget budget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.budget = budget;

        var fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath))
        {
            RejectReparseChain(fullPath);
            RootDirectory = fullPath;
            Files = EnumerateFiles(fullPath);
        }
        else if (File.Exists(fullPath))
        {
            RejectReparseChain(fullPath);
            IsSingleFile = true;
            Files = [fullPath];
            RootDirectory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        }
        else
        {
            throw new ImportFormatException("path-not-found", "选择的路径不存在");
        }
    }

    public string RootDirectory { get; }

    public bool IsSingleFile { get; }

    public IReadOnlyList<string> Files { get; }

    public ImportReadBudget Budget => budget;

    public IReadOnlyList<ImportDiagnostic> Diagnostics => budget.Diagnostics;

    public string ReadText(string path)
    {
        return budget.ReadText(RootDirectory, path);
    }

    public FileStream OpenRead(string path, out long length)
    {
        return budget.OpenRead(RootDirectory, path, out length);
    }

    public bool IsWithinRoot(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(RootDirectory, fullPath);
        return relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }

    public void RejectReparse(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!IsWithinRoot(fullPath) && !PathEquals(fullPath, RootDirectory))
        {
            throw new ImportFormatException("path-escape", "路径超出所选目录");
        }

        var relative = Path.GetRelativePath(RootDirectory, fullPath);
        var current = RootDirectory;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
        {
            throw new ImportFormatException("reparse-point", "不允许读取重解析点");
        }

        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new ImportFormatException("reparse-point", "不允许读取重解析点");
            }
        }
    }

    private IReadOnlyList<string> EnumerateFiles(string root)
    {
        var files = new List<string>();
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0));

        while (pending.Count > 0)
        {
            var (directory, depth) = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    budget.AddDiagnostic(new ImportDiagnostic(
                        ImportDiagnosticSeverity.Warning,
                        "reparse-point-skipped",
                        "已跳过重解析点",
                        new ImportSourceLocation(Path.GetFileName(entry))));
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (depth + 1 > budget.Limits.MaxDepth)
                    {
                        budget.MarkIncomplete("depth-limit", "目录深度超过导入限制");
                        continue;
                    }

                    pending.Push((entry, depth + 1));
                }
                else
                {
                    if (files.Count >= budget.Limits.MaxFiles)
                    {
                        budget.MarkIncomplete("file-limit", "文件数量超过导入限制");
                        return files;
                    }

                    files.Add(entry);
                }
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static bool PathEquals(string left, string right)
    {
        return string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static void RejectReparseChain(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var pathRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(pathRoot))
        {
            throw new ImportFormatException("reparse-point", "不允许读取重解析点");
        }

        var current = pathRoot;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
        {
            throw new ImportFormatException("reparse-point", "不允许读取重解析点");
        }

        var relative = Path.GetRelativePath(pathRoot, fullPath);
        if (relative == ".")
        {
            return;
        }

        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new ImportFormatException("reparse-point", "不允许读取重解析点");
            }
        }
    }
}

internal sealed class ImportReadBudget
{
    private static readonly byte[] DigestKey = RandomNumberGenerator.GetBytes(32);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding SystemTextEncoding = CreateSystemTextEncoding();
    private long bytesRead;
    private int filesRead;
    private readonly Dictionary<string, (string Text, string Digest)> cachedText = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public ImportReadBudget(ImportLimits limits)
    {
        Limits = limits;
        if (limits.MaxFileBytes <= 0 ||
            limits.MaxTotalBytes <= 0 ||
            limits.MaxFiles <= 0 ||
            limits.MaxDepth < 0 ||
            limits.MaxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), "Import limits must be positive.");
        }
    }

    public ImportLimits Limits { get; }

    public string DigestFor(string path) => cachedText[Path.GetFullPath(path)].Digest;

    public List<ImportDiagnostic> Diagnostics { get; } = [];

    public bool IsComplete { get; private set; } = true;

    public void MarkIncomplete(string code, string message)
    {
        IsComplete = false;
        if (Diagnostics.Count < 64)
        {
            Diagnostics.Add(new ImportDiagnostic(
                ImportDiagnosticSeverity.Warning,
                code,
                message,
                new ImportSourceLocation(string.Empty)));
        }
    }

    public void AddDiagnostic(ImportDiagnostic diagnostic)
    {
        if (diagnostic.Code == "text-encoding-system")
        {
            if (!Diagnostics.Any(item => item.Code == diagnostic.Code))
            {
                Diagnostics.Insert(0, diagnostic);
                if (Diagnostics.Count > 64)
                {
                    Diagnostics.RemoveAt(64);
                }
            }

            return;
        }

        if (Diagnostics.Count < 64)
        {
            Diagnostics.Add(diagnostic);
        }
    }

    public string ReadText(string rootDirectory, string path)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureWithinRoot(rootDirectory, fullPath);
        EnsureNoReparse(rootDirectory, fullPath);
        if (cachedText.TryGetValue(fullPath, out var cached))
        {
            return cached.Text;
        }

        var info = new FileInfo(fullPath);
        if (filesRead + 1 > Limits.MaxFiles)
        {
            MarkIncomplete("file-limit", "文件数量超过导入限制");
            throw new ImportFormatException(
                "file-limit",
                "文件数量超过导入限制",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        if (info.Length > Limits.MaxFileBytes)
        {
            throw new ImportFormatException(
                "file-too-large",
                "单个文件超过导入大小限制",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > Limits.MaxFileBytes)
        {
            throw new ImportFormatException(
                "file-too-large",
                "单个文件超过导入大小限制",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        using var content = new MemoryStream(
            (int)Math.Min(stream.Length, Limits.MaxFileBytes));
        var buffer = new byte[(int)Math.Min(81920, Limits.MaxFileBytes)];
        while (true)
        {
            var remainingTotalBytes = Limits.MaxTotalBytes - bytesRead - content.Length;
            var requestCount = (int)Math.Min(buffer.Length, remainingTotalBytes + 1);
            var count = stream.Read(buffer, 0, requestCount);
            if (count == 0)
            {
                break;
            }

            if (content.Length + count > Limits.MaxFileBytes)
            {
                throw new ImportFormatException(
                    "file-too-large",
                    "单个文件超过导入大小限制",
                    new ImportSourceLocation(Path.GetFileName(fullPath)));
            }

            if (content.Length + count > remainingTotalBytes)
            {
                MarkIncomplete("total-bytes-limit", "累计读取大小超过导入限制");
                throw new ImportFormatException(
                    "total-bytes-limit",
                    "累计读取大小超过导入限制",
                    new ImportSourceLocation(Path.GetFileName(fullPath)));
            }

            content.Write(buffer, 0, count);
        }

        var read = checked((int)content.Length);
        bytesRead += read;
        filesRead++;
        var data = content.GetBuffer();
        try
        {
            var text = Decode(data.AsSpan(0, read), fullPath);
            var digest = Convert.ToHexString(HMACSHA256.HashData(DigestKey, data.AsSpan(0, read)));
            cachedText[fullPath] = (text, digest);
            return text;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public FileStream OpenRead(string rootDirectory, string path, out long length)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureWithinRoot(rootDirectory, fullPath);
        EnsureNoReparse(rootDirectory, fullPath);

        if (filesRead + 1 > Limits.MaxFiles)
        {
            MarkIncomplete("file-limit", "文件数量超过导入限制");
            throw new ImportFormatException(
                "file-limit",
                "文件数量超过导入限制",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        var info = new FileInfo(fullPath);
        if (info.Length > Limits.MaxFileBytes)
        {
            throw new ImportFormatException(
                "file-too-large",
                "单个文件超过导入大小限制",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        if (info.Length > Limits.MaxTotalBytes - bytesRead)
        {
            MarkIncomplete("total-bytes-limit", "累计读取大小超过导入限制");
            throw new ImportFormatException(
                "total-bytes-limit",
                "累计读取大小超过导入限制",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        FileStream stream;
        try
        {
            stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
        }
        catch (IOException)
        {
            throw new ImportFormatException(
                "file-locked",
                "文件被其他程序占用",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        if (stream.Length != info.Length)
        {
            stream.Dispose();
            throw new ImportFormatException(
                "source-changed",
                "文件在读取前发生变化",
                new ImportSourceLocation(Path.GetFileName(fullPath)));
        }

        bytesRead += info.Length;
        filesRead++;
        length = info.Length;
        return stream;
    }

    private static void EnsureWithinRoot(string rootDirectory, string path)
    {
        var root = Path.GetFullPath(rootDirectory);
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
        {
            throw new ImportFormatException("path-escape", "路径超出所选目录");
        }
    }

    private static void EnsureNoReparse(string rootDirectory, string path)
    {
        var root = Path.GetFullPath(rootDirectory);
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new ImportFormatException("reparse-point", "不允许读取重解析点");
            }
        }
    }

    private static Encoding CreateSystemTextEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(0, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private string Decode(ReadOnlySpan<byte> data, string path)
    {
        try
        {
            if (data.StartsWith(new byte[] { 0xFF, 0xFE }))
            {
                return new UnicodeEncoding(false, true, true).GetString(data[2..]);
            }

            if (data.StartsWith(new byte[] { 0xFE, 0xFF }))
            {
                return new UnicodeEncoding(true, true, true).GetString(data[2..]);
            }

            if (data.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            {
                return StrictUtf8.GetString(data[3..]);
            }

            try
            {
                return StrictUtf8.GetString(data);
            }
            catch (DecoderFallbackException) when (SystemTextEncoding.CodePage != StrictUtf8.CodePage)
            {
                var text = SystemTextEncoding.GetString(data);
                AddDiagnostic(new ImportDiagnostic(
                    ImportDiagnosticSeverity.Warning,
                    "text-encoding-system",
                    "文件按系统文本编码读取，请核对名称和分组",
                    new ImportSourceLocation(Path.GetFileName(path))));
                return text;
            }
        }
        catch (DecoderFallbackException exception)
        {
            throw new ImportFormatException(
                "text-encoding-unsupported",
                "文件不是受支持的 UTF-8、UTF-16 或系统编码文本",
                new ImportSourceLocation(Path.GetFileName(path)))
            {
                Source = exception.Source
            };
        }
    }
}
