using System.Text.Json;
using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal sealed class FinalShellGroupCatalog
{
    private readonly Dictionary<string, (Folder? Folder, bool Duplicate)> folders = new(StringComparer.Ordinal);
    private readonly int maxDepth;

    private FinalShellGroupCatalog(int maxDepth) => this.maxDepth = maxDepth;

    public static FinalShellGroupCatalog Read(
        ImportWorkspace workspace,
        ICollection<ImportDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var catalog = new FinalShellGroupCatalog(workspace.Budget.Limits.MaxDepth);
        if (workspace.IsSingleFile)
        {
            return catalog;
        }

        foreach (var file in workspace.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceName = Path.GetRelativePath(workspace.RootDirectory, file).Replace('\\', '/');
            if (!Path.GetFileName(file).Equals("folder.json", StringComparison.OrdinalIgnoreCase) ||
                IsHistoryPath(sourceName))
            {
                continue;
            }

            using var document = ReadFolder(workspace.ReadText(file));
            var id = document is null ? null : ReadFolderId(document.RootElement);
            var folder = id is null ? null : ReadFolder(document!.RootElement);
            if (id is not null && !catalog.folders.TryAdd(id, (folder, false)))
            {
                catalog.folders[id] = (null, true);
            }

            if (folder is null)
            {
                diagnostics.Add(ImportCandidateFactory.Warning(
                    "session-folder-invalid", "FinalShell 分组记录无效", new ImportSourceLocation(sourceName)));
            }
        }

        return catalog;
    }

    public (string Group, ImportDiagnostic? Diagnostic) Resolve(string parentId, ImportSourceLocation location)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = parentId;
        while (current.Length > 0 && current != "root")
        {
            if (!seen.Add(current) || names.Count >= maxDepth)
            {
                return Failure("session-group-cycle", "FinalShell 分组链循环或层级超限");
            }

            if (!folders.TryGetValue(current, out var entry))
            {
                return Failure("session-group-unresolved", "FinalShell 分组缺失，请选择完整 conn 目录");
            }

            if (entry.Duplicate)
            {
                return Failure("session-group-ambiguous", "FinalShell 分组 ID 重复");
            }

            if (entry.Folder is null)
            {
                return Failure("session-group-invalid", "FinalShell 分组记录无效");
            }

            names.Add(entry.Folder.Name);
            current = entry.Folder.ParentId;
        }

        names.Reverse();
        return (string.Join('/', names), null);

        (string, ImportDiagnostic?) Failure(string code, string message) =>
            (string.Empty, ImportCandidateFactory.Error(code, message, location));
    }

    public static bool IsHistoryPath(string sourceName) =>
        sourceName.Replace('\\', '/').Split('/').SkipLast(1).Any(segment =>
            segment.Equals("backup", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("deleted", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("temp", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("blur_image_cache", StringComparison.OrdinalIgnoreCase));

    private static JsonDocument? ReadFolder(string text)
    {
        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadFolderId(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? id = null;
        foreach (var property in value.EnumerateObject())
        {
            if (!property.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (id is not null || property.Value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            id = property.Value.GetString()?.Trim();
            if (string.IsNullOrEmpty(id) || id.Length > 256 || id.Any(char.IsControl))
            {
                return null;
            }
        }

        return id;
    }

    private static Folder? ReadFolder(JsonElement value)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
        {
            var key = property.Name.ToLowerInvariant();
            if (key is not ("name" or "parent_id"))
            {
                continue;
            }

            if (key == "parent_id" && property.Value.ValueKind == JsonValueKind.Null)
            {
                if (!fields.TryAdd(key, string.Empty))
                {
                    return null;
                }

                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.String ||
                !fields.TryAdd(key, property.Value.GetString()?.Trim() ?? string.Empty))
            {
                return null;
            }
        }

        var name = fields.GetValueOrDefault("name") ?? string.Empty;
        var parentId = fields.GetValueOrDefault("parent_id") ?? string.Empty;
        if (name.Length is 0 or > 200 || name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\') ||
            parentId.Length > 256 || parentId.Any(char.IsControl))
        {
            return null;
        }

        return new Folder(name, parentId);
    }

    private sealed record Folder(string Name, string ParentId);
}
