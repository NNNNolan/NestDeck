using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Hosts;

internal static class SecretCleanupText
{
    public static string Describe(SecretCleanupResult cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        var messages = cleanup.Failures
            .Select(failure => Describe(failure.Error))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return messages.Length == 0
            ? Strings.Get("SecretStoreUnavailable")
            : string.Join(' ', messages);
    }

    public static string Describe(SecretStoreError error)
    {
        return Strings.Get(error switch
        {
            SecretStoreError.Locked => "SecretStoreLocked",
            SecretStoreError.AccessDenied => "SecretStoreAccessDenied",
            SecretStoreError.Unavailable => "SecretStoreUnavailable",
            SecretStoreError.Write => "SecretStoreWrite",
            SecretStoreError.Delete => "SecretStoreDelete",
            SecretStoreError.Read => "SecretStoreRead",
            _ => "SecretStoreUnavailable"
        });
    }
}
