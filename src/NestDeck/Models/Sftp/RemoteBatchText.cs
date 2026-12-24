using NestDeck.Services.Transfers;
using NestDeck.Resources;
using NestDeck.Transfers;

namespace NestDeck.Models.Sftp;

internal sealed record RemoteBatchNotice(string Title, string Detail);

internal sealed record RemoteBatchEnqueueResult(
    IReadOnlyList<TransferTaskSnapshot> Tasks,
    IReadOnlyList<RemoteFileBatchSkippedEntry> Skipped);

internal static class RemoteBatchText
{
    public static RemoteBatchNotice? Describe(
        RemoteBatchEnqueueResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Skipped.Count == 0)
        {
            return null;
        }

        var symbolicLinks = result.Skipped.Count(
            static entry =>
                entry.Reason == RemoteFileBatchSkipReason.SymbolicLink);
        var unsupported = result.Skipped.Count - symbolicLinks;
        var lines = new List<string>(2);
        if (symbolicLinks > 0)
        {
            lines.Add(Strings.Format(
                "TransferRemoteSkippedSymbolicLinks",
                symbolicLinks));
        }

        if (unsupported > 0)
        {
            lines.Add(Strings.Format(
                "TransferRemoteSkippedUnsupported",
                unsupported));
        }

        return new RemoteBatchNotice(
            Strings.Get(
                result.Tasks.Count == 0
                    ? "TransferSkipped"
                    : "TransferPartlySkipped"),
            string.Join('\n', lines));
    }
}
