using NestDeck.Rdp;
using NestDeck.Core.Connections;
using NestDeck.Core.Security;
using NestDeck.Services.Sessions;

namespace NestDeck.Mobile.Platform;

public enum MobileOrientation
{
    System,
    Portrait,
    Landscape,
}

public readonly record struct MobileViewport(int Width, int Height);

public interface IMobilePlatform
{
    string DatabasePath { get; }

    string AppDataDirectory { get; }

    ISecretStore CreateSecretStore();

    MobileViewport GetDisplayPixels();

    ValueTask SetOrientationAsync(
        MobileOrientation orientation,
        CancellationToken cancellationToken = default);

    ValueTask SetKeepAwakeAsync(
        bool enabled,
        CancellationToken cancellationToken = default);

    ValueTask<string?> GetClipboardTextAsync(CancellationToken cancellationToken = default);

    ValueTask SetClipboardTextAsync(
        string text,
        CancellationToken cancellationToken = default);

    void ShowSoftInput();

    void HideSoftInput();

    void PerformHaptic();
}

public interface IMobileDialogHost
{
    ValueTask<SecretMaterial?> RequestSshCredentialAsync(
        SshCredentialRequest request,
        CancellationToken cancellationToken);

    ValueTask<SecretMaterial?> RequestRdpCredentialAsync(
        RdpCredentialRequest request,
        CancellationToken cancellationToken);

    ValueTask<HostKeyDecision> ApproveHostKeyAsync(
        HostKeyChallenge challenge,
        CancellationToken cancellationToken);

    ValueTask<RdpCertificateDecision> ApproveRdpCertificateAsync(
        RdpCertificateRequest request,
        CancellationToken cancellationToken);
}

public static class MobileHost
{
    private static IMobilePlatform? _platform;

    public static IMobilePlatform? CurrentPlatform => _platform;

    public static IMobilePlatform Platform =>
        _platform ?? throw new InvalidOperationException("The mobile platform has not been configured.");

    public static IMobileDialogHost? Dialogs { get; set; }

    public static Func<string, string, ValueTask<bool>>? ConfirmHandler { get; set; }

    public static void Configure(IMobilePlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        _platform = platform;
    }

    public static ValueTask<bool> ConfirmAsync(string title, string message)
    {
        return ConfirmHandler is { } handler
            ? handler(title, message)
            : ValueTask.FromResult(false);
    }
}

public static class MobileInputSanitizer
{
    public static string StripNulls(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Contains('\0', StringComparison.Ordinal)
            ? value.Replace("\0", string.Empty, StringComparison.Ordinal)
            : value;
    }

    public static byte[] StripNullBytes(ReadOnlySpan<byte> value)
    {
        if (!value.Contains((byte)0))
        {
            return value.ToArray();
        }

        var count = 0;
        foreach (var item in value)
        {
            if (item != 0)
            {
                count++;
            }
        }

        if (count == 0)
        {
            return [];
        }

        var clean = new byte[count];
        var writeIndex = 0;
        foreach (var item in value)
        {
            if (item != 0)
            {
                clean[writeIndex++] = item;
            }
        }

        return clean;
    }
}
