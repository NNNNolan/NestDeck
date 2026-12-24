using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;
using NestDeck.Services.Hosts;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class HostsViewModel : ObservableObject
{
    private readonly HostLibraryService _service;
    private IReadOnlyList<HostProfile> _allHosts = [];
    private Guid? _editingId;
    private long _editingRevision;

    public HostsViewModel(HostLibraryService service)
    {
        _service = service;
        ProtocolOptions = ["SSH", "RDP"];
        AuthOptions = ["密码", "私钥"];
    }

    public ObservableCollection<HostCardItem> PinnedHosts { get; } = [];

    public ObservableCollection<HostCardItem> OtherHosts { get; } = [];

    public ObservableCollection<HostGroupItem> Groups { get; } = [];

    public IReadOnlyList<string> ProtocolOptions { get; }

    public IReadOnlyList<string> AuthOptions { get; }

    public Func<HostProfile, string?, bool, Task>? ConnectRequested { get; set; }

    [ObservableProperty]
    private string _searchText = string.Empty;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    [ObservableProperty]
    private string _selectedGroupKey = "all";

    [ObservableProperty]
    private string _hostCountText = "0 台";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    private HostCardItem? _selectedHost;

    [ObservableProperty]
    private bool _isEditorOpen;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editorTitle = "新建主机";

    [ObservableProperty]
    private int _editorProtocolIndex;

    partial void OnEditorProtocolIndexChanged(int value)
    {
        if (!_editingId.HasValue)
        {
            EditorPort = value == 1 ? "3389" : "22";
        }

        OnPropertyChanged(nameof(EditorIsRdp));
        OnPropertyChanged(nameof(EditorIsSsh));
        OnPropertyChanged(nameof(EditorUsesPrivateKey));
        OnPropertyChanged(nameof(EditorShowsPassword));
    }

    [ObservableProperty]
    private string _editorName = string.Empty;

    [ObservableProperty]
    private string _editorAddress = string.Empty;

    [ObservableProperty]
    private string _editorPort = "22";

    [ObservableProperty]
    private string _editorUsername = string.Empty;

    [ObservableProperty]
    private int _editorAuthIndex;

    [ObservableProperty]
    private string _editorSecret = string.Empty;

    [ObservableProperty]
    private string _editorPrivateKeyPath = string.Empty;

    [ObservableProperty]
    private string _editorDomain = string.Empty;

    [ObservableProperty]
    private string _editorGroup = string.Empty;

    [ObservableProperty]
    private string _editorTags = string.Empty;

    [ObservableProperty]
    private string _editorError = string.Empty;

    [ObservableProperty]
    private bool _isQuickConnectOpen;

    [ObservableProperty]
    private int _quickProtocolIndex;

    partial void OnQuickProtocolIndexChanged(int value)
    {
        QuickPort = value == 1 ? "3389" : "22";
        OnPropertyChanged(nameof(QuickIsRdp));
        OnPropertyChanged(nameof(QuickIsSsh));
    }

    [ObservableProperty]
    private string _quickName = string.Empty;

    [ObservableProperty]
    private string _quickAddress = string.Empty;

    [ObservableProperty]
    private string _quickPort = "22";

    [ObservableProperty]
    private string _quickUsername = string.Empty;

    [ObservableProperty]
    private string _quickPassword = string.Empty;

    [ObservableProperty]
    private string _quickDomain = string.Empty;

    [ObservableProperty]
    private string _quickError = string.Empty;

    public string DetailName => SelectedHost?.Name ?? string.Empty;

    public string DetailEndpoint => SelectedHost?.Endpoint ?? string.Empty;

    public string DetailProtocol => SelectedHost?.ProtocolLabel ?? string.Empty;

    public string DetailGroup => SelectedHost?.Host.GroupPath is { Length: > 0 } group ? group : "未分组";

    public string DetailAuth => SelectedHost?.Host.CredentialStrategy == CredentialStrategy.StoredReference
        ? "系统安全存储"
        : "连接时输入";

    public string DetailTags => SelectedHost is { Host.Tags.Count: > 0 } card
        ? string.Join("  ", card.Host.Tags)
        : "无标签";

    public string DetailAddress => SelectedHost?.Host.Address ?? string.Empty;

    public string DetailPort => SelectedHost?.Host.Port.ToString() ?? string.Empty;

    public string DetailUsername => SelectedHost?.Host.Username ?? string.Empty;

    public string DetailDomain => SelectedHost?.Host.RdpOptions.Domain ?? string.Empty;

    public bool HasDetailDomain => !string.IsNullOrWhiteSpace(DetailDomain);

    public bool DetailIsRdp => SelectedHost?.Host.Protocol == ConnectionProtocol.Rdp;

    public bool DetailIsSsh => SelectedHost?.Host.Protocol == ConnectionProtocol.Ssh;

    public bool EditorIsRdp => EditorProtocolIndex == 1;

    public bool EditorIsSsh => EditorProtocolIndex == 0;

    public bool EditorUsesPrivateKey => EditorProtocolIndex == 0 && EditorAuthIndex == 1;

    public bool EditorShowsPassword => EditorIsRdp || !EditorUsesPrivateKey;

    public bool QuickIsRdp => QuickProtocolIndex == 1;

    public bool QuickIsSsh => QuickProtocolIndex == 0;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool HasEditorError => !string.IsNullOrWhiteSpace(EditorError);

    public bool HasQuickError => !string.IsNullOrWhiteSpace(QuickError);

    public bool HasPinnedHosts => PinnedHosts.Count > 0;

    public bool HasOtherHosts => OtherHosts.Count > 0;

    public bool HasHosts => PinnedHosts.Count + OtherHosts.Count > 0;

    public bool IsEmpty => !HasHosts;

    partial void OnEditorAuthIndexChanged(int value)
    {
        OnPropertyChanged(nameof(EditorUsesPrivateKey));
        OnPropertyChanged(nameof(EditorShowsPassword));
    }

    partial void OnEditorErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasEditorError));
    }

    partial void OnQuickErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasQuickError));
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var hosts = await Task.Run(() => _service.ListAsync()).ConfigureAwait(true);
            _allHosts = hosts.Where(static host => host.Protocol != ConnectionProtocol.Local).ToArray();
            RebuildGroups();
            ApplyFilter();
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void SelectGroup(HostGroupItem group)
    {
        SelectedGroupKey = group.Key;
        foreach (var item in Groups)
        {
            item.IsSelected = item.Key == group.Key;
        }

        ApplyFilter();
    }

    public void OpenDetail(HostCardItem host)
    {
        SelectedHost = host;
        OnPropertyChanged(nameof(DetailName));
        OnPropertyChanged(nameof(DetailEndpoint));
        OnPropertyChanged(nameof(DetailProtocol));
        OnPropertyChanged(nameof(DetailGroup));
        OnPropertyChanged(nameof(DetailAuth));
        OnPropertyChanged(nameof(DetailTags));
        OnPropertyChanged(nameof(DetailAddress));
        OnPropertyChanged(nameof(DetailPort));
        OnPropertyChanged(nameof(DetailUsername));
        OnPropertyChanged(nameof(DetailDomain));
        OnPropertyChanged(nameof(HasDetailDomain));
        OnPropertyChanged(nameof(DetailIsRdp));
        OnPropertyChanged(nameof(DetailIsSsh));
        IsDetailOpen = true;
    }

    public void CloseDetail()
    {
        SelectedHost = null;
        IsDetailOpen = false;
    }

    public void OpenNewEditor(string protocol)
    {
        _editingId = null;
        _editingRevision = 0;
        IsEditing = false;
        EditorTitle = "新建主机";
        EditorProtocolIndex = string.Equals(protocol, "RDP", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        EditorName = string.Empty;
        EditorAddress = string.Empty;
        EditorPort = EditorProtocolIndex == 1 ? "3389" : "22";
        EditorUsername = string.Empty;
        EditorAuthIndex = 0;
        EditorSecret = string.Empty;
        EditorPrivateKeyPath = string.Empty;
        EditorDomain = string.Empty;
        EditorGroup = string.Empty;
        EditorTags = string.Empty;
        EditorError = string.Empty;
        IsDetailOpen = false;
        IsEditorOpen = true;
    }

    public void OpenSelectedEditor()
    {
        if (SelectedHost is not { } card)
        {
            return;
        }

        var host = card.Host;
        _editingId = host.Id;
        _editingRevision = host.Revision;
        IsEditing = true;
        EditorTitle = "编辑主机";
        EditorProtocolIndex = host.Protocol == ConnectionProtocol.Rdp ? 1 : 0;
        EditorName = host.Name;
        EditorAddress = host.Address;
        EditorPort = host.Port.ToString();
        EditorUsername = host.Username;
        EditorAuthIndex = host.SshOptions.AuthenticationMethod == SshAuthenticationMethod.PrivateKey ? 1 : 0;
        EditorSecret = string.Empty;
        EditorPrivateKeyPath = host.PrivateKeyReference ?? string.Empty;
        EditorDomain = host.RdpOptions.Domain;
        EditorGroup = host.GroupPath;
        EditorTags = string.Join(", ", host.Tags);
        EditorError = string.Empty;
        IsDetailOpen = false;
        IsEditorOpen = true;
    }

    public void CloseEditor()
    {
        IsEditorOpen = false;
        EditorSecret = string.Empty;
        EditorError = string.Empty;
    }

    public void OpenQuickConnect(string protocol)
    {
        QuickProtocolIndex = string.Equals(protocol, "RDP", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        QuickName = string.Empty;
        QuickAddress = string.Empty;
        QuickPort = QuickProtocolIndex == 1 ? "3389" : "22";
        QuickUsername = string.Empty;
        QuickPassword = string.Empty;
        QuickDomain = string.Empty;
        QuickError = string.Empty;
        IsQuickConnectOpen = true;
    }

    public void CloseQuickConnect()
    {
        IsQuickConnectOpen = false;
        QuickPassword = string.Empty;
        QuickError = string.Empty;
    }

    public async Task SaveEditorAsync()
    {
        EditorError = string.Empty;
        try
        {
            var editorName = MobileInputSanitizer.StripNulls(EditorName).Trim();
            var editorAddress = MobileInputSanitizer.StripNulls(EditorAddress).Trim();
            var editorUsername = MobileInputSanitizer.StripNulls(EditorUsername).Trim();
            var editorPortText = MobileInputSanitizer.StripNulls(EditorPort).Trim();
            var editorSecret = MobileInputSanitizer.StripNulls(EditorSecret);
            var editorPrivateKey = MobileInputSanitizer.StripNulls(EditorPrivateKeyPath).Trim();
            var editorDomain = MobileInputSanitizer.StripNulls(EditorDomain).Trim();
            var editorGroup = MobileInputSanitizer.StripNulls(EditorGroup).Trim();
            var editorTags = MobileInputSanitizer.StripNulls(EditorTags);
            if (string.IsNullOrWhiteSpace(editorName) ||
                string.IsNullOrWhiteSpace(editorAddress) ||
                string.IsNullOrWhiteSpace(editorUsername))
            {
                EditorError = "请填写名称、地址和用户名";
                return;
            }

            if (!int.TryParse(editorPortText, out var port) || port is < 1 or > 65535)
            {
                EditorError = "端口范围 1 到 65535";
                return;
            }

            var protocol = EditorProtocolIndex == 1 ? ConnectionProtocol.Rdp : ConnectionProtocol.Ssh;
            var isPrivateKey = protocol == ConnectionProtocol.Ssh && EditorAuthIndex == 1;
            var tags = editorTags
                .Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var existing = _editingId.HasValue
                ? await _service.GetAsync(_editingId.Value).ConfigureAwait(true)
                : null;
            var draft = new HostProfile
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                Name = editorName,
                Address = editorAddress,
                Port = port,
                Username = editorUsername,
                Protocol = protocol,
                GroupPath = editorGroup,
                Tags = tags,
                Revision = existing?.Revision ?? 0,
                IsPinned = existing?.IsPinned ?? false,
                LastConnectedUtc = existing?.LastConnectedUtc,
                CredentialStrategy = existing?.CredentialStrategy ?? CredentialStrategy.AskEveryTime,
                CredentialReference = existing?.Protocol == protocol ? existing.CredentialReference : null,
                PrivateKeyReference = isPrivateKey
                    ? editorPrivateKey
                    : null,
                SshOptions = (existing?.SshOptions ?? new SshOptions()) with
                {
                    AuthenticationMethod = isPrivateKey
                        ? SshAuthenticationMethod.PrivateKey
                        : SshAuthenticationMethod.Password,
                    PrivateKeyPassphraseReference = existing?.Protocol == ConnectionProtocol.Ssh
                        ? existing.SshOptions.PrivateKeyPassphraseReference
                        : null,
                },
                RdpOptions = (existing?.RdpOptions ?? new RdpOptions()) with
                {
                    Domain = protocol == ConnectionProtocol.Rdp ? editorDomain : string.Empty,
                },
            };

            SecretMaterial? secret = null;
            try
            {
                if (!string.IsNullOrEmpty(editorSecret))
                {
                    secret = SecretMaterial.FromString(editorSecret);
                    draft = draft with
                    {
                        CredentialStrategy = CredentialStrategy.StoredReference,
                    };
                }

                if (isPrivateKey && string.IsNullOrWhiteSpace(draft.PrivateKeyReference))
                {
                    EditorError = "请选择私钥文件";
                    return;
                }

                if (existing is null)
                {
                    _ = secret is null
                        ? await _service.CreateAsync(draft).ConfigureAwait(true)
                        : await _service.CreateAsync(draft, secret).ConfigureAwait(true);
                }
                else
                {
                    _ = secret is null
                        ? await _service.UpdateAsync(draft).ConfigureAwait(true)
                        : await _service.UpdateAsync(draft, secret).ConfigureAwait(true);
                }
            }
            finally
            {
                secret?.Dispose();
            }

            EditorSecret = string.Empty;
            IsEditorOpen = false;
            await LoadAsync();
        }
        catch (Exception exception)
        {
            EditorError = exception.Message;
        }
    }

    public async Task DeleteSelectedAsync()
    {
        if (SelectedHost is not { } card)
        {
            return;
        }

        var confirmed = await MobileHost
            .ConfirmAsync("删除主机", $"将删除 {card.Name} 及其安全存储凭据")
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _service.DeleteAsync(card.Host.Id, card.Host.Revision).ConfigureAwait(true);
            CloseDetail();
            await LoadAsync();
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task TogglePinnedAsync(HostCardItem item)
    {
        try
        {
            await _service
                .SetPinnedAsync(item.Host.Id, item.Host.Revision, !item.Host.IsPinned)
                .ConfigureAwait(true);
            await LoadAsync();
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task ConnectAsync(HostCardItem item, bool files = false)
    {
        if (ConnectRequested is { } connect)
        {
            await connect(item.Host, null, files).ConfigureAwait(true);
        }
    }

    public async Task ConnectSelectedAsync(bool files = false)
    {
        if (SelectedHost is { } card)
        {
            IsDetailOpen = false;
            await ConnectAsync(card, files).ConfigureAwait(true);
        }
    }

    public async Task ConnectQuickAsync()
    {
        QuickError = string.Empty;
        var quickName = MobileInputSanitizer.StripNulls(QuickName).Trim();
        var quickAddress = MobileInputSanitizer.StripNulls(QuickAddress).Trim();
        var quickUsername = MobileInputSanitizer.StripNulls(QuickUsername).Trim();
        var quickPortText = MobileInputSanitizer.StripNulls(QuickPort).Trim();
        var quickDomain = MobileInputSanitizer.StripNulls(QuickDomain).Trim();
        var password = MobileInputSanitizer.StripNulls(QuickPassword);
        if (string.IsNullOrWhiteSpace(quickAddress) ||
            string.IsNullOrWhiteSpace(quickUsername) ||
            !int.TryParse(quickPortText, out var port) ||
            port is < 1 or > 65535)
        {
            QuickError = "请填写地址、用户名和有效端口";
            return;
        }

        var host = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(quickName) ? quickAddress : quickName,
            Address = quickAddress,
            Port = port,
            Username = quickUsername,
            Protocol = QuickProtocolIndex == 1 ? ConnectionProtocol.Rdp : ConnectionProtocol.Ssh,
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            SshOptions = new SshOptions(),
            RdpOptions = new RdpOptions
            {
                Domain = QuickProtocolIndex == 1 ? quickDomain : string.Empty,
            },
        };
        IsQuickConnectOpen = false;
        QuickPassword = string.Empty;
        if (ConnectRequested is { } connect)
        {
            await connect(host, password, false).ConfigureAwait(true);
        }
    }

    public async Task SaveQuickAsHostAsync()
    {
        QuickError = string.Empty;
        var quickName = MobileInputSanitizer.StripNulls(QuickName).Trim();
        var quickAddress = MobileInputSanitizer.StripNulls(QuickAddress).Trim();
        var quickUsername = MobileInputSanitizer.StripNulls(QuickUsername).Trim();
        var quickPortText = MobileInputSanitizer.StripNulls(QuickPort).Trim();
        var quickDomain = MobileInputSanitizer.StripNulls(QuickDomain).Trim();
        var quickPassword = MobileInputSanitizer.StripNulls(QuickPassword);
        if (string.IsNullOrWhiteSpace(quickAddress) ||
            string.IsNullOrWhiteSpace(quickUsername) ||
            !int.TryParse(quickPortText, out var port) ||
            port is < 1 or > 65535)
        {
            QuickError = "请填写地址、用户名和有效端口";
            return;
        }

        var protocol = QuickProtocolIndex == 1 ? ConnectionProtocol.Rdp : ConnectionProtocol.Ssh;
        var hasPassword = !string.IsNullOrEmpty(quickPassword);
        var draft = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(quickName) ? quickAddress : quickName,
            Address = quickAddress,
            Port = port,
            Username = quickUsername,
            Protocol = protocol,
            CredentialStrategy = hasPassword
                ? CredentialStrategy.StoredReference
                : CredentialStrategy.AskEveryTime,
            SshOptions = new SshOptions(),
            RdpOptions = new RdpOptions
            {
                Domain = protocol == ConnectionProtocol.Rdp ? quickDomain : string.Empty,
            },
        };
        try
        {
            SecretMaterial? secret = null;
            try
            {
                if (hasPassword)
                {
                    secret = SecretMaterial.FromString(quickPassword);
                    await _service.CreateAsync(draft, secret).ConfigureAwait(true);
                }
                else
                {
                    await _service.CreateAsync(draft).ConfigureAwait(true);
                }
            }
            finally
            {
                secret?.Dispose();
            }

            QuickPassword = string.Empty;
            IsQuickConnectOpen = false;
            await LoadAsync();
        }
        catch (Exception exception)
        {
            QuickError = exception.Message;
        }
    }

    private void RebuildGroups()
    {
        Groups.Clear();
        Groups.Add(new HostGroupItem("all", "全部", _allHosts.Count) { IsSelected = SelectedGroupKey == "all" });
        Groups.Add(new HostGroupItem("pinned", "置顶", _allHosts.Count(host => host.IsPinned))
        {
            IsSelected = SelectedGroupKey == "pinned",
        });
        foreach (var group in _allHosts
                     .Select(host => host.GroupPath)
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var count = _allHosts.Count(host =>
                string.Equals(host.GroupPath, group, StringComparison.Ordinal) ||
                host.GroupPath.StartsWith(group + "/", StringComparison.Ordinal));
            Groups.Add(new HostGroupItem(group, group.Split('/')[^1], count)
            {
                IsSelected = SelectedGroupKey == group,
            });
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<HostProfile> query = _allHosts;
        if (!string.IsNullOrWhiteSpace(SelectedGroupKey) && SelectedGroupKey != "all")
        {
            query = SelectedGroupKey == "pinned"
                ? query.Where(host => host.IsPinned)
                : query.Where(host =>
                    string.Equals(host.GroupPath, SelectedGroupKey, StringComparison.Ordinal) ||
                    host.GroupPath.StartsWith(SelectedGroupKey + "/", StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var terms = SearchText
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            query = query.Where(host =>
            {
                var haystack = $"{host.Name} {host.Address} {host.Username} {string.Join(' ', host.Tags)}";
                return terms.All(term => haystack.Contains(term, StringComparison.OrdinalIgnoreCase));
            });
        }

        var filtered = query
            .OrderBy(host => host.IsPinned ? 0 : 1)
            .ThenBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        PinnedHosts.Clear();
        OtherHosts.Clear();
        foreach (var host in filtered)
        {
            var card = new HostCardItem(host);
            if (host.IsPinned)
            {
                PinnedHosts.Add(card);
            }
            else
            {
                OtherHosts.Add(card);
            }
        }

        HostCountText = $"{filtered.Length} 台";
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasPinnedHosts));
        OnPropertyChanged(nameof(HasOtherHosts));
        OnPropertyChanged(nameof(HasHosts));
        OnPropertyChanged(nameof(IsEmpty));
    }
}
