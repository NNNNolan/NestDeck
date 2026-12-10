using System.Text.Json;
using Remote.Core.Importing;
using Remote.Core.Security;

namespace Remote.Importers;

public sealed class ImportEngine
{
    public static void ReadOneRemoteCredentials(
        IReadOnlyList<ImportCandidate> candidates,
        ImportLimits limits,
        Action<ImportCandidate, ImportCredentialPresence, SecretMaterial> accept,
        CancellationToken cancellationToken)
    {
        var budget = new ImportReadBudget(limits);
        var selected = candidates.Select(candidate => (Candidate: candidate, Source:
            candidate.CredentialSource ?? throw new InvalidOperationException("Missing credential source.")));
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var group in selected.GroupBy(row => row.Source.Path, comparison))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var workspace = new ImportWorkspace(group.Key, budget);
            var text = workspace.ReadText(group.Key);
            var digest = workspace.Budget.DigestFor(group.Key);
            if (group.Any(row => row.Source.Digest != digest))
            {
                throw new ImportFormatException("credential-source-changed", "1Remote 导出文件已变更，请重新预览");
            }

            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            foreach (var (candidate, source) in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OneRemoteJsonImporter.ReadCredentials(document.RootElement[source.Index], source.Fields,
                    (field, secret) => accept(candidate, field, secret));
            }
        }
    }

    public Task<ImportResult> ImportAsync(
        ImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Paths.Count == 0)
        {
            throw new ArgumentException("At least one import path is required.", nameof(request));
        }

        return Task.Run(() => Import(request, cancellationToken), cancellationToken);
    }

    private static ImportResult Import(
        ImportRequest request,
        CancellationToken cancellationToken)
    {
        var budget = new ImportReadBudget(request.EffectiveLimits);
        var candidates = new List<ImportCandidate>();
        var fileDiagnostics = new List<ImportDiagnostic>();
        var detectedFormats = new HashSet<ImportFormat>();
        var failures = new List<ImportFormatException>();

        foreach (var path in request.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var workspace = new ImportWorkspace(path, budget);

            if (request.Format == ImportFormat.OpenSsh)
            {
                var config = FindOpenSshConfig(workspace);
                var parsed = OpenSshConfigImporter.Parse(
                    workspace,
                    config,
                    fileDiagnostics,
                    cancellationToken);
                AddCandidates(
                    parsed,
                    candidates,
                    budget,
                    ImportFormat.OpenSsh);
                detectedFormats.Add(ImportFormat.OpenSsh);
                continue;
            }

            var files = SelectFiles(workspace, request.Format);
            if (files.Count == 0)
            {
                fileDiagnostics.Add(new ImportDiagnostic(
                    ImportDiagnosticSeverity.Warning,
                    "files-not-found",
                    "所选目录中没有匹配的文件",
                    new ImportSourceLocation(Path.GetFileName(workspace.RootDirectory))));
                continue;
            }

            FinalShellGroupCatalog? finalShellGroups = null;
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidates.Count >= budget.Limits.MaxEntries)
                {
                    budget.MarkIncomplete("entry-limit", "导入条目数量超过限制");
                    break;
                }

                try
                {
                    var format = ResolveFormat(request.Format, file);
                    string? text = null;
                    if (format == ImportFormat.Auto)
                    {
                        text = workspace.ReadText(file);
                        format = ImportFormatDetector.Detect(text, Path.GetFileName(file));
                    }

                    detectedFormats.Add(format);
                    if (format == ImportFormat.FinalShell)
                    {
                        finalShellGroups ??= FinalShellGroupCatalog.Read(workspace, fileDiagnostics, cancellationToken);
                    }

                    var parsed = format == ImportFormat.OneRemoteSqlite
                        ? OneRemoteSqliteImporter.Parse(workspace, file)
                        : ParseText(
                            workspace,
                            format,
                            text ?? workspace.ReadText(file),
                            file,
                            fileDiagnostics,
                            cancellationToken,
                            finalShellGroups);
                    AddCandidates(parsed, candidates, budget, format);
                }
                catch (ImportFormatException exception)
                {
                    if (request.Format != ImportFormat.Auto || workspace.Files.Count == 1)
                    {
                        throw;
                    }

                    failures.Add(exception);
                    budget.MarkIncomplete(
                        exception.Code,
                        $"文件 {Path.GetFileName(file)} 未能导入");
                }
            }
        }

        if (candidates.Count == 0 && failures.Count > 0)
        {
            throw failures[0];
        }

        if (candidates.Count == 0 && fileDiagnostics.Count == 0)
        {
            throw new ImportFormatException("no-importable-record", "没有可读取的导入记录");
        }

        var resultFormat = detectedFormats.Count == 1
            ? detectedFormats.Single()
            : request.Format != ImportFormat.Auto
                ? request.Format
                : ImportFormat.Auto;
        var diagnostics = budget.Diagnostics
            .Concat(fileDiagnostics)
            .Take(256)
            .ToArray();
        return new ImportResult(resultFormat, candidates, diagnostics, budget.IsComplete);
    }

    private static IReadOnlyList<ImportCandidate> ParseText(
        ImportWorkspace workspace,
        ImportFormat format,
        string text,
        string file,
        ICollection<ImportDiagnostic> fileDiagnostics,
        CancellationToken cancellationToken,
        FinalShellGroupCatalog? finalShellGroups)
    {
        var sourceName = SourceName(workspace, file);
        return format switch
        {
            ImportFormat.Csv => CsvHostImporter.Parse(text, sourceName),
            ImportFormat.MobaXterm => MobaXtermImporter.Parse(text, sourceName),
            ImportFormat.Netcatty => CsvHostImporter.ParseNetcatty(text, sourceName),
            ImportFormat.Motty => MottyHostCatalogImporter.Parse(text, sourceName),
            ImportFormat.OneRemoteJson => OneRemoteJsonImporter.Parse(text, sourceName, file, workspace.Budget.DigestFor(file)),
            ImportFormat.PuTTY => PuttySessionImporter.Parse(text, sourceName),
            ImportFormat.SecureCrt => SecureCrtImporter.Parse(
                text,
                sourceName,
                Path.GetFileName(workspace.RootDirectory)),
            ImportFormat.Xshell => SessionFolderImporter.ParseXshell(text, sourceName),
            ImportFormat.FinalShell => SessionFolderImporter.ParseFinalShell(text, sourceName, finalShellGroups),
            ImportFormat.Tabby => TabbyConfigImporter.Parse(text, sourceName),
            ImportFormat.OpenSsh => OpenSshConfigImporter.Parse(
                workspace,
                file,
                fileDiagnostics,
                cancellationToken),
            _ => throw new ImportFormatException(
                "format-not-supported",
                $"暂不支持导入格式 {format}",
                new ImportSourceLocation(sourceName))
        };
    }

    private static void AddCandidates(
        IReadOnlyList<ImportCandidate> parsed,
        ICollection<ImportCandidate> destination,
        ImportReadBudget budget,
        ImportFormat format)
    {
        foreach (var candidate in parsed)
        {
            if (destination.Count >= budget.Limits.MaxEntries)
            {
                budget.MarkIncomplete("entry-limit", "导入条目数量超过限制");
                return;
            }

            destination.Add(candidate with { SourceFormat = format });
        }
    }

    private static string FindOpenSshConfig(ImportWorkspace workspace)
    {
        if (workspace.Files.Count == 1)
        {
            return workspace.Files[0];
        }

        var rootConfig = Path.Combine(workspace.RootDirectory, "config");
        if (File.Exists(rootConfig))
        {
            return rootConfig;
        }

        var config = workspace.Files.FirstOrDefault(
            file => string.Equals(Path.GetFileName(file), "config", StringComparison.OrdinalIgnoreCase));
        if (config is not null)
        {
            return config;
        }

        throw new ImportFormatException(
            "openssh-config-missing",
            "所选目录中没有 OpenSSH config 文件",
            new ImportSourceLocation(Path.GetFileName(workspace.RootDirectory)));
    }

    private static IReadOnlyList<string> SelectFiles(ImportWorkspace workspace, ImportFormat format)
    {
        if (workspace.IsSingleFile ||
            (workspace.Files.Count == 1 && format is not (ImportFormat.Auto or ImportFormat.Xshell or ImportFormat.FinalShell)))
        {
            return workspace.Files;
        }

        return workspace.Files
            .Where(file => MatchesFile(format, file))
            .Where(file => format != ImportFormat.FinalShell ||
                !FinalShellGroupCatalog.IsHistoryPath(SourceName(workspace, file)))
            .Where(file => format != ImportFormat.Auto ||
                !Path.GetFileName(file).Equals("folder.json", StringComparison.OrdinalIgnoreCase) &&
                !(file.EndsWith(SessionFolderImporter.FinalShellSuffix, StringComparison.OrdinalIgnoreCase) &&
                  FinalShellGroupCatalog.IsHistoryPath(SourceName(workspace, file))))
            .ToArray();
    }

    private static bool MatchesFile(ImportFormat format, string path)
    {
        var extension = Path.GetExtension(path);
        return format switch
        {
            ImportFormat.Auto => IsAutoCandidate(path, extension),
            ImportFormat.Csv => extension.Equals(".csv", StringComparison.OrdinalIgnoreCase),
            ImportFormat.Motty => extension.Equals(".json", StringComparison.OrdinalIgnoreCase),
            ImportFormat.OneRemoteJson => extension.Equals(".json", StringComparison.OrdinalIgnoreCase),
            ImportFormat.PuTTY => extension.Equals(".reg", StringComparison.OrdinalIgnoreCase),
            ImportFormat.MobaXterm =>
                extension.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".mxtsessions", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(path), "MobaXterm.ini", StringComparison.OrdinalIgnoreCase),
            ImportFormat.SecureCrt => extension.Equals(".ini", StringComparison.OrdinalIgnoreCase),
            ImportFormat.Xshell => extension.Equals(".xsh", StringComparison.OrdinalIgnoreCase),
            ImportFormat.FinalShell => path.EndsWith(
                SessionFolderImporter.FinalShellSuffix,
                StringComparison.OrdinalIgnoreCase),
            ImportFormat.Tabby =>
                extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".yml", StringComparison.OrdinalIgnoreCase),
            ImportFormat.Netcatty => extension.Equals(".csv", StringComparison.OrdinalIgnoreCase),
            ImportFormat.OneRemoteSqlite =>
                extension.Equals(".db", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool IsAutoCandidate(string path, string extension)
    {
        if (string.Equals(Path.GetFileName(path), "config", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".reg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".mxtsessions", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".xsh", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".yml", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".db", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase);
    }

    private static ImportFormat ResolveFormat(ImportFormat requested, string file)
    {
        if (requested == ImportFormat.Auto)
        {
            return IsSqliteFile(file) ? ImportFormat.OneRemoteSqlite : ImportFormat.Auto;
        }

        return requested;
    }

    private static bool IsSqliteFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".db", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase);
    }

    private static string SourceName(ImportWorkspace workspace, string file)
    {
        return Path.GetRelativePath(workspace.RootDirectory, file).Replace('\\', '/');
    }
}
