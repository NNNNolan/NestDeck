using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshConnectionInteractionViewModel :
    LocalizedObservableObject,
    ISshConnectionInteraction
{
    private readonly object _gate = new();
    private TaskCompletionSource<SecretMaterial?>? _credentialCompletion;
    private TaskCompletionSource<HostKeyDecision>? _hostKeyCompletion;
    private SshCredentialRequest? _credentialRequest;
    private HostKeyChallenge? _hostKeyChallenge;
    private int _disposed;
    private (SshCredentialRequest Request, SecretMaterial Secret)? _sessionPassphrase;
    internal SshConnectionInteractionViewModel? FileInteraction { get; init; }

    internal void ClearSessionPassphrase()
    {
        _sessionPassphrase?.Secret.Dispose();
        _sessionPassphrase = null;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isCredentialDialogOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCredentialCommand))]
    private string _credentialValue = string.Empty;

    [ObservableProperty]
    private bool _isCredentialValueRequired;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenDialog))]
    private bool _isHostKeyDialogOpen;

    [ObservableProperty]
    private string _hostKeyEndpoint = string.Empty;

    [ObservableProperty]
    private string _hostKeyAlgorithm = string.Empty;

    [ObservableProperty]
    private string _hostKeyFingerprint = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviousHostKey))]
    private string _previousHostKeyFingerprint = string.Empty;

    [ObservableProperty]
    private bool _canTrustHostKeyOnce;

    public string CredentialTitle
    {
        get
        {
            if (_credentialRequest is null)
            {
                return string.Empty;
            }

            var isPassword =
                _credentialRequest.Kind == SshCredentialKind.Password;
            return Strings.Format(
                isPassword
                    ? "PasswordPromptTitle"
                    : "PassphrasePromptTitle",
                _credentialRequest.Host.Username,
                _credentialRequest.Host.Address);
        }
    }

    public string CredentialDescription => _credentialRequest is null
        ? string.Empty
        : Strings.Get("CredentialPromptDescription");

    public string CredentialLabel => _credentialRequest is null
        ? string.Empty
        : Strings.Get(
            _credentialRequest.Kind == SshCredentialKind.Password
                ? "Password"
                : "PrivateKeyPassphrase");

    public string? CredentialError =>
        DescribeCredentialProblem(_credentialRequest)?.Text;

    public string HostKeyTitle => _hostKeyChallenge?.State switch
    {
        HostKeyTrustState.Changed => Strings.Get("HostKeyChangedTitle"),
        HostKeyTrustState.Unknown => Strings.Get("HostKeyUnknownTitle"),
        _ => string.Empty,
    };

    public string HostKeyDescription => _hostKeyChallenge?.State switch
    {
        HostKeyTrustState.Changed =>
            Strings.Get("HostKeyChangedDescription"),
        HostKeyTrustState.Unknown =>
            Strings.Get("HostKeyUnknownDescription"),
        _ => string.Empty,
    };

    public string HostKeyActionLabel => _hostKeyChallenge?.State switch
    {
        HostKeyTrustState.Changed => Strings.Get("ReplaceHostKey"),
        HostKeyTrustState.Unknown => Strings.Get("TrustHostKey"),
        _ => string.Empty,
    };

    public bool HasCredentialError => !string.IsNullOrWhiteSpace(CredentialError);

    public bool HasOpenDialog => IsCredentialDialogOpen || IsHostKeyDialogOpen;

    public bool HasPreviousHostKey => !string.IsNullOrWhiteSpace(PreviousHostKeyFingerprint);

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(CredentialTitle));
        OnPropertyChanged(nameof(CredentialDescription));
        OnPropertyChanged(nameof(CredentialLabel));
        OnPropertyChanged(nameof(CredentialError));
        OnPropertyChanged(nameof(HasCredentialError));
        OnPropertyChanged(nameof(HostKeyTitle));
        OnPropertyChanged(nameof(HostKeyDescription));
        OnPropertyChanged(nameof(HostKeyActionLabel));
    }

    public async ValueTask<SecretMaterial?> RequestCredentialAsync(
        SshCredentialRequest request,
        CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        token.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<SecretMaterial?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() => OpenCredentialDialog(request, completion));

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

    public async ValueTask<HostKeyDecision> ApproveAsync(
        HostKeyChallenge challenge,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(challenge);

        var completion = new TaskCompletionSource<HostKeyDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() => OpenHostKeyDialog(challenge, completion));

        using var registration = cancellationToken.Register(static state =>
        {
            var cancellation = (HostKeyCancellation)state!;
            Dispatcher.UIThread.Post(
                () => cancellation.Owner.CancelHostKeyDialog(
                    cancellation.Completion,
                    cancellation.Token),
                DispatcherPriority.Send);
        }, new HostKeyCancellation(this, completion, cancellationToken));

        return await completion.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TaskCompletionSource<SecretMaterial?>? credential;
        TaskCompletionSource<HostKeyDecision>? hostKey;
        lock (_gate)
        {
            credential = _credentialCompletion;
            hostKey = _hostKeyCompletion;
            _credentialCompletion = null;
            _hostKeyCompletion = null;
        }

        ClearSessionPassphrase();
        credential?.TrySetCanceled();
        hostKey?.TrySetResult(HostKeyDecision.Reject);
        IsCredentialDialogOpen = false;
        IsHostKeyDialogOpen = false;
        CredentialValue = string.Empty;
    }

    public void CancelPendingRequests()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CompleteCredential(null);
        CompleteHostKey(HostKeyDecision.Reject);
    }

    private bool CanConfirmCredential() =>
        IsCredentialDialogOpen &&
        (!IsCredentialValueRequired || CredentialValue.Length > 0);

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
        if (_credentialRequest is { Kind: SshCredentialKind.PrivateKeyPassphrase } request &&
            FileInteraction is { } files)
        {
            files.ClearSessionPassphrase();
            files._sessionPassphrase = (request, secret.Copy());
        }
        CredentialValue = string.Empty;
        IsCredentialDialogOpen = false;
        completion.TrySetResult(secret);
    }

    [RelayCommand]
    private void CancelCredential() => CompleteCredential(null);

    [RelayCommand]
    private void ConfirmHostKey()
    {
        var challenge = _hostKeyChallenge;
        var decision = challenge?.State == HostKeyTrustState.Changed
            ? HostKeyDecision.Replace
            : HostKeyDecision.Trust;
        CompleteHostKey(decision);
    }

    [RelayCommand]
    private void TrustHostKeyOnce()
    {
        if (_hostKeyChallenge?.State == HostKeyTrustState.Unknown)
        {
            CompleteHostKey(HostKeyDecision.TrustOnce);
        }
    }

    [RelayCommand]
    private void RejectHostKey() => CompleteHostKey(HostKeyDecision.Reject);

    private void OpenCredentialDialog(
        SshCredentialRequest request,
        TaskCompletionSource<SecretMaterial?> completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetCanceled();
            return;
        }

        if (_sessionPassphrase is { } cached &&
            request.Kind == SshCredentialKind.PrivateKeyPassphrase &&
            request.Host.Id == cached.Request.Host.Id &&
            request.Host.PrivateKeyReference == cached.Request.Host.PrivateKeyReference &&
            request.Host.SshOptions.PrivateKeyPassphraseReference == cached.Request.Host.SshOptions.PrivateKeyPassphraseReference &&
            HostIdentityComparer.AreSameEndpoint(request.Host, cached.Request.Host))
        {
            completion.SetResult(cached.Secret.Copy());
            return;
        }

        _credentialRequest = request;
        IsCredentialValueRequired =
            request.Kind == SshCredentialKind.Password;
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

    private void OpenHostKeyDialog(
        HostKeyChallenge challenge,
        TaskCompletionSource<HostKeyDecision> completion)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            completion.TrySetResult(HostKeyDecision.Reject);
            return;
        }

        _hostKeyChallenge = challenge;
        var changed = challenge.State == HostKeyTrustState.Changed;
        HostKeyEndpoint = challenge.Endpoint.Authority;
        HostKeyAlgorithm = challenge.Algorithm;
        HostKeyFingerprint = challenge.Sha256Fingerprint;
        PreviousHostKeyFingerprint = challenge.PreviousSha256Fingerprint ?? string.Empty;
        CanTrustHostKeyOnce = !changed;
        NotifyHostKeyChanged();
        IsHostKeyDialogOpen = true;

        TaskCompletionSource<HostKeyDecision>? previous;
        lock (_gate)
        {
            previous = _hostKeyCompletion;
            _hostKeyCompletion = completion;
        }

        previous?.TrySetResult(HostKeyDecision.Reject);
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
        IsCredentialValueRequired = false;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = false;
        completion?.TrySetResult(secret);
    }

    private void CompleteHostKey(HostKeyDecision decision)
    {
        TaskCompletionSource<HostKeyDecision>? completion;
        lock (_gate)
        {
            completion = _hostKeyCompletion;
            _hostKeyCompletion = null;
        }

        _hostKeyChallenge = null;
        CanTrustHostKeyOnce = false;
        NotifyHostKeyChanged();
        IsHostKeyDialogOpen = false;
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
        IsCredentialValueRequired = false;
        NotifyCredentialChanged();
        IsCredentialDialogOpen = false;
        completion.TrySetCanceled(token);
    }

    private void CancelHostKeyDialog(
        TaskCompletionSource<HostKeyDecision> completion,
        CancellationToken token)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_hostKeyCompletion, completion))
            {
                return;
            }

            _hostKeyCompletion = null;
        }

        _hostKeyChallenge = null;
        NotifyHostKeyChanged();
        IsHostKeyDialogOpen = false;
        completion.TrySetCanceled(token);
    }

    private void NotifyCredentialChanged()
    {
        OnPropertyChanged(nameof(CredentialTitle));
        OnPropertyChanged(nameof(CredentialDescription));
        OnPropertyChanged(nameof(CredentialLabel));
        OnPropertyChanged(nameof(CredentialError));
        OnPropertyChanged(nameof(HasCredentialError));
    }

    private void NotifyHostKeyChanged()
    {
        OnPropertyChanged(nameof(HostKeyTitle));
        OnPropertyChanged(nameof(HostKeyDescription));
        OnPropertyChanged(nameof(HostKeyActionLabel));
    }

    private static LocalizedMessage? DescribeCredentialProblem(
        SshCredentialRequest? request)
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
                    _ => "SecretStoreRead"
                }));
        }

        return request.ReferenceMissing
            ? new LocalizedMessage("CredentialReferenceMissing")
            : null;
    }

    partial void OnCredentialValueChanged(string value)
    {
        OnPropertyChanged(nameof(CanConfirmCredential));
    }

    partial void OnIsCredentialDialogOpenChanged(bool value)
    {
        if (!value)
        {
            CompleteCredential(null);
        }
    }

    partial void OnIsHostKeyDialogOpenChanged(bool value)
    {
        if (!value)
        {
            CompleteHostKey(HostKeyDecision.Reject);
        }
    }

    private sealed record CredentialCancellation(
        SshConnectionInteractionViewModel Owner,
        TaskCompletionSource<SecretMaterial?> Completion,
        CancellationToken Token);

    private sealed record HostKeyCancellation(
        SshConnectionInteractionViewModel Owner,
        TaskCompletionSource<HostKeyDecision> Completion,
        CancellationToken Token);
}
