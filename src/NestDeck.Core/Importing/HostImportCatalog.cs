using NestDeck.Core.Hosts;

namespace NestDeck.Core.Importing;

public sealed record ImportSourceKey(ImportFormat Format, string RecordId)
{
    public const int MaxRecordIdLength = 256;

    public static bool IsValidRecordId(string? recordId)
    {
        return !string.IsNullOrWhiteSpace(recordId) &&
               recordId.Length <= MaxRecordIdLength &&
               !recordId.Any(char.IsControl);
    }

    public static ImportSourceKey? TryCreate(ImportFormat format, string? recordId)
    {
        return Enum.IsDefined(format) &&
               format != ImportFormat.Auto &&
               IsValidRecordId(recordId)
            ? new ImportSourceKey(format, recordId!)
            : null;
    }
}

public sealed record ImportSourceBinding(ImportSourceKey Source, Guid HostId);

public sealed record HostImportCatalog(
    IReadOnlyList<HostProfile> Hosts,
    IReadOnlyList<ImportSourceBinding> SourceBindings);
