using Remote.Core.Security;
using Remote.Rdp.Native;

namespace Remote.Rdp;

/// <summary>
/// Identifies the validated native bridge ABI and runtime versions.
/// </summary>
public sealed record RdpNativeModuleInfo(
    uint AbiVersion,
    uint Capabilities,
    uint FreeRdpMajor,
    uint FreeRdpMinor,
    uint FreeRdpRevision,
    uint WinPrMajor,
    uint WinPrMinor,
    uint WinPrRevision,
    string FreeRdpVersion,
    string WinPrVersion);

/// <summary>
/// Owns one loaded and preflighted native bridge module.
/// </summary>
public sealed class RdpNativeModule : IDisposable
{
    private readonly object _gate = new();
    private readonly RdpNativeModuleInfo _info;
    private IRdpNativeBridge? _bridge;

    private RdpNativeModule(IRdpNativeBridge bridge, RdpNativeModuleInfo info)
    {
        _bridge = bridge;
        _info = info;
    }

    /// <summary>
    /// Loads and validates the native bridge without reading any credential.
    /// </summary>
    public static RdpNativeModule Prepare(string? nativeLibraryPath = null)
    {
        return Prepare(nativeLibraryPath, static path => NativeRdpBridge.Load(path));
    }

    internal static RdpNativeModule Prepare(
        string? nativeLibraryPath,
        Func<string?, IRdpNativeBridge> bridgeFactory)
    {
        ArgumentNullException.ThrowIfNull(bridgeFactory);

        var bridge = bridgeFactory(nativeLibraryPath);
        try
        {
            var info = bridge.Preflight();
            return new RdpNativeModule(
                bridge,
                new RdpNativeModuleInfo(
                    info.AbiVersion,
                    info.Capabilities,
                    info.FreeRdpMajor,
                    info.FreeRdpMinor,
                    info.FreeRdpRevision,
                    info.WinPrMajor,
                    info.WinPrMinor,
                    info.WinPrRevision,
                    info.FreeRdpVersion,
                    info.WinPrVersion));
        }
        catch
        {
            bridge.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets the validated native bridge information.
    /// </summary>
    public RdpNativeModuleInfo Info => _info;

    /// <summary>
    /// Creates a session from the already preflighted module.
    /// </summary>
    public RdpSession CreateSession(
        RdpConnectionPlan plan,
        SecretMaterial loginSecret,
        SecretMaterial? gatewaySecret = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(loginSecret);

        lock (_gate)
        {
            var bridge = _bridge ??
                throw new ObjectDisposedException(nameof(RdpNativeModule));
            return new RdpSession(
                plan,
                loginSecret,
                gatewaySecret,
                nativeLibraryPath: null,
                _ => bridge,
                preflightBridge: false,
                ownsBridge: false);
        }
    }

    public void Dispose()
    {
        IRdpNativeBridge? bridge;
        lock (_gate)
        {
            bridge = _bridge;
            _bridge = null;
        }

        bridge?.Dispose();
    }
}
