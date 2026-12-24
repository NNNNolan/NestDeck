using NestDeck.Services.Transfers;
using NestDeck.Resources;
using NestDeck.Transfers;

namespace NestDeck.Models.Sftp;

internal sealed record UploadNotice(
    string Title,
    string? Detail);

internal static class UploadText
{
    public static string FilesTitle => Get("SftpUploadFilesTitle");

    public static string FolderTitle => Get("SftpUploadFolderTitle");

    public static string ChooseFiles => Get("SftpUploadChooseFiles");

    public static string ChooseFolder => Get("SftpUploadChooseFolder");

    public static string Failed => Get("SftpUploadFailed");

    public static string InvalidSource => Get("SftpUploadInvalidSource");

    public static string SelectSource => Get("SftpUploadSelectSource");

    public static UploadNotice Describe(
        int enqueuedCount,
        IReadOnlyList<LocalUploadSkippedEntry> skippedEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(enqueuedCount);
        ArgumentNullException.ThrowIfNull(skippedEntries);
        var title = enqueuedCount > 0
            ? Strings.Format("SftpUploadEnqueued", enqueuedCount)
            : Get("SftpUploadNothing");
        if (skippedEntries.Count == 0)
        {
            return new UploadNotice(title, null);
        }

        var groups = skippedEntries
            .GroupBy(static entry => entry.Reason)
            .ToDictionary(
                static group => group.Key,
                static group => group.Count());
        var lines = new List<string>
        {
            Strings.Format("SftpUploadSkipped", skippedEntries.Count),
        };
        if (groups.TryGetValue(
                LocalUploadSkipReason.SymbolicLink,
                out var links))
        {
            lines.Add(Strings.Format("SftpUploadSymbolicLinks", links));
        }

        if (groups.TryGetValue(
                LocalUploadSkipReason.UnsupportedType,
                out var unsupported))
        {
            lines.Add(Strings.Format("SftpUploadUnsupported", unsupported));
        }

        return new UploadNotice(title, string.Join('\n', lines));
    }

    private static string Get(string key) =>
        Strings.Get(key);
}
