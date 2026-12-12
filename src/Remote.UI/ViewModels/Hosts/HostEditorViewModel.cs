using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Remote.Core.Connections;
using Remote.Core.Hosts;
using Remote.Core.Security;
using Remote.Services.Hosts;
using Remote.UI.Models.Hosts;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Hosts;

public sealed partial class HostEditorViewModel : LocalizedObservableObject
{
    private enum LoginPasswordSource
    {
        Empty,
        Stored,
        User
    }

    private static readonly CredentialStrategy AskCredentialStrategy =
        CredentialStrategy.AskEveryTime;
    private static readonly CredentialStrategy StoredCredentialStrategy =
        CredentialStrategy.StoredReference;

    private readonly HostLibraryService _service;
    private readonly IReadOnlyList<string> _groups;
    private readonly Func<Task> _saved;
    private readonly Action<SecretCleanupResult>? _cleanupPending;
    private HostProfile? _original;
    private ConnectionProtocol _lastProtocol;
    private SshAuthenticationMethod _lastSshAuthenticationMethod;
    private bool _applyingProfile;
    private bool _syncingGroupSelection;
    private LoginPasswordSource _loginPasswordSource;
    private CancellationTokenSource? _loginPasswordLoadCancellation;

    public HostEditorViewModel(
        HostLibraryService service,
        IReadOnlyList<string> groups,
        HostProfile? original,
        Func<Task> saved,
        Action<SecretCleanupResult>? cleanupPending = null,
        string initialGroupPath = "")
    {
        _service = service;
        _groups = groups;
        _original = original;
        _saved = saved;
        _cleanupPending = cleanupPending;

        Name = original?.Name ?? string.Empty;
        Address = original?.Address ?? string.Empty;
        Username = original?.Username ?? string.Empty;
        _protocol = original?.Protocol ?? ConnectionProtocol.Ssh;
        _lastProtocol = _protocol;
        PortText = (original?.Port ?? HostProfileRules.GetDefaultPort(_protocol))
            .ToString(CultureInfo.InvariantCulture);
        TagsText = original is null ? string.Empty : string.Join(", ", original.Tags);
        Domain = original?.RdpOptions?.Domain ?? string.Empty;
        _sshAuthenticationMethod = original?.SshOptions?.AuthenticationMethod
            ?? SshAuthenticationMethod.Password;
        _lastSshAuthenticationMethod = _sshAuthenticationMethod;
        _credentialStrategy = original?.CredentialStrategy ?? AskCredentialStrategy;
        PrivateKeyReference = original?.PrivateKeyReference ?? string.Empty;
        PrivateKeyPassphraseReference =
            original?.SshOptions?.PrivateKeyPassphraseReference ?? string.Empty;

        GroupPath = HostProfileRules.NormalizeGroupPath(
            original?.GroupPath ?? initialGroupPath);
        GroupChoices = BuildGroupChoices(_groups, GroupPath);
        _selectedGroupChoice = GroupChoices.First(choice =>
            string.Equals(choice.Path, GroupPath, StringComparison.OrdinalIgnoreCase));
        IsOpen = true;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isOpen;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private string _address;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private string _username;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSsh))]
    [NotifyPropertyChangedFor(nameof(IsRdp))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialStrategy))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyReference))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyPassphraseReference))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private ConnectionProtocol _protocol;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesPasswordAuthentication))]
    [NotifyPropertyChangedFor(nameof(UsesPrivateKeyAuthentication))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialStrategy))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyReference))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyPassphraseReference))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private SshAuthenticationMethod _sshAuthenticationMethod;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesStoredCredential))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyPassphraseReference))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private CredentialStrategy _credentialStrategy;

    [ObservableProperty]
    private string _privateKeyReference;

    [ObservableProperty]
    private string _privateKeyPassphraseReference;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isChoosingPrivateKeyFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private string _loginPassword = string.Empty;

    [ObservableProperty]
    private bool _isLoginPasswordRevealed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isLoadingLoginPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private string _domain;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private string _portText;

    [ObservableProperty]
    private string _tagsText;

    [ObservableProperty]
    private string _groupPath;

    [ObservableProperty]
    private HostGroupChoice? _selectedGroupChoice;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isSaving;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isReloading;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isReloadRequired;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReloadCommand))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private bool _isMissing;

    [ObservableProperty]
    private IReadOnlyList<HostGroupChoice> _groupChoices = Array.Empty<HostGroupChoice>();

    private LocalizedMessage? _saveError;
    private LocalizedMessage? _nameError;
    private LocalizedMessage? _addressError;
    private LocalizedMessage? _usernameError;
    private LocalizedMessage? _portError;
    private LocalizedMessage? _domainError;
    private LocalizedMessage? _groupPathError;
    private LocalizedMessage? _loginPasswordError;
    private LocalizedMessage? _privateKeyReferenceError;

    public string Title =>
        Strings.Get(_original is null ? "CreateHostTitle" : "EditHostTitle");

    public string? SaveError => _saveError?.Text;

    public string? NameError => _nameError?.Text;

    public string? AddressError => _addressError?.Text;

    public string? UsernameError => _usernameError?.Text;

    public string? PortError => _portError?.Text;

    public string? DomainError => _domainError?.Text;

    public string? GroupPathError => _groupPathError?.Text;

    public string? LoginPasswordError => _loginPasswordError?.Text;

    public string? PrivateKeyReferenceError => _privateKeyReferenceError?.Text;

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveError);

    public bool HasGroupPathError => !string.IsNullOrWhiteSpace(GroupPathError);

    public bool CanCancel => !IsSaving && !IsReloading;

    public bool IsSsh => Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Protocol == ConnectionProtocol.Rdp;

    public bool UsesPasswordAuthentication =>
        SshAuthenticationMethod == SshAuthenticationMethod.Password;

    public bool UsesPrivateKeyAuthentication =>
        SshAuthenticationMethod == SshAuthenticationMethod.PrivateKey;

    public bool UsesStoredCredential => CredentialStrategy == StoredCredentialStrategy;

    public bool ShowCredentialStrategy =>
        IsRdp || UsesPasswordAuthentication || UsesStoredCredential;

    public bool ShowLoginPassword =>
        UsesStoredCredential &&
        (IsRdp || (IsSsh && UsesPasswordAuthentication));

    public bool ShowPrivateKeyReference =>
        IsSsh && UsesPrivateKeyAuthentication;

    public bool CanChoosePrivateKeyFile =>
        IsOpen && ShowPrivateKeyReference && CanSave();

    public bool ShowPrivateKeyPassphraseReference =>
        IsSsh &&
        UsesPrivateKeyAuthentication &&
        UsesStoredCredential &&
        !string.IsNullOrWhiteSpace(PrivateKeyPassphraseReference);

    public string LoginPasswordPlaceholder =>
        CanReuseStoredLoginPassword()
            ? Strings.Get("LoginPasswordKeep")
            : string.Empty;

    public string PrivateKeyPassphraseReferenceStatus =>
        string.IsNullOrWhiteSpace(_original?.SshOptions?.PrivateKeyPassphraseReference)
            ? Strings.Get("PrivateKeyPassphraseNotSaved")
            : Strings.Get("PrivateKeyPassphraseSaved");

    public void SetGroupPath(string? value)
    {
        var path = value?.Trim() ?? string.Empty;
        SetGroupPathError(null);
        GroupPath = path;
        RebuildGroupChoices(path);
    }

    internal void SetPrivateKeyFile(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            ReportPrivateKeyPickerError();
            return;
        }

        PrivateKeyReference = path;
        SetPrivateKeyReferenceError(null);
    }

    internal void ReportPrivateKeyPickerError()
    {
        SetPrivateKeyReferenceError(new LocalizedMessage("PrivateKeyFilePickerError"));
    }

    protected override void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SaveError));
        OnPropertyChanged(nameof(HasSaveError));
        OnPropertyChanged(nameof(NameError));
        OnPropertyChanged(nameof(AddressError));
        OnPropertyChanged(nameof(UsernameError));
        OnPropertyChanged(nameof(PortError));
        OnPropertyChanged(nameof(DomainError));
        OnPropertyChanged(nameof(GroupPathError));
        OnPropertyChanged(nameof(HasGroupPathError));
        OnPropertyChanged(nameof(LoginPasswordError));
        OnPropertyChanged(nameof(PrivateKeyReferenceError));
        OnPropertyChanged(nameof(LoginPasswordPlaceholder));
        OnPropertyChanged(nameof(PrivateKeyPassphraseReferenceStatus));
        RebuildGroupChoices(GroupPath);
    }

    partial void OnSelectedGroupChoiceChanged(HostGroupChoice? value)
    {
        if (_syncingGroupSelection || _applyingProfile)
        {
            return;
        }

        GroupPath = value?.Path ?? string.Empty;
        SetGroupPathError(null);
    }

    partial void OnAddressChanged(string value)
    {
        ClearStoredLoginPasswordForChangedTarget();
    }

    partial void OnPortTextChanged(string value)
    {
        ClearStoredLoginPasswordForChangedTarget();
    }

    partial void OnUsernameChanged(string value)
    {
        ClearStoredLoginPasswordForChangedTarget();
    }

    partial void OnDomainChanged(string value)
    {
        ClearStoredLoginPasswordForChangedTarget();
    }

    partial void OnLoginPasswordChanged(string value)
    {
        _loginPasswordSource = LoginPasswordSource.User;
    }

    partial void OnCredentialStrategyChanged(CredentialStrategy value)
    {
        if (!_applyingProfile && value == AskCredentialStrategy)
        {
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
        }
    }

    partial void OnProtocolChanged(ConnectionProtocol value)
    {
        if (IsSaving || _applyingProfile)
        {
            return;
        }

        var protocolChanged = _lastProtocol != value;
        var oldDefault = HostProfileRules.GetDefaultPort(_lastProtocol)
            .ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(PortText) ||
            string.Equals(PortText.Trim(), oldDefault, StringComparison.Ordinal))
        {
            PortText = HostProfileRules.GetDefaultPort(value)
                .ToString(CultureInfo.InvariantCulture);
        }

        _lastProtocol = value;
        if (protocolChanged)
        {
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
            CredentialStrategy = AskCredentialStrategy;
        }
    }

    partial void OnSshAuthenticationMethodChanged(SshAuthenticationMethod value)
    {
        if (IsSaving || _applyingProfile)
        {
            return;
        }

        var authenticationMethodChanged = _lastSshAuthenticationMethod != value;
        _lastSshAuthenticationMethod = value;
        if (authenticationMethodChanged)
        {
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
            CredentialStrategy = AskCredentialStrategy;
        }
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
        }
    }

    public async Task LoadStoredLoginPasswordAsync()
    {
        if (!IsOpen || !CanReuseStoredLoginPassword())
        {
            return;
        }

        var original = _original;
        if (original is null)
        {
            return;
        }

        CancelLoginPasswordLoad();
        var cancellation = new CancellationTokenSource();
        _loginPasswordLoadCancellation = cancellation;
        IsLoadingLoginPassword = true;
        SetSaveError(null);

        try
        {
            using var secret = await _service
                .ResolveStoredLoginPasswordAsync(original, cancellation.Token);
            if (!ReferenceEquals(_loginPasswordLoadCancellation, cancellation) ||
                !CanReuseStoredLoginPassword())
            {
                return;
            }

            if (_loginPasswordSource == LoginPasswordSource.User)
            {
                return;
            }

            if (secret is null)
            {
                SetSaveError(new LocalizedMessage("SecretStoreRead"));
                return;
            }

            var value = secret.CopyAsString();
            if (value.Length == 0)
            {
                SetSaveError(new LocalizedMessage("SecretStoreRead"));
                return;
            }

            LoginPassword = value;
            _loginPasswordSource = LoginPasswordSource.Stored;
            IsLoginPasswordRevealed = false;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (SecretStoreException)
        {
            if (ReferenceEquals(_loginPasswordLoadCancellation, cancellation))
            {
                SetSaveError(new LocalizedMessage("SecretStoreRead"));
            }
        }
        finally
        {
            if (ReferenceEquals(_loginPasswordLoadCancellation, cancellation))
            {
                IsLoadingLoginPassword = false;
                _loginPasswordLoadCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (CanCancel)
        {
            ClearLoginPasswordState();
            IsOpen = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave())
        {
            return;
        }

        ClearErrors();
        var draft = BuildDraft();
        if (draft is null)
        {
            return;
        }

        IsSaving = true;
        try
        {
            using var loginSecret = ShouldWriteLoginPassword(draft) &&
                                    LoginPassword.Length > 0
                ? SecretMaterial.FromString(LoginPassword)
                : null;
            LoginPassword = string.Empty;
            IsLoginPasswordRevealed = false;

            await Task.Run(async () =>
            {
                if (_original is null)
                {
                    if (loginSecret is null)
                    {
                        await _service.CreateAsync(draft);
                    }
                    else
                    {
                        await _service.CreateAsync(draft, loginSecret);
                    }
                }
                else if (loginSecret is null)
                {
                    await _service.UpdateAsync(draft);
                }
                else
                {
                    await _service.UpdateAsync(draft, loginSecret);
                }
            });

            IsOpen = false;
            await _saved();
        }
        catch (HostValidationException exception)
        {
            ApplyValidationErrors(exception);
        }
        catch (HostRevisionConflictException)
        {
            IsReloadRequired = true;
            SetSaveError(new LocalizedMessage("EditConflict"));
            await _saved();
        }
        catch (HostNotFoundException)
        {
            IsReloadRequired = false;
            IsMissing = true;
            SetSaveError(new LocalizedMessage("HostDeleted"));
            await _saved();
        }
        catch (HostSecretCleanupPendingException exception)
        {
            IsOpen = false;
            await _saved();
            _cleanupPending?.Invoke(exception.Cleanup);
        }
        catch (SecretStoreException exception)
        {
            SetSaveError(new LocalizedMessage(
                "SaveHostError",
                (Func<string>)(() => SecretCleanupText.Describe(
                    exception.Error))));
        }
        catch (Exception exception)
        {
            SetSaveError(new LocalizedMessage(
                "SaveHostError",
                exception.Message));
        }
        finally
        {
            ClearLoginPasswordState();
            IsSaving = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanReload))]
    private async Task ReloadAsync()
    {
        if (!CanReload() || _original is null)
        {
            return;
        }

        IsReloading = true;
        ClearErrors();
        ClearLoginPasswordState();
        try
        {
            var latest = await _service.GetAsync(_original.Id);
            if (latest is null)
            {
                IsReloadRequired = false;
                IsMissing = true;
                SetSaveError(new LocalizedMessage("HostDeleted"));
                await _saved();
                return;
            }

            _original = latest;
            OnPropertyChanged(nameof(Title));
            ApplyProfile(latest);
            IsReloadRequired = false;
            SetSaveError(null);
            await LoadStoredLoginPasswordAsync();
        }
        catch (Exception exception)
        {
            SetSaveError(new LocalizedMessage(
                "ReloadHostError",
                exception.Message));
        }
        finally
        {
            IsReloading = false;
        }
    }

    private bool CanSave()
    {
        return !IsSaving &&
               !IsReloading &&
               !IsChoosingPrivateKeyFile &&
               !IsLoadingLoginPassword &&
               !IsReloadRequired &&
               !IsMissing;
    }

    private bool CanReload()
    {
        return _original is not null &&
               IsReloadRequired &&
               !IsSaving &&
               !IsReloading &&
               !IsChoosingPrivateKeyFile &&
               !IsLoadingLoginPassword &&
               !IsMissing;
    }

    private void ApplyProfile(HostProfile profile)
    {
        _applyingProfile = true;
        try
        {
            _lastProtocol = profile.Protocol;
            _lastSshAuthenticationMethod =
                profile.SshOptions?.AuthenticationMethod ?? SshAuthenticationMethod.Password;
            Name = profile.Name;
            Address = profile.Address;
            Username = profile.Username;
            Protocol = profile.Protocol;
            PortText = profile.Port.ToString(CultureInfo.InvariantCulture);
            TagsText = string.Join(", ", profile.Tags);
            Domain = profile.RdpOptions?.Domain ?? string.Empty;
            SshAuthenticationMethod = _lastSshAuthenticationMethod;
            CredentialStrategy = profile.CredentialStrategy;
            PrivateKeyReference = profile.PrivateKeyReference ?? string.Empty;
            PrivateKeyPassphraseReference =
                profile.SshOptions?.PrivateKeyPassphraseReference ?? string.Empty;
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
            OnPropertyChanged(nameof(PrivateKeyPassphraseReferenceStatus));
            OnPropertyChanged(nameof(LoginPasswordPlaceholder));

            GroupPath = profile.GroupPath;
            RebuildGroupChoices(profile.GroupPath);
        }
        finally
        {
            _applyingProfile = false;
        }
    }

    private HostProfile? BuildDraft()
    {
        ClearStoredLoginPasswordForChangedTarget();
        var name = Name.Trim();
        var address = Address.Trim();
        var username = Username.Trim();
        var portValid = int.TryParse(
            PortText.Trim(),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var port);

        SetNameError(name.Length == 0
            ? new LocalizedMessage("NameRequired")
            : null);
        SetAddressError(address.Length == 0
            ? new LocalizedMessage("AddressRequired")
            : address.Any(char.IsWhiteSpace) ||
              address.Contains("/", StringComparison.Ordinal) ||
              address.Contains("\\", StringComparison.Ordinal) ||
              address.Contains("://", StringComparison.Ordinal)
                ? new LocalizedMessage("AddressInvalid")
                : null);
        SetUsernameError(username.Length == 0
            ? new LocalizedMessage("UsernameRequired")
            : null);
        SetPortError(!portValid || port is < 1 or > 65535
            ? new LocalizedMessage("PortInvalid")
            : null);
        SetDomainError(IsRdp ? ValidateOptionalText(Domain, 255) : null);
        var groupPath = ValidateGroupPath();
        var privateKeyReference = NullIfEmpty(PrivateKeyReference);
        SetPrivateKeyReferenceError(
            ShowPrivateKeyReference && privateKeyReference is null
                ? new LocalizedMessage("PrivateKeyReferenceRequired")
                : null);
        SetLoginPasswordError(
            ShowLoginPassword &&
            LoginPassword.Length == 0 &&
            !CanReuseStoredLoginPassword()
                ? new LocalizedMessage("LoginPasswordRequired")
                : null);

        if (NameError is not null ||
            AddressError is not null ||
            UsernameError is not null ||
            PortError is not null ||
            DomainError is not null ||
            GroupPathError is not null ||
            LoginPasswordError is not null ||
            PrivateKeyReferenceError is not null)
        {
            return null;
        }

        var tags = TagsText
            .Split([',', '，', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var baseline = _original ?? new HostProfile();
        var sshOptions = baseline.SshOptions ?? new SshOptions();
        var rdpOptions = baseline.RdpOptions ?? new RdpOptions();
        var credentialStrategy = baseline.CredentialStrategy;
        string? credentialReference = baseline.CredentialReference;
        string? storedPrivateKeyReference = baseline.PrivateKeyReference;

        if (Protocol == ConnectionProtocol.Ssh)
        {
            credentialStrategy = CredentialStrategy;
            if (UsesPasswordAuthentication)
            {
                credentialReference = UsesStoredCredential && CanReuseStoredLoginPassword()
                    ? baseline.CredentialReference
                    : null;
                storedPrivateKeyReference = null;
                sshOptions = sshOptions with
                {
                    AuthenticationMethod = SshAuthenticationMethod.Password,
                    PrivateKeyPassphraseReference = null
                };
            }
            else
            {
                credentialReference = null;
                storedPrivateKeyReference = privateKeyReference;
                sshOptions = sshOptions with
                {
                    AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                    PrivateKeyPassphraseReference = UsesStoredCredential
                        ? NullIfEmpty(PrivateKeyPassphraseReference)
                        : null
                };
            }
        }
        else
        {
            credentialStrategy = CredentialStrategy;
            credentialReference = UsesStoredCredential && CanReuseStoredLoginPassword()
                ? baseline.CredentialReference
                : null;
            storedPrivateKeyReference = null;
            sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
            rdpOptions = rdpOptions with { Domain = Domain.Trim() };
        }

        return baseline with
        {
            Name = name,
            Address = address,
            Port = port,
            Username = username,
            Protocol = Protocol,
            GroupPath = groupPath,
            Tags = tags,
            Notes = _original?.Notes ?? string.Empty,
            CredentialStrategy = credentialStrategy,
            CredentialReference = credentialReference,
            PrivateKeyReference = storedPrivateKeyReference,
            SshOptions = sshOptions,
            RdpOptions = rdpOptions
        };
    }

    private bool ShouldWriteLoginPassword(HostProfile draft)
    {
        if (_loginPasswordSource != LoginPasswordSource.User ||
            LoginPassword.Length == 0)
        {
            return false;
        }

        return draft.CredentialStrategy == StoredCredentialStrategy &&
               (draft.Protocol == ConnectionProtocol.Rdp ||
                (draft.Protocol == ConnectionProtocol.Ssh &&
                 (draft.SshOptions ?? new SshOptions()).AuthenticationMethod ==
                 SshAuthenticationMethod.Password));
    }

    private bool CanReuseStoredLoginPassword()
    {
        if (_original is null || !UsesStoredCredential)
        {
            return false;
        }

        if (!int.TryParse(
                PortText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var port) ||
            !IsSameTargetAsOriginal(port))
        {
            return false;
        }

        return Protocol switch
        {
            ConnectionProtocol.Ssh when UsesPasswordAuthentication =>
                HostSecretReferences.TryGetSshLogin(
                    _original.Id,
                    _original.CredentialReference,
                    out _),
            ConnectionProtocol.Rdp =>
                HostSecretReferences.TryGetRdpLogin(
                    _original.Id,
                    _original.CredentialReference,
                    out _),
            _ => false
        };
    }

    private bool IsSameTargetAsOriginal(int port)
    {
        var original = _original!;
        if (original.Protocol != Protocol)
        {
            return false;
        }

        try
        {
            var originalEndpoint = NetworkEndpoint.Create(original.Address, original.Port);
            var proposedEndpoint = NetworkEndpoint.Create(Address.Trim(), port);
            if (originalEndpoint.Host != proposedEndpoint.Host ||
                originalEndpoint.Port != proposedEndpoint.Port ||
                !string.Equals(original.Username.Trim(), Username.Trim(), StringComparison.Ordinal))
            {
                return false;
            }

            return Protocol != ConnectionProtocol.Rdp ||
                   string.Equals(
                       (original.RdpOptions?.Domain ?? string.Empty).Trim(),
                       Domain.Trim(),
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static LocalizedMessage? ValidateOptionalText(
        string value,
        int maxLength)
    {
        var normalized = value.Trim();
        if (normalized.Length > maxLength)
        {
            return new LocalizedMessage("ValueTooLong");
        }

        return normalized.Any(char.IsControl)
            ? new LocalizedMessage("ValueInvalid")
            : null;
    }

    private string ValidateGroupPath()
    {
        SetGroupPathError(null);
        try
        {
            return HostProfileRules.NormalizeGroupPath(GroupPath);
        }
        catch (HostValidationException exception)
        {
            SetGroupPathError(DescribeError(
                exception.Errors.FirstOrDefault()?.Field ?? "groupPath",
                exception.Errors.FirstOrDefault()?.Code ?? "invalid"));
            return GroupPath.Trim();
        }
    }

    private void ClearErrors()
    {
        SetNameError(null);
        SetAddressError(null);
        SetUsernameError(null);
        SetPortError(null);
        SetDomainError(null);
        SetGroupPathError(null);
        SetLoginPasswordError(null);
        SetPrivateKeyReferenceError(null);
        SetSaveError(null);
    }

    private void ApplyValidationErrors(HostValidationException exception)
    {
        foreach (var error in exception.Errors)
        {
            var message = DescribeError(error.Field, error.Code);
            switch (error.Field)
            {
                case "name":
                    SetNameError(message);
                    break;
                case "address":
                    SetAddressError(message);
                    break;
                case "username":
                    SetUsernameError(message);
                    break;
                case "port":
                    SetPortError(message);
                    break;
                case "groupPath":
                    SetGroupPathError(message);
                    break;
                case "rdpDomain":
                    SetDomainError(message);
                    break;
                case "loginPassword":
                    SetLoginPasswordError(message);
                    break;
                case "credentialReference":
                    SetLoginPasswordError(message);
                    break;
                case "privateKeyReference":
                    SetPrivateKeyReferenceError(message);
                    break;
                default:
                    SetSaveError(message);
                    break;
            }
        }
    }

    private static LocalizedMessage DescribeError(string field, string code)
    {
        var key = (field, code) switch
        {
            ("name", "required") => "NameRequired",
            ("address", "required") => "AddressRequired",
            ("address", "invalid") => "AddressInvalid",
            ("username", "required") => "UsernameRequired",
            ("port", "out-of-range") => "PortInvalid",
            ("groupPath", "too-long") => "ValueTooLong",
            ("groupPath", "invalid-character") => "GroupPathInvalid",
            ("rdpDomain", "too-long") => "ValueTooLong",
            ("rdpDomain", "invalid-character") => "ValueInvalid",
            ("loginPassword", "empty") => "LoginPasswordRequired",
            ("credentialReference", "required-for-stored-strategy") =>
                "LoginPasswordRequired",
            ("privateKeyReference", "required-for-stored-strategy") =>
                "PrivateKeyReferenceRequired",
            (_, "too-long") => "ValueTooLong",
            _ => "ValueInvalid"
        };
        return new LocalizedMessage(key);
    }

    private static string? NullIfEmpty(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private void ClearStoredLoginPasswordForChangedTarget()
    {
        if (_applyingProfile || CanReuseStoredLoginPassword())
        {
            return;
        }

        if (_loginPasswordSource == LoginPasswordSource.Stored)
        {
            ClearLoginPasswordState();
            return;
        }

        CancelLoginPasswordLoad();
    }

    private void ClearLoginPasswordState()
    {
        CancelLoginPasswordLoad();
        LoginPassword = string.Empty;
        _loginPasswordSource = LoginPasswordSource.Empty;
        IsLoginPasswordRevealed = false;
    }

    private void CancelLoginPasswordLoad()
    {
        var cancellation = _loginPasswordLoadCancellation;
        _loginPasswordLoadCancellation = null;
        IsLoadingLoginPassword = false;
        cancellation?.Cancel();
    }

    private void SetSaveError(LocalizedMessage? value)
    {
        SetError(
            ref _saveError,
            value,
            nameof(SaveError),
            nameof(HasSaveError));
    }

    private void SetNameError(LocalizedMessage? value)
    {
        SetError(ref _nameError, value, nameof(NameError));
    }

    private void SetAddressError(LocalizedMessage? value)
    {
        SetError(ref _addressError, value, nameof(AddressError));
    }

    private void SetUsernameError(LocalizedMessage? value)
    {
        SetError(ref _usernameError, value, nameof(UsernameError));
    }

    private void SetPortError(LocalizedMessage? value)
    {
        SetError(ref _portError, value, nameof(PortError));
    }

    private void SetDomainError(LocalizedMessage? value)
    {
        SetError(ref _domainError, value, nameof(DomainError));
    }

    private void SetGroupPathError(LocalizedMessage? value)
    {
        SetError(
            ref _groupPathError,
            value,
            nameof(GroupPathError),
            nameof(HasGroupPathError));
    }

    private void SetLoginPasswordError(LocalizedMessage? value)
    {
        SetError(
            ref _loginPasswordError,
            value,
            nameof(LoginPasswordError));
    }

    private void SetPrivateKeyReferenceError(LocalizedMessage? value)
    {
        SetError(
            ref _privateKeyReferenceError,
            value,
            nameof(PrivateKeyReferenceError));
    }

    private void SetError(
        ref LocalizedMessage? field,
        LocalizedMessage? value,
        string property,
        string? dependentProperty = null)
    {
        if (ReferenceEquals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(property);
        if (dependentProperty is not null)
        {
            OnPropertyChanged(dependentProperty);
        }
    }

    private static IReadOnlyList<HostGroupChoice> BuildGroupChoices(
        IReadOnlyList<string> groups,
        string currentGroup)
    {
        var choices = new List<HostGroupChoice>
        {
            HostGroupChoice.Localized("GroupNone", string.Empty)
        };
        choices.AddRange(groups
            .Where(group => group.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(group => new HostGroupChoice(group, group)));

        if (currentGroup.Length > 0 &&
            choices.All(choice =>
                !string.Equals(choice.Path, currentGroup, StringComparison.OrdinalIgnoreCase)))
        {
            choices.Add(new HostGroupChoice(currentGroup, currentGroup));
        }

        return choices;
    }

    private void RebuildGroupChoices(string path)
    {
        _syncingGroupSelection = true;
        try
        {
            GroupChoices = BuildGroupChoices(_groups, path);
            SelectedGroupChoice = GroupChoices.First(choice =>
                string.Equals(choice.Path, path, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _syncingGroupSelection = false;
        }
    }
}
