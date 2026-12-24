using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Security;
using NestDeck.Rdp;
using NestDeck.Services.Sessions;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class RdpConnectionInteractionViewModel :
    LocalizedObservableObject,
    IRdpConnectionInteraction
{
    private readonly object _gate = new();
    private TaskCompletionSource<SecretMaterial?>? _credentialCompletion;
    private TaskCompletionSource<RdpCertificateDecision>? _certificateCompletion;
    private RdpCredentialRequest? _credentialRequest;
    private RdpCertificateRequest? _certificateRequest;
    private int _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isCredentialDialogOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCredentialCommand))]
    private string _credentialValue = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isCertificateDialogOpen;

    public string CredentialTitle => _credentialRequest is null
        ? string.Empty
        : Strings.Format(
            _credentialRequest.Kind == RdpCredentialKind.Desktop
                ? "RdpDesktopCredentialTitle"
                : "RdpGatewayCredentialTitle",
            _credentialRequest.Kind == RdpCredentialKind.Desktop
                ? _credentialRequest.Host.Username
                : _credentialRequest.Host.RdpOptions?.GatewayUsername ??
                  string.Empty,
            _credentialRequest.Host.Address);

    public string CredentialLabel => Strings.Get("Password");

    public string? CredentialError =>
        DescribeCredentialProblem(_credentialRequest)?.Text;

    public bool HasCredentialError =>
        !string.IsNullOrWhiteSpace(CredentialError);

    public bool HasOpenDialog =>
        IsCredentialDialogOpen || IsCertificateDialogOpen;

    public string CertificateTitle => HasPreviousCertificateFingerprint
        ? Strings.Get("RdpCertificateChangedTitle")
        : _certificateRequest?.Purpose switch
        {
            RdpCertificatePurpose.Gateway =>
                Strings.Get("RdpGatewayCertificateTitle"),
            _ => Strings.Get("RdpDesktopCertificateTitle"),
        };

    public string CertificatePurpose => _certificateRequest?.Purpose switch
    {
        RdpCertificatePurpose.Gateway =>
            Strings.Get("RdpGatewayCertificate"),
        _ => Strings.Get("RdpDesktopCertificate"),
    };

    public string CertificateEndpoint => _certificateRequest is null
        ? string.Empty
        : FormatEndpoint(
            _certificateRequest.Host,
            _certificateRequest.Port);

    public string CertificateFingerprint =>
        _certificateRequest?.Evidence.Fingerprint ?? string.Empty;

    public string PreviousCertificateFingerprint =>
        _certificateRequest?.PreviousFingerprint ?? string.Empty;

    public bool HasPreviousCertificateFingerprint =>
        !string.IsNullOrWhiteSpace(PreviousCertificateFingerprint);

    public string CertificateSubject =>
        _certificateRequest?.Evidence.Subject ?? string.Empty;

    public string CertificateIssuer =>
        _certificateRequest?.Evidence.Issuer ?? string.Empty;

    public string CertificateName =>
        _certificateRequest?.Evidence.Name ?? string.Empty;

    public string CertificateValidity => _certificateRequest is null
        ? string.Empty
        : Strings.Format(
            "RdpCertificateValidity",
            _certificateRequest.Evidence.NotBefore.ToLocalTime().ToString(
                "g",
                Strings.Culture),
            _certificateRequest.Evidence.NotAfter.ToLocalTime().ToString(
                "g",
                Strings.Culture));

    public string CertificateTrustStatus => _certificateRequest is null
        ? string.Empty
        : _certificateRequest.Evidence.ChainTrusted
            ? Strings.Get("RdpCertificateChainTrusted")
            : Strings.Get("RdpCertificateChainUntrusted");

    public string CertificateHostStatus => _certificateRequest is null
        ? string.Empty
        : _certificateRequest.Evidence.HostnameMatches
            ? Strings.Get("RdpCertificateHostnameMatches")
            : Strings.Get("RdpCertificateHostnameMismatch");

    public bool HasCertificateWarning =>
        _certificateRequest is { } request &&
        (!request.Evidence.ChainTrusted ||
         !request.Evidence.HostnameMatches ||
         request.Flags.HasFlag(RdpCertificateFlags.Changed) ||
         request.Flags.HasFlag(RdpCertificateFlags.Mismatch) ||
         request.Flags.HasFlag(RdpCertificateFlags.Legacy));

    protected override void RefreshLocalizedProperties()
    {
        NotifyCredentialChanged();
        NotifyCertificateChanged();
    }

    public async ValueTask<SecretMaterial?> RequestCredentialAsync(
        RdpCredentialRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        token.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(
            () => OpenCredentialDialog(request, completion));

        using var registration = token.Register(static state =>
        {
            var cancellation = (CredentialCancellation)state!;
            Dispatcher.UIThread.Post(
                () => cancellation.Owner.CancelCredentialDialog(
                    cancellation.Completion,
                    cancellation.Token),
                DispatcherPriority.Send);
        }, new CredentialCancellation(this, completion, token));

        return await completion.Task.ConfigureAwait(false);
    }

    public async ValueTask<RdpCertificateDecision> VerifyCertificateAsync(
        RdpCertificateRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        token.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<RdpCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(
            () => OpenCertificateDialog(request, completion));

        using var registration = token.Register(static state =>
        {
            var cancellation = (CertificateCancellation)state!;
            Dispatcher.UIThread.Post(
                () => cancellation.Owner.CancelCertificateDialog(
                    cancellation.Completion,
                    cancellation.Token),
                DispatcherPriority.Send);
        }, new CertificateCancellation(this, completion, token));

        return await completion.Task.ConfigureAwait(false);
    }

    public void CancelPendingRequests()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CompleteCredential(null);
        CompleteCertificate(RdpCertificateDecision.Reject);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TaskCompletionSource<SecretMaterial?>? credential;
        TaskCompletionSource<RdpCertificateDecision>? certificate;
        lock (_gate)
        {
            credential = _credentialCompletion;
            certificate = _certificateCompletion;
            _credentialCompletion = null;
            _certificateCompletion = null;
        }

        credential?.TrySetCanceled();
        certificate?.TrySetResult(RdpCertificateDecision.Reject);
        IsCredentialDialogOpen = false;
        IsCertificateDialogOpen = false;
        CredentialValue = string.Empty;
        _credentialRequest = null;
        _certificateRequest = null;
    }

    private bool CanConfirmCredential() =>
        IsCredentialDialogOpen && CredentialValue.Length > 0;

    [RelayCommand(CanExecute = nameof(CanConfirmCredential))]
    private void ConfirmCredential()
    {
        TaskCompletionSource<SecretMaterial?>? completion;
        lock (_gate)
        {
            completion = _credentialCompletion;
            _credentialCompletion = null;
        }

        if (completion is null)
        {
            return;
        }

        var secret = SecretMaterial.FromString(CredentialValue);
        CredentialValue = string.Empty;
        _credentialRequest = null;
        IsCredentialDialogOpen = false;
        NotifyCredentialChanged();
        completion.TrySetResult(secret);
    }

    [RelayCommand]
    private void CancelCredential() => CompleteCredential(null);

    [RelayCommand]
    private void AcceptCertificateOnce() =>
        CompleteCertificate(RdpCertificateDecision.AcceptOnce);

    [RelayCommand]
    private void AcceptAndRememberCertificate() =>
        CompleteCertificate(RdpCertificateDecision.AcceptAndRemember);

    [RelayCommand]
    private void RejectCertificate() =>
        CompleteCertificate(RdpCertificateDecision.Reject);

    private void OpenCredentialDialog(
        RdpCredentialRequest request,
        TaskCompletionSource<SecretMaterial?> completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetCanceled();
            return;
        }

        _credentialRequest = request;
        CredentialValue = string.Empty;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = true;

        TaskCompletionSource<SecretMaterial?>? previous;
        lock (_gate)
        {
            previous = _credentialCompletion;
            _credentialCompletion = completion;
        }

        previous?.TrySetCanceled();
    }

    private void OpenCertificateDialog(
        RdpCertificateRequest request,
        TaskCompletionSource<RdpCertificateDecision> completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetResult(RdpCertificateDecision.Reject);
            return;
        }

        _certificateRequest = request;
        NotifyCertificateChanged();
        IsCertificateDialogOpen = true;

        TaskCompletionSource<RdpCertificateDecision>? previous;
        lock (_gate)
        {
            previous = _certificateCompletion;
            _certificateCompletion = completion;
        }

        previous?.TrySetResult(RdpCertificateDecision.Reject);
    }

    private void CompleteCredential(SecretMaterial? secret)
    {
        TaskCompletionSource<SecretMaterial?>? completion;
        lock (_gate)
        {
            completion = _credentialCompletion;
            _credentialCompletion = null;
        }

        CredentialValue = string.Empty;
        _credentialRequest = null;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = false;
        completion?.TrySetResult(secret);
    }

    private void CompleteCertificate(RdpCertificateDecision decision)
    {
        TaskCompletionSource<RdpCertificateDecision>? completion;
        lock (_gate)
        {
            completion = _certificateCompletion;
            _certificateCompletion = null;
        }

        _certificateRequest = null;
        NotifyCertificateChanged();
        IsCertificateDialogOpen = false;
        completion?.TrySetResult(decision);
    }

    private void CancelCredentialDialog(
        TaskCompletionSource<SecretMaterial?> completion,
        CancellationToken token)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_credentialCompletion, completion))
            {
                return;
            }

            _credentialCompletion = null;
        }

        CredentialValue = string.Empty;
        _credentialRequest = null;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = false;
        completion.TrySetCanceled(token);
    }

    private void CancelCertificateDialog(
        TaskCompletionSource<RdpCertificateDecision> completion,
        CancellationToken token)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_certificateCompletion, completion))
            {
                return;
            }

            _certificateCompletion = null;
        }

        _certificateRequest = null;
        NotifyCertificateChanged();
        IsCertificateDialogOpen = false;
        completion.TrySetCanceled(token);
    }

    private void NotifyCredentialChanged()
    {
        OnPropertyChanged(nameof(CredentialTitle));
        OnPropertyChanged(nameof(CredentialLabel));
        OnPropertyChanged(nameof(CredentialError));
        OnPropertyChanged(nameof(HasCredentialError));
    }

    private void NotifyCertificateChanged()
    {
        OnPropertyChanged(nameof(CertificateTitle));
        OnPropertyChanged(nameof(CertificatePurpose));
        OnPropertyChanged(nameof(CertificateEndpoint));
        OnPropertyChanged(nameof(CertificateFingerprint));
        OnPropertyChanged(nameof(PreviousCertificateFingerprint));
        OnPropertyChanged(nameof(HasPreviousCertificateFingerprint));
        OnPropertyChanged(nameof(CertificateSubject));
        OnPropertyChanged(nameof(CertificateIssuer));
        OnPropertyChanged(nameof(CertificateName));
        OnPropertyChanged(nameof(CertificateValidity));
        OnPropertyChanged(nameof(CertificateTrustStatus));
        OnPropertyChanged(nameof(CertificateHostStatus));
        OnPropertyChanged(nameof(HasCertificateWarning));
    }

    partial void OnCredentialValueChanged(string value)
    {
        ConfirmCredentialCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsCredentialDialogOpenChanged(bool value)
    {
        if (!value)
        {
            CompleteCredential(null);
        }
    }

    partial void OnIsCertificateDialogOpenChanged(bool value)
    {
        if (!value)
        {
            CompleteCertificate(RdpCertificateDecision.Reject);
        }
    }

    private static LocalizedMessage? DescribeCredentialProblem(
        RdpCredentialRequest? request)
    {
        if (request is null)
        {
            return null;
        }

        if (request.StoreError is { } storeError)
        {
            return new LocalizedMessage(
                "CredentialStoreUnavailable",
                new LocalizedMessage(storeError switch
                {
                    SecretStoreError.Locked => "SecretStoreLocked",
                    SecretStoreError.AccessDenied => "SecretStoreAccessDenied",
                    SecretStoreError.Unavailable => "SecretStoreUnavailable",
                    SecretStoreError.Write => "SecretStoreWrite",
                    SecretStoreError.Delete => "SecretStoreDelete",
                    _ => "SecretStoreRead",
                }));
        }

        return request.ReferenceMissing
            ? new LocalizedMessage("CredentialReferenceMissing")
            : null;
    }

    private static string FormatEndpoint(string host, int port)
    {
        var formattedHost = host.Contains(':', StringComparison.Ordinal) &&
                            !host.StartsWith("[", StringComparison.Ordinal)
            ? $"[{host}]"
            : host;
        return $"{formattedHost}:{port}";
    }

    private sealed record CredentialCancellation(
        RdpConnectionInteractionViewModel Owner,
        TaskCompletionSource<SecretMaterial?> Completion,
        CancellationToken Token);

    private sealed record CertificateCancellation(
        RdpConnectionInteractionViewModel Owner,
        TaskCompletionSource<RdpCertificateDecision> Completion,
        CancellationToken Token);
}
