using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Hosts;
using NestDeck.Terminal.Serial;
using NestDeck.Models.Hosts;
using NestDeck.Platform;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Hosts;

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
    private readonly IReadOnlyList<HostProfile> _availableHosts;
    private readonly Func<Task> _saved;
    private readonly Action<SecretCleanupResult>? _cleanupPending;
    private readonly Func<IReadOnlyList<SerialPortInfo>> _serialPorts;
    private HostProfile? _original;
    private ConnectionProtocol _lastProtocol;
    private SshAuthenticationMethod _lastSshAuthenticationMethod;
    private bool _applyingProfile;
    private bool _syncingGroupSelection;
    private bool _syncingSerialPortSelection;
    private LoginPasswordSource _loginPasswordSource;
    private CancellationTokenSource? _loginPasswordLoadCancellation;

    public HostEditorViewModel(
        HostLibraryService service,
        IReadOnlyList<string> groups,
        HostProfile? original,
        Func<Task> saved,
        Action<SecretCleanupResult>? cleanupPending = null,
        string initialGroupPath = "",
        Func<IReadOnlyList<SerialPortInfo>>? serialPorts = null,
        IReadOnlyList<HostProfile>? availableHosts = null)
    {
        _service = service;
        _groups = groups;
        _availableHosts = availableHosts ?? [];
        _original = original;
        _saved = saved;
        _cleanupPending = cleanupPending;
        _serialPorts = serialPorts ?? SerialPortEnumerator.List;

        Name = original?.Name ?? string.Empty;
        Address = original?.Protocol == ConnectionProtocol.Local ? string.Empty : original?.Address ?? string.Empty;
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
        LoadSshNetwork(original);
        _credentialStrategy = original?.CredentialStrategy ?? AskCredentialStrategy;
        PrivateKeyReference = original?.PrivateKeyReference ?? string.Empty;
        var telnet = original?.TelnetOptions ?? new TelnetOptions();
        _telnetTerminalType = telnet.TerminalType;
        _telnetEnterMode = telnet.EnterMode;
        _telnetRequestBinary = telnet.RequestBinary;
        _telnetLocalEcho = telnet.LocalEcho;
        var serial = original?.SerialOptions ?? new SerialOptions();
        _serialBaudRateText = serial.BaudRate.ToString(CultureInfo.InvariantCulture);
        _serialDataBitsText = serial.DataBits.ToString(CultureInfo.InvariantCulture);
        _serialStopBits = serial.StopBits;
        _serialParity = serial.Parity;
        _serialFlowControl = serial.FlowControl;
        _serialDtr = serial.Dtr;
        _serialRts = serial.Rts;
        _serialEnterMode = serial.EnterMode;
        _serialLocalEcho = serial.LocalEcho;
        _serialImplicitLf = serial.ImplicitLf;
        _serialImplicitCr = serial.ImplicitCr;
        _serialTxDelayPerByteText = serial.TxDelayPerByteMs.ToString(
            CultureInfo.InvariantCulture);
        _serialTxDelayPerLineText = serial.TxDelayPerLineMs.ToString(
            CultureInfo.InvariantCulture);
        var vnc = original?.VncOptions ?? new VncOptions();
        _vncSecurity = vnc.Security;
        _vncShared = vnc.Shared;
        _vncEncoding = vnc.Encoding;
        _vncCompressionLevelText = vnc.CompressionLevel.ToString(
            CultureInfo.InvariantCulture);
        _vncTextClipboardEnabled = vnc.TextClipboardEnabled;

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
    [NotifyPropertyChangedFor(nameof(IsTelnet))]
    [NotifyPropertyChangedFor(nameof(IsSerial))]
    [NotifyPropertyChangedFor(nameof(IsVnc))]
    [NotifyPropertyChangedFor(nameof(IsLocal))]
    [NotifyPropertyChangedFor(nameof(ProtocolIndex))]
    [NotifyPropertyChangedFor(nameof(ShowPort))]
    [NotifyPropertyChangedFor(nameof(ShowUsername))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialOptions))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyReference))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyPassphrase))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private ConnectionProtocol _protocol;

    [ObservableProperty]
    private IReadOnlyList<string> _localShellChoices = [];

    [ObservableProperty]
    private string? _selectedLocalShell;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesPasswordAuthentication))]
    [NotifyPropertyChangedFor(nameof(UsesPrivateKeyAuthentication))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyReference))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyPassphrase))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(CanChoosePrivateKeyFile))]
    private SshAuthenticationMethod _sshAuthenticationMethod;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesStoredCredential))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(ShowPrivateKeyPassphrase))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private CredentialStrategy _credentialStrategy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private string _privateKeyReference;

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
    private string _telnetTerminalType;

    [ObservableProperty]
    private TelnetEnterMode _telnetEnterMode;

    [ObservableProperty]
    private bool _telnetRequestBinary;

    [ObservableProperty]
    private TelnetLocalEcho _telnetLocalEcho;

    [ObservableProperty]
    private string _serialBaudRateText;

    [ObservableProperty]
    private string _serialDataBitsText;

    [ObservableProperty]
    private SerialStopBits _serialStopBits;

    [ObservableProperty]
    private SerialParity _serialParity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetSerialRts))]
    private SerialFlowControl _serialFlowControl;

    [ObservableProperty]
    private bool _serialDtr;

    [ObservableProperty]
    private bool _serialRts;

    [ObservableProperty]
    private SerialEnterMode _serialEnterMode;

    [ObservableProperty]
    private bool _serialLocalEcho;

    [ObservableProperty]
    private bool _serialImplicitLf;

    [ObservableProperty]
    private bool _serialImplicitCr;

    [ObservableProperty]
    private string _serialTxDelayPerByteText;

    [ObservableProperty]
    private string _serialTxDelayPerLineText;

    [ObservableProperty]
    private IReadOnlyList<SerialPortChoice> _serialPortChoices =
        Array.Empty<SerialPortChoice>();

    [ObservableProperty]
    private SerialPortChoice? _selectedSerialPortChoice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SerialPortsPlaceholder))]
    private bool _serialPortsReadFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUsername))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialOptions))]
    [NotifyPropertyChangedFor(nameof(ShowLoginPassword))]
    [NotifyPropertyChangedFor(nameof(LoginPasswordPlaceholder))]
    private VncSecurityMode _vncSecurity;

    [ObservableProperty]
    private bool _vncShared;

    [ObservableProperty]
    private VncEncodingPreference _vncEncoding;

    [ObservableProperty]
    private string _vncCompressionLevelText;

    [ObservableProperty]
    private bool _vncTextClipboardEnabled;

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
    private LocalizedMessage? _optionsError;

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

    public string? OptionsError => _optionsError?.Text;

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveError);

    public bool HasGroupPathError => !string.IsNullOrWhiteSpace(GroupPathError);

    public bool HasOptionsError => !string.IsNullOrWhiteSpace(OptionsError);

    public bool CanCancel => !IsSaving && !IsReloading;

    public int ProtocolIndex
    {
        get => Protocol switch
        {
            ConnectionProtocol.Ssh => 0,
            ConnectionProtocol.Rdp => 1,
            ConnectionProtocol.Telnet => 2,
            ConnectionProtocol.Serial => 3,
            ConnectionProtocol.Vnc => 4,
            ConnectionProtocol.Local => 5,
            _ => 0
        };
        set => Protocol = value switch
        {
            1 => ConnectionProtocol.Rdp,
            2 => ConnectionProtocol.Telnet,
            3 => ConnectionProtocol.Serial,
            4 => ConnectionProtocol.Vnc,
            5 => ConnectionProtocol.Local,
            _ => ConnectionProtocol.Ssh
        };
    }

    public bool IsSsh => Protocol == ConnectionProtocol.Ssh;

    public bool IsRdp => Protocol == ConnectionProtocol.Rdp;

    public bool IsTelnet => Protocol == ConnectionProtocol.Telnet;

    public bool IsSerial => Protocol == ConnectionProtocol.Serial;

    public bool CanSetSerialRts => SerialFlowControl is not (SerialFlowControl.RtsCts or SerialFlowControl.Both);

    public bool IsVnc => Protocol == ConnectionProtocol.Vnc;

    public bool IsLocal => Protocol == ConnectionProtocol.Local;

    public bool ShowPort => HostProfileRules.UsesNetworkEndpoint(Protocol);

    public bool ShowUsername => ShowCredentialOptions &&
        (!IsVnc || VncSecurity != VncSecurityMode.VncAuthentication);

    public bool ShowCredentialOptions =>
        IsSsh || IsRdp || IsVnc && VncSecurity != VncSecurityMode.None;

    public string SerialPortsPlaceholder =>
        Strings.Get(SerialPortsReadFailed ? "SerialPortsReadFailed" : "SerialPortsSelect");

    public bool UsesPasswordAuthentication =>
        SshAuthenticationMethod == SshAuthenticationMethod.Password;

    public bool UsesPrivateKeyAuthentication =>
        SshAuthenticationMethod == SshAuthenticationMethod.PrivateKey;

    public bool UsesStoredCredential => CredentialStrategy == StoredCredentialStrategy;

    public bool ShowLoginPassword =>
        UsesStoredCredential && ShowCredentialOptions && !ShowPrivateKeyReference;

    public bool ShowPrivateKeyReference =>
        IsSsh && UsesPrivateKeyAuthentication;

    public bool CanChoosePrivateKeyFile =>
        IsOpen && ShowPrivateKeyReference && CanSave();

    public bool ShowPrivateKeyPassphrase => ShowPrivateKeyReference && UsesStoredCredential;

    public string LoginPasswordPlaceholder =>
        CanReuseStoredLoginPassword() ? Strings.Get("LoginPasswordKeep") : string.Empty;

    public void SetGroupPath(string? value)
    {
        var path = value?.Trim() ?? string.Empty;
        SetGroupPathError(null);
        GroupPath = path;
        RebuildGroupChoices(path);
    }

    [RelayCommand]
    private void RefreshSerialPorts() => LoadSerialPorts();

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
        OnPropertyChanged(nameof(SshNetworkAction));
        OnPropertyChanged(nameof(ProxyPasswordPlaceholder));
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
        OnPropertyChanged(nameof(OptionsError));
        OnPropertyChanged(nameof(HasOptionsError));
        OnPropertyChanged(nameof(LoginPasswordPlaceholder));
        OnPropertyChanged(nameof(SerialPortsPlaceholder));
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
        SyncSerialPortSelection(value);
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

    partial void OnPrivateKeyReferenceChanged(string value)
    {
        if (!_applyingProfile && ShowPrivateKeyReference)
        {
            ClearStoredLoginPasswordForChangedTarget();
        }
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
        if (IsLocal && LocalShellChoices.Count == 0)
        {
            LoadLocalShells();
        }

        if (value == ConnectionProtocol.Serial)
        {
            LoadSerialPorts();
        }
        else
        {
            ClearSerialPortChoices();
        }

        if (protocolChanged)
        {
            IsSshNetworkOpen = false;
            ProxyPassword = string.Empty;
            SetOptionsError(null);
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
            CredentialStrategy = AskCredentialStrategy;
        }
    }

    partial void OnVncSecurityChanged(VncSecurityMode value)
    {
        if (!_applyingProfile && IsVnc && value == VncSecurityMode.None)
        {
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
            CredentialStrategy = UsesPrivateKeyAuthentication ? StoredCredentialStrategy : AskCredentialStrategy;
        }
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            ProxyPassword = string.Empty;
            SetLoginPasswordError(null);
            ClearLoginPasswordState();
        }
        else if (IsSerial)
        {
            LoadSerialPorts();
        }
        else if (IsLocal)
        {
            LoadLocalShells();
        }
    }

    private void LoadLocalShells()
    {
        LocalShellChoices = LocalShell.Installed().Select(shell => shell.Name).ToArray();
        SelectedLocalShell = _original?.Protocol == ConnectionProtocol.Local
            ? LocalShellChoices.FirstOrDefault(name => name == _original.Address)
            : LocalShellChoices.FirstOrDefault();
    }

    partial void OnSelectedLocalShellChanged(string? value)
    {
        if (IsLocal && value is not null)
        {
            SetOptionsError(null);
        }
    }

    partial void OnSelectedSerialPortChoiceChanged(
        SerialPortChoice? value)
    {
        if (_syncingSerialPortSelection || value is null)
        {
            return;
        }

        Address = value.PortName;
        SetAddressError(null);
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
            IsSshNetworkOpen = false;
            return;
        }

        if (IsSsh)
        {
            try
            {
                draft = draft with { SshOptions = BuildSshNetwork(draft.SshOptions) };
            }
            catch (HostValidationException error)
            {
                ApplyValidationErrors(error);
                return;
            }
        }

        IsSaving = true;
        try
        {
            using var loginSecret = _loginPasswordSource == LoginPasswordSource.User &&
                                    LoginPassword.Length > 0 &&
                                    (ShowLoginPassword || ShowPrivateKeyPassphrase)
                ? SecretMaterial.FromString(LoginPassword)
                : null;
            using var proxySecret = IsSsh && HasProxy && ProxyPassword.Length > 0
                ? SecretMaterial.FromString(ProxyPassword)
                : null;
            LoginPassword = string.Empty;
            IsLoginPasswordRevealed = false;
            ProxyPassword = string.Empty;

            await Task.Run(() => _original is null
                ? _service.CreateAsync(draft, loginSecret, proxySecret)
                : _service.UpdateAsync(draft, loginSecret, proxySecret));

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
            Address = profile.Protocol == ConnectionProtocol.Local ? string.Empty : profile.Address;
            Username = profile.Username;
            Protocol = profile.Protocol;
            if (IsLocal)
            {
                LoadLocalShells();
            }
            PortText = profile.Port.ToString(CultureInfo.InvariantCulture);
            TagsText = string.Join(", ", profile.Tags);
            Domain = profile.RdpOptions?.Domain ?? string.Empty;
            SshAuthenticationMethod = _lastSshAuthenticationMethod;
            LoadSshNetwork(profile);
            CredentialStrategy = profile.CredentialStrategy;
            PrivateKeyReference = profile.PrivateKeyReference ?? string.Empty;
            var telnet = profile.TelnetOptions ?? new TelnetOptions();
            TelnetTerminalType = telnet.TerminalType;
            TelnetEnterMode = telnet.EnterMode;
            TelnetRequestBinary = telnet.RequestBinary;
            TelnetLocalEcho = telnet.LocalEcho;
            var serial = profile.SerialOptions ?? new SerialOptions();
            SerialBaudRateText = serial.BaudRate.ToString(CultureInfo.InvariantCulture);
            SerialDataBitsText = serial.DataBits.ToString(CultureInfo.InvariantCulture);
            SerialStopBits = serial.StopBits;
            SerialParity = serial.Parity;
            SerialFlowControl = serial.FlowControl;
            SerialDtr = serial.Dtr;
            SerialRts = serial.Rts;
            SerialEnterMode = serial.EnterMode;
            SerialLocalEcho = serial.LocalEcho;
            SerialImplicitLf = serial.ImplicitLf;
            SerialImplicitCr = serial.ImplicitCr;
            SerialTxDelayPerByteText = serial.TxDelayPerByteMs.ToString(
                CultureInfo.InvariantCulture);
            SerialTxDelayPerLineText = serial.TxDelayPerLineMs.ToString(
                CultureInfo.InvariantCulture);
            if (profile.Protocol == ConnectionProtocol.Serial)
            {
                LoadSerialPorts();
            }
            else
            {
                ClearSerialPortChoices();
            }
            var vnc = profile.VncOptions ?? new VncOptions();
            VncSecurity = vnc.Security;
            VncShared = vnc.Shared;
            VncEncoding = vnc.Encoding;
            VncCompressionLevelText = vnc.CompressionLevel.ToString(
                CultureInfo.InvariantCulture);
            VncTextClipboardEnabled = vnc.TextClipboardEnabled;
            SetLoginPasswordError(null);
            SetOptionsError(null);
            ClearLoginPasswordState();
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
        var baseline = _original ?? new HostProfile();
        var name = Name.Trim();
        var address = IsLocal ? SelectedLocalShell ?? string.Empty : Address.Trim();
        var username = ShowUsername ? Username.Trim() : string.Empty;
        var port = HostProfileRules.GetDefaultPort(Protocol);
        var portValid = !ShowPort || int.TryParse(
            PortText.Trim(),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out port);
        var serialBaseline = baseline.SerialOptions ?? new SerialOptions();
        var baudRate = serialBaseline.BaudRate;
        var dataBits = serialBaseline.DataBits;
        var baudValid = !IsSerial || (
            int.TryParse(
                SerialBaudRateText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out baudRate) &&
            baudRate is >= 1 and <= 4_000_000);
        var dataBitsValid = !IsSerial || (
            int.TryParse(
                SerialDataBitsText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out dataBits) &&
            dataBits is >= 5 and <= 8);
        var txDelayPerByte = serialBaseline.TxDelayPerByteMs;
        var txDelayPerLine = serialBaseline.TxDelayPerLineMs;
        var txDelayPerByteValid = !IsSerial || (
            int.TryParse(
                SerialTxDelayPerByteText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out txDelayPerByte) &&
            txDelayPerByte is >= 0 and <= 1000);
        var txDelayPerLineValid = !IsSerial || (
            int.TryParse(
                SerialTxDelayPerLineText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out txDelayPerLine) &&
            txDelayPerLine is >= 0 and <= 1000);
        var vncBaseline = baseline.VncOptions ?? new VncOptions();
        var compressionLevel = vncBaseline.CompressionLevel;
        var compressionValid = !IsVnc || (
            int.TryParse(
                VncCompressionLevelText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out compressionLevel) &&
            compressionLevel is >= 0 and <= 9);

        SetNameError(name.Length == 0
            ? new LocalizedMessage("NameRequired")
            : null);
        var invalidAddress = !ShowPort
            ? address.Any(char.IsControl) ||
              address.Contains("://", StringComparison.Ordinal)
            : address.Any(char.IsWhiteSpace) ||
              address.Any(char.IsControl) ||
              address.Contains("/", StringComparison.Ordinal) ||
              address.Contains("\\", StringComparison.Ordinal) ||
              address.Contains("://", StringComparison.Ordinal);
        SetAddressError(!IsLocal && address.Length == 0
            ? new LocalizedMessage("AddressRequired")
            : invalidAddress
                ? new LocalizedMessage("AddressInvalid")
                : null);
        SetUsernameError(username.Length == 0 && (IsSsh || IsRdp)
            ? new LocalizedMessage("UsernameRequired")
            : null);
        SetPortError(!portValid || port is < 1 or > 65535
            ? new LocalizedMessage("PortInvalid")
            : null);
        SetDomainError(IsRdp ? ValidateOptionalText(Domain, 255) : null);
        SetOptionsError(IsSerial &&
            (!baudValid ||
             !dataBitsValid ||
             !txDelayPerByteValid ||
             !txDelayPerLineValid)
            ? new LocalizedMessage("SerialOptionsInvalid")
            : IsVnc && !compressionValid
                ? new LocalizedMessage("VncCompressionInvalid")
                : null);
        var groupPath = ValidateGroupPath();
        if (IsLocal && !LocalShellChoices.Contains(address))
        {
            SetOptionsError(new LocalizedMessage("LocalShellRequired"));
        }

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
            OptionsError is not null ||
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
        var sshOptions = baseline.SshOptions ?? new SshOptions();
        var rdpOptions = baseline.RdpOptions ?? new RdpOptions();
        var telnetOptions = baseline.TelnetOptions ?? new TelnetOptions();
        if (IsTelnet)
        {
            telnetOptions = telnetOptions with
            {
                TerminalType = TelnetTerminalType,
                EnterMode = TelnetEnterMode,
                RequestBinary = TelnetRequestBinary,
                LocalEcho = TelnetLocalEcho
            };
        }
        var serialOptions = serialBaseline with
        {
            BaudRate = baudRate,
            DataBits = dataBits,
            StopBits = SerialStopBits,
            Parity = SerialParity,
            FlowControl = SerialFlowControl,
            Dtr = SerialDtr,
            Rts = SerialRts,
            EnterMode = SerialEnterMode,
            LocalEcho = SerialLocalEcho,
            ImplicitLf = SerialImplicitLf,
            ImplicitCr = SerialImplicitCr,
            TxDelayPerByteMs = txDelayPerByte,
            TxDelayPerLineMs = txDelayPerLine
        };
        var vncOptions = vncBaseline with
        {
            Security = VncSecurity,
            Shared = VncShared,
            Encoding = VncEncoding,
            CompressionLevel = compressionLevel,
            TextClipboardEnabled = VncTextClipboardEnabled
        };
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
                    PrivateKeyPassphraseReference = CanReuseStoredLoginPassword() &&
                                                    _loginPasswordSource != LoginPasswordSource.User
                        ? sshOptions.PrivateKeyPassphraseReference
                        : null
                };
            }
        }
        else if (Protocol == ConnectionProtocol.Rdp)
        {
            credentialStrategy = CredentialStrategy;
            credentialReference = UsesStoredCredential && CanReuseStoredLoginPassword()
                ? baseline.CredentialReference
                : null;
            storedPrivateKeyReference = null;
            sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
            rdpOptions = rdpOptions with { Domain = Domain.Trim() };
        }
        else
        {
            credentialStrategy = ShowCredentialOptions ? CredentialStrategy : AskCredentialStrategy;
            credentialReference = CanReuseStoredLoginPassword() ? baseline.CredentialReference : null;
            storedPrivateKeyReference = null;
            sshOptions = sshOptions with { PrivateKeyPassphraseReference = null };
            rdpOptions = rdpOptions with
            {
                Domain = string.Empty,
                GatewayCredentialReference = null
            };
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
            RdpOptions = rdpOptions,
            TelnetOptions = telnetOptions,
            SerialOptions = serialOptions,
            VncOptions = vncOptions
        };
    }

    private bool CanReuseStoredLoginPassword()
    {
        if (_original is null || !(ShowLoginPassword || ShowPrivateKeyPassphrase))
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

        if (IsSsh && (SshAuthenticationMethod != (_original.SshOptions?.AuthenticationMethod ?? SshAuthenticationMethod.Password) ||
                      UsesPrivateKeyAuthentication && PrivateKeyReference != _original.PrivateKeyReference))
        {
            return false;
        }

        return HostSecretReferences.TryGetLogin(_original, out _);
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
                !string.Equals(original.Username.Trim(), ShowUsername ? Username.Trim() : string.Empty, StringComparison.Ordinal))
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
        SetOptionsError(null);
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
                case "sshJumpHost":
                case "sshProxy":
                case "sshProxyPassword":
                case "sshTunnel":
                    IsSshNetworkOpen = true;
                    SetOptionsError(message);
                    break;
                case "serialBaudRate":
                case "serialDataBits":
                case "serialStopBits":
                case "serialParity":
                case "serialFlowControl":
                case "serialEnterMode":
                case "serialTxDelayPerByte":
                case "serialTxDelayPerLine":
                case "vncCompressionLevel":
                case "vncCertificatePin":
                case "telnetTerminalType":
                case "telnetEnterMode":
                case "telnetLocalEcho":
                case "vncSecurity":
                case "vncEncoding":
                    SetOptionsError(message);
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

    internal static LocalizedMessage DescribeError(string field, string code)
    {
        if (field == "sshTunnel")
        {
            return SshTunnelEditorViewModel.DescribeError(code);
        }

        if (field == "telnetTerminalType")
        {
            return new LocalizedMessage("TelnetTerminalTypeInvalid", HostProfileRules.MaxTelnetTerminalTypeLength);
        }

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
            ("sshJumpHost", "missing") => "SshJumpMissing",
            ("sshJumpHost", _) => "SshJumpInvalid",
            ("sshProxy", "duplicate") => "SshProxyDuplicate",
            ("sshProxy", _) => "SshProxyInvalid",
            ("sshProxyPassword", "too-long") => "SshSocks5PasswordTooLong",
            ("sshProxyPassword", _) => "SshProxyPasswordInvalid",
            ("serialBaudRate", "out-of-range") => "SerialOptionsInvalid",
            ("serialDataBits", "out-of-range") => "SerialOptionsInvalid",
            ("vncCompressionLevel", "out-of-range") => "VncCompressionInvalid",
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

    private void LoadSerialPorts()
    {
        if (!IsSerial)
        {
            ClearSerialPortChoices();
            return;
        }

        try
        {
            SerialPortChoices = [.. _serialPorts()
                .DistinctBy(static port => port.PortName, HostIdentityComparer.SerialPortComparer)
                .Select(static port => new SerialPortChoice(port))];
            SerialPortsReadFailed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not enumerate serial ports: {0}", exception);
            ClearSerialPortChoices();
            SerialPortsReadFailed = true;
            return;
        }

        SyncSerialPortSelection(Address);
    }

    private void ClearSerialPortChoices()
    {
        _syncingSerialPortSelection = true;
        try
        {
            SerialPortChoices = Array.Empty<SerialPortChoice>();
            SelectedSerialPortChoice = null;
        }
        finally
        {
            _syncingSerialPortSelection = false;
        }
    }

    private void SyncSerialPortSelection(string? address)
    {
        if (_syncingSerialPortSelection)
        {
            return;
        }

        var normalized = address?.Trim() ?? string.Empty;
        var match = normalized.Length == 0
            ? null
            : SerialPortChoices.FirstOrDefault(choice =>
                HostIdentityComparer.SerialPortComparer.Equals(choice.PortName, normalized));
        _syncingSerialPortSelection = true;
        try
        {
            SelectedSerialPortChoice = match;
        }
        finally
        {
            _syncingSerialPortSelection = false;
        }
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

    private void SetOptionsError(LocalizedMessage? value)
    {
        SetError(
            ref _optionsError,
            value,
            nameof(OptionsError),
            nameof(HasOptionsError));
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
