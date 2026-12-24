using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Sessions;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class VncConnectionInteractionViewModel :
    LocalizedObservableObject,
    IVncConnectionInteraction
{
    private readonly object _gate = new();
    private TaskCompletionSource<VncCredentials?>? _credentialCompletion;
    private TaskCompletionSource<VncCertificateDecision>? _certificateCompletion;
    private VncCredentialRequest? _credentialRequest;
    private VncCertificateRequest? _certificateRequest;
    private int _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCredentialCommand))]
    private bool _isCredentialDialogOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCredentialCommand))]
    private string _credentialUsername = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCredentialCommand))]
    private string _credentialValue = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isCertificateDialogOpen;

    public string CredentialTitle => _credentialRequest is null
        ? string.Empty
        : Strings.Format(
            "VncCredentialTitle",
            _credentialRequest.Host.Name,
            FormatEndpoint(_credentialRequest.Host));

    public bool UsernameRequired => _credentialRequest?.UsernameRequired == true;

    public bool PasswordRequired => _credentialRequest?.PasswordRequired == true;

    public string? CredentialError => _credentialRequest switch
    {
        { ReferenceMissing: true } => Strings.Get("VncCredentialReferenceMissing"),
        { StoreError: not null } => Strings.Get("VncCredentialStoreUnavailable"),
        _ => null
    };

    public bool HasCredentialError =>
        !string.IsNullOrWhiteSpace(CredentialError);

    public bool HasOpenDialog =>
        IsCredentialDialogOpen || IsCertificateDialogOpen;

    public event Action? CredentialCancelRequested;

    public string CertificateTitle =>
        _certificateRequest is { PinMismatch: true }
            ? Strings.Get("VncCertificateChangedTitle")
            : Strings.Get("VncCertificateTitle");

    public string CertificateEndpoint => _certificateRequest is null
        ? string.Empty
        : FormatEndpoint(_certificateRequest.Certificate.Host, _certificateRequest.Certificate.Port);

    public string CertificateFingerprint => _certificateRequest is null
        ? string.Empty
        : FormatFingerprint(_certificateRequest.Certificate.Sha256);

    public string CertificateSubject =>
        _certificateRequest?.Certificate.Subject ?? string.Empty;

    public string CertificateIssuer =>
        _certificateRequest?.Certificate.Issuer ?? string.Empty;

    public string CertificateValidity => _certificateRequest is null
        ? string.Empty
        : Strings.Format(
            "RdpCertificateValidity",
            _certificateRequest.Certificate.ValidFromUtc.ToLocalTime().ToString(
                "g",
                Strings.Culture),
            _certificateRequest.Certificate.ValidUntilUtc.ToLocalTime().ToString(
                "g",
                Strings.Culture));

    public bool HasCertificateWarning =>
        _certificateRequest is { PinMismatch: true };

    public string CertificateWarning => Strings.Get("VncCertificatePinMismatch");

    public async ValueTask<VncCredentials?> RequestCredentialAsync(
        VncCredentialRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<VncCredentials?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(
            () => OpenCredentialDialog(request, completion));

        using var registration = cancellationToken.Register(static state =>
        {
            var cancellation = (CredentialCancellation)state!;
            Dispatcher.UIThread.Post(
                () => cancellation.Owner.CancelCredentialDialog(
                    cancellation.Completion,
                    cancellation.Token),
                DispatcherPriority.Send);
        }, new CredentialCancellation(this, completion, cancellationToken));

        return await completion.Task.ConfigureAwait(false);
    }

    public async ValueTask<VncCertificateDecision> VerifyCertificateAsync(
        VncCertificateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<VncCertificateDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(
            () => OpenCertificateDialog(request, completion));

        using var registration = cancellationToken.Register(static state =>
        {
            var cancellation = (CertificateCancellation)state!;
            Dispatcher.UIThread.Post(
                () => cancellation.Owner.CancelCertificateDialog(
                    cancellation.Completion,
                    cancellation.Token),
                DispatcherPriority.Send);
        }, new CertificateCancellation(this, completion, cancellationToken));

        return await completion.Task.ConfigureAwait(false);
    }

    public void CancelPendingRequests()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CompleteCredential(null);
        CompleteCertificate(VncCertificateDecision.Reject);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TaskCompletionSource<VncCredentials?>? credential;
        TaskCompletionSource<VncCertificateDecision>? certificate;
        lock (_gate)
        {
            credential = _credentialCompletion;
            certificate = _certificateCompletion;
            _credentialCompletion = null;
            _certificateCompletion = null;
        }

        credential?.TrySetCanceled();
        certificate?.TrySetResult(VncCertificateDecision.Reject);
        IsCredentialDialogOpen = false;
        IsCertificateDialogOpen = false;
        CredentialUsername = string.Empty;
        CredentialValue = string.Empty;
        _credentialRequest = null;
        _certificateRequest = null;
    }

    private bool CanConfirmCredential() =>
        IsCredentialDialogOpen &&
        (!UsernameRequired || !string.IsNullOrWhiteSpace(CredentialUsername)) &&
        (!PasswordRequired || CredentialValue.Length > 0);

    [RelayCommand(CanExecute = nameof(CanConfirmCredential))]
    private void ConfirmCredential()
    {
        if (CanConfirmCredential())
        {
            CompleteCredential(new VncCredentials(
                UsernameRequired ? CredentialUsername.Trim() : null,
                PasswordRequired ? SecretMaterial.FromString(CredentialValue) : null));
        }
    }

    [RelayCommand]
    private void CancelCredential() => CancelPendingCredential();

    [RelayCommand]
    private void AcceptCertificateOnce() =>
        CompleteCertificate(VncCertificateDecision.AcceptOnce);

    [RelayCommand]
    private void AcceptAndRememberCertificate() =>
        CompleteCertificate(VncCertificateDecision.AcceptAndRemember);

    [RelayCommand]
    private void RejectCertificate() =>
        CompleteCertificate(VncCertificateDecision.Reject);

    private void OpenCredentialDialog(
        VncCredentialRequest request,
        TaskCompletionSource<VncCredentials?> completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetCanceled();
            return;
        }

        TaskCompletionSource<VncCredentials?>? previous;
        lock (_gate)
        {
            previous = _credentialCompletion;
            _credentialCompletion = completion;
        }

        previous?.TrySetCanceled();
        _credentialRequest = request;
        CredentialUsername = string.Empty;
        CredentialValue = string.Empty;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = true;
    }

    private void OpenCertificateDialog(
        VncCertificateRequest request,
        TaskCompletionSource<VncCertificateDecision> completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetResult(VncCertificateDecision.Reject);
            return;
        }

        TaskCompletionSource<VncCertificateDecision>? previous;
        lock (_gate)
        {
            previous = _certificateCompletion;
            _certificateCompletion = completion;
        }

        _certificateRequest = request;
        NotifyCertificateChanged();
        IsCertificateDialogOpen = true;
        previous?.TrySetResult(VncCertificateDecision.Reject);
    }

    private void CompleteCredential(VncCredentials? credentials)
    {
        TaskCompletionSource<VncCredentials?>? completion;
        lock (_gate)
        {
            completion = _credentialCompletion;
            _credentialCompletion = null;
        }

        ClearCredentialDialog();
        if (completion?.TrySetResult(credentials) != true)
        {
            credentials?.Dispose();
        }
    }

    private void CancelPendingCredential()
    {
        bool pending;
        lock (_gate)
        {
            pending = _credentialCompletion is not null;
        }

        if (pending)
        {
            CredentialCancelRequested?.Invoke();
        }

        CompleteCredential(null);
    }

    private void CompleteCertificate(VncCertificateDecision decision)
    {
        TaskCompletionSource<VncCertificateDecision>? completion;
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
        TaskCompletionSource<VncCredentials?> completion,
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

        ClearCredentialDialog();
        completion.TrySetCanceled(token);
    }

    private void ClearCredentialDialog()
    {
        CredentialUsername = string.Empty;
        CredentialValue = string.Empty;
        _credentialRequest = null;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = false;
    }

    private void CancelCertificateDialog(
        TaskCompletionSource<VncCertificateDecision> completion,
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
        OnPropertyChanged(nameof(UsernameRequired));
        OnPropertyChanged(nameof(PasswordRequired));
        OnPropertyChanged(nameof(CredentialError));
        OnPropertyChanged(nameof(HasCredentialError));
    }

    private void NotifyCertificateChanged()
    {
        OnPropertyChanged(nameof(CertificateTitle));
        OnPropertyChanged(nameof(CertificateEndpoint));
        OnPropertyChanged(nameof(CertificateFingerprint));
        OnPropertyChanged(nameof(CertificateSubject));
        OnPropertyChanged(nameof(CertificateIssuer));
        OnPropertyChanged(nameof(CertificateValidity));
        OnPropertyChanged(nameof(HasCertificateWarning));
        OnPropertyChanged(nameof(CertificateWarning));
    }

    partial void OnIsCredentialDialogOpenChanged(bool value)
    {
        if (!value && _credentialRequest is not null)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                CancelPendingCredential();
            }
            else
            {
                CompleteCredential(null);
            }
        }
    }

    partial void OnIsCertificateDialogOpenChanged(bool value)
    {
        if (!value)
        {
            CompleteCertificate(VncCertificateDecision.Reject);
        }
    }

    protected override void RefreshLocalizedProperties()
    {
        NotifyCredentialChanged();
        NotifyCertificateChanged();
    }

    private static string FormatEndpoint(HostProfile host) =>
        FormatEndpoint(host.Address, host.Port);

    private static string FormatEndpoint(string address, int port)
    {
        var formatted = address.Contains(':', StringComparison.Ordinal) &&
                        !address.StartsWith("[", StringComparison.Ordinal)
            ? $"[{address}]"
            : address;
        return $"{formatted}:{port}";
    }

    private static string FormatFingerprint(string sha256)
    {
        var normalized = sha256.Replace(":", string.Empty, StringComparison.Ordinal);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var parts = new string[(normalized.Length + 1) / 2];
        for (var index = 0; index < parts.Length; index++)
        {
            var start = index * 2;
            parts[index] = normalized.Substring(
                start,
                Math.Min(2, normalized.Length - start));
        }

        return string.Join(':', parts);
    }

    private readonly record struct CredentialCancellation(
        VncConnectionInteractionViewModel Owner,
        TaskCompletionSource<VncCredentials?> Completion,
        CancellationToken Token);

    private readonly record struct CertificateCancellation(
        VncConnectionInteractionViewModel Owner,
        TaskCompletionSource<VncCertificateDecision> Completion,
        CancellationToken Token);
}
