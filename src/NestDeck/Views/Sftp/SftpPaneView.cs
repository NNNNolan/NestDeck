using NestDeck.Styles;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using NestDeck.Core.Files;
using NestDeck.Services.Hosts;
using NestDeck.Models.Sftp;
using NestDeck.Models.Transfers;
using NestDeck.Resources;
using NestDeck.ViewModels.Sftp;
using Arc = TKCode.Arc;
using TableToken = TKCode.Arc.DesignTokens.TableTokenKind;

namespace NestDeck.Views.Sftp;

public sealed class SftpPaneView : UserControl, IDisposable
{
    private readonly SftpBrowserViewModel _browser;
    private readonly SftpPaneViewModel _pane;
    private readonly Border _frame = new();
    private readonly Grid _header = new()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        RowDefinitions = new RowDefinitions("Auto,Auto"),
        Margin = new Thickness(10, 6),
        ColumnSpacing = 3,
    };
    private readonly Grid _navigation = new()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Arc.Button _switch = new()
    {
        Variant = Arc.ButtonVariant.Ghost,
        Size = Arc.ControlSize.Small,
        MaxWidth = 154,
        Height = 28,
        MinHeight = 0,
        Padding = new Thickness(5, 0),
        HorizontalContentAlignment = HorizontalAlignment.Left,
    };
    private readonly Arc.DropdownMenu _endpoints = new()
    {
        Label = SftpText.SwitchEndpoint,
        Alignment = Arc.MenuAlignment.Start,
    };
    private readonly Arc.SearchField _filter = new()
    {
        IsLabelVisible = false,
        Size = Arc.ControlSize.Small,
        Placeholder = SftpText.Filter,
        ClearText = SftpText.ClearFilter,
        Width = 118,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly PathBar _path = new()
    {
        Name = "PathBar",
        Label = SftpText.CurrentDirectory,
        OverflowLabel = SftpText.MoreParents,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Arc.Table _table = new()
    {
        Caption = SftpText.FileList,
        IsSelectable = true,
        IsVisible = false,
        ItemNameOne = SftpText.ItemOne,
        ItemNameOther = SftpText.ItemOther,
        SelectedNoun = SftpText.Selected,
        ClearSelectionLabel = SftpText.ClearSelection,
        SelectAllLabel = SftpText.SelectAll,
    };
    private readonly FileOperationMenu.Attachment _fileMenu;
    private readonly ViewActivationTracker _activation;
    private readonly Arc.ScrollArea _picker;
    private readonly TextBlock _noHostMatches = Label(string.Empty, 12, "Muted");
    private readonly StackPanel _choices = new()
    {
        Margin = new Thickness(8, 5),
        Spacing = 2,
    };
    private readonly Border _loadingPanel;
    private readonly TextBlock _loadingLabel;
    private readonly Arc.Button _cancelDelete;
    private readonly Border _errorPanel;
    private readonly TextBlock _errorTitle;
    private readonly TextBlock _errorMessage;
    private readonly TextBlock _errorPath;
    private readonly TextBlock _errorDetail;
    private readonly Arc.Button _retry;
    private readonly Arc.Button _back;
    private readonly Arc.Button _forward;
    private readonly Arc.Button _up;
    private readonly Arc.Button _refresh;
    private readonly Arc.DropdownMenu _drives;
    private readonly Arc.Button _driveButton;
    private readonly Arc.Button _add;
    private readonly Arc.Button _close;
    private readonly Arc.DropdownMenu _send;
    private readonly Arc.Button _sendButton;
    private int _columnMode = -1;
    private int _chromeIndex;
    private int _chromeCount;
    private bool _disposed;

    public SftpPaneView(SftpBrowserViewModel browser, SftpPaneViewModel pane)
    {
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
        _pane = pane ?? throw new ArgumentNullException(nameof(pane));
        _activation = new ViewActivationTracker(this);
        ClipToBounds = true;
        _frame.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Workspace"));
        _frame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Line"));
        _frame.ClipToBounds = true;
        Content = _frame;

        _endpoints.Trigger = _switch;
        _endpoints.Opened += (_, _) => RebuildEndpointMenu();

        _back = IconButton(SftpText.Back, Arc.ArcIcons.ArrowLeft, () => _ = GoBackObservedAsync());
        _forward = IconButton(SftpText.Forward, Arc.ArcIcons.ArrowRight, () => _ = GoForwardObservedAsync());
        _up = IconButton(SftpText.Up, Arc.ArcIcons.ArrowUp, () => _ = GoUpObservedAsync());
        _refresh = IconButton(SftpText.Refresh, Arc.ArcIcons.RefreshCw, () => _ = ReloadObservedAsync());
        _refresh.Name = "RefreshButton";
        _driveButton = IconButton(SftpText.Drives, Arc.ArcIcons.Database);
        _drives = new Arc.DropdownMenu { Name = "DriveMenu", Label = SftpText.Drives, Trigger = _driveButton };
        _drives.Opened += (_, _) => RebuildDriveMenu();
        _add = IconButton(SftpText.AddPane, Arc.ArcIcons.Plus, AddPane);
        _close = IconButton(SftpText.ClosePane, Arc.ArcIcons.X, ClosePane);
        _switch.Name = "SwitchButton";
        _back.Name = "BackButton";
        _forward.Name = "ForwardButton";
        _up.Name = "UpButton";
        _add.Name = "AddPaneButton";
        _close.Name = "ClosePaneButton";
        _filter.Name = "Filter";
        _table.Name = "FileTable";
        _navigation.Name = "Navigation";
        _sendButton = IconButton(SftpText.Transfer, Arc.ArcIcons.ArrowUpDown);
        _sendButton.Name = "TransferButton";
        _send = new Arc.DropdownMenu
        {
            Label = SftpText.Transfer,
            Alignment = Arc.MenuAlignment.End,
            Trigger = _sendButton,
        };
        _send.IsEnabled = false;
        AutomationProperties.SetHelpText(_send, SftpText.TransferUnavailable);
        ToolTip.SetTip(_sendButton, SftpText.TransferUnavailable);
        ToolTip.SetShowOnDisabled(_sendButton, true);
        _send.Opened += (_, _) => RebuildTransferMenu();
        _path.NavigateAsync = NavigateFromPathBarAsync;

        var navigationButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { _back, _forward, _up, _drives },
        };
        _navigation.Children.Add(navigationButtons);
        Grid.SetColumn(_path, 1);
        _navigation.Children.Add(_path);
        Grid.SetColumn(_refresh, 2);
        _navigation.Children.Add(_refresh);
        _navigation.Margin = new Thickness(1, 2, 0, 0);

        _header.Children.Add(_endpoints);
        Grid.SetRow(_navigation, 1);
        Grid.SetColumnSpan(_navigation, 3);
        _header.Children.Add(_navigation);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Children = { _filter, _send, _add, _close },
        };
        Grid.SetColumn(actions, 2);
        _header.Children.Add(actions);

        var strip = new Border
        {
            Child = _header,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        strip.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Panel"));
        strip.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Hairline"));

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(strip);

        _picker = new Arc.ScrollArea
        {
            Label = SftpText.AvailableEndpoints,
            Content = _choices,
        };
        _picker.Name = "EndpointPicker";
        Grid.SetRow(_picker, 1);
        root.Children.Add(_picker);

        _table.CornerRadius = default;
        _table.BorderThickness = default;
        _table.FontSize = 11;
        _table.SetFiles(_pane.VisibleFiles);
        _table.Resources[TableToken.CompactBreakpoint] = 0d;
        _table.Resources[TableToken.HeaderHeight] = 31d;
        _table.Resources[TableToken.RowHeight] = 32d;
        _table.Resources[TableToken.CellInlinePadding] = 7d;
        _table.Resources[TableToken.SelectColumnWidth] = 32d;
        _table.Resources[TableToken.FooterHeight] = 32d;
        _table.Bind(
            Arc.Table.SelectedItemsProperty,
            new Binding(nameof(SftpPaneViewModel.SelectedItems))
            {
                Source = _pane,
                Mode = BindingMode.TwoWay,
            });
        _fileMenu = FileOperationMenu.Attach(
            _table,
            () => _pane,
            RebuildFileOperationMenu);
        _table.AddHandler(
            InputElement.KeyDownEvent,
            OnTableKeyDown,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        DragDrop.SetAllowDrop(_table, true);
        _table.AddHandler(DragDrop.DragOverEvent, OnUploadDragOver);
        _table.AddHandler(DragDrop.DropEvent, OnUploadDrop);
        Grid.SetRow(_table, 1);
        root.Children.Add(_table);

        _loadingLabel = Label(string.Empty, 13, "Muted");
        _loadingLabel.MaxWidth = 560;
        _loadingLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _cancelDelete = new Arc.Button
        {
            Name = "CancelDeleteButton",
            Content = Strings.Get("Cancel"),
            Variant = Arc.ButtonVariant.Secondary,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _cancelDelete.Click += (_, _) => _pane.CancelDelete();
        var loadingContent = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Arc.ProgressRing
                {
                    IsIndeterminate = true,
                    IsValueVisible = false,
                    Width = 24,
                    Height = 24,
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                _loadingLabel,
                _cancelDelete,
            },
        };
        _loadingPanel = new Border { Child = loadingContent, IsVisible = false };
        _loadingPanel.Name = "LoadingPanel";
        Grid.SetRow(_loadingPanel, 1);
        root.Children.Add(_loadingPanel);

        _errorTitle = Label(string.Empty, 18, "Ink");
        _errorTitle.FontWeight = FontWeight.SemiBold;
        _errorMessage = Label(string.Empty, 13, "Muted");
        _errorMessage.TextWrapping = TextWrapping.Wrap;
        _errorPath = Label(string.Empty, 12, "Muted");
        _errorPath.FontFamily = new FontFamily("Cascadia Mono,Consolas,monospace");
        _errorPath.TextWrapping = TextWrapping.Wrap;
        _errorDetail = Label(string.Empty, 11, "Muted");
        _errorDetail.TextWrapping = TextWrapping.Wrap;
        _retry = new Arc.Button
        {
            Content = SftpText.Retry,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _retry.Name = "RetryButton";
        _retry.Click += (_, _) => _ = RetryObservedAsync();
        var errorContent = new StackPanel
        {
            Width = 340,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Glyph(Arc.ArcIcons.TriangleAlert, 22, "Amber"),
                _errorTitle,
                _errorMessage,
                _errorPath,
                _errorDetail,
                _retry,
            },
        };
        _errorPanel = new Border { Child = errorContent, IsVisible = false };
        _errorPanel.Name = "ErrorPanel";
        Grid.SetRow(_errorPanel, 1);
        root.Children.Add(_errorPanel);

        _frame.Child = root;
        _pane.PropertyChanged += OnPanePropertyChanged;
        _browser.PropertyChanged += OnBrowserPropertyChanged;
        _browser.EndpointsChanged += OnEndpointsChanged;
        _browser.TransferDestinationsChanged += OnTransferDestinationsChanged;
        _filter.Text = _pane.FilterText;
        _filter.TextChanged += (_, _) =>
        {
            _pane.FilterText = _filter.Text ?? string.Empty;
        };
        SizeChanged += OnSizeChanged;

        UpdateHeader();
        UpdateBreadcrumbs();
        UpdateStateSurfaces();
        UpdateNavigationState();
        UpdateTransferAction();
        RebuildColumns();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activation.Dispose();
        _fileMenu.Dispose();
        _table.RemoveHandler(
            InputElement.KeyDownEvent,
            OnTableKeyDown);
        _pane.PropertyChanged -= OnPanePropertyChanged;
        _browser.PropertyChanged -= OnBrowserPropertyChanged;
        _browser.EndpointsChanged -= OnEndpointsChanged;
        _browser.TransferDestinationsChanged -= OnTransferDestinationsChanged;
    }

    internal ViewActivationToken CaptureViewActivation()
    {
        return _activation.Capture();
    }

    internal bool IsViewActivationCurrent(
        ViewActivationToken token)
    {
        return _activation.IsCurrent(token);
    }

    internal Func<
        TopLevel?,
        UploadSourceKind,
        Task<UploadSourceSelection>>? ChooseUploadSource { get; set; }

    internal IFileOperationPrompt FileOperationPrompt { get; set; } =
        ArcFileOperationPrompt.Instance;

    internal Arc.Table TableControl => _table;

    internal void SetChrome(int index, int count)
    {
        _chromeIndex = index;
        _chromeCount = count;
        _frame.BorderThickness = new Thickness(index % 2, index / 2, 0, 0);
        _add.IsVisible = count < 4;
        _close.IsVisible = count > 1;
        AutomationProperties.SetName(this, SftpText.Pane(index + 1));
    }

    private void OnPanePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            ApplyLocalization();
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(SftpPaneViewModel.CanCancelDelete):
                _cancelDelete.IsEnabled = _pane.CanCancelDelete;
                break;
            case nameof(SftpPaneViewModel.ShowProgress):
                UpdateStateSurfaces();
                break;
            case nameof(SftpPaneViewModel.State):
                UpdateStateSurfaces();
                UpdateNavigationState();
                UpdateHeader();
                RebuildColumns();
                UpdateTransferAction();
                break;
            case nameof(SftpPaneViewModel.Host):
                _activation.Invalidate();
                UpdateHeader();
                RebuildColumns();
                UpdateTransferAction();
                break;
            case nameof(SftpPaneViewModel.CurrentPath):
                _activation.Invalidate();
                UpdateBreadcrumbs();
                UpdateTableCaption();
                UpdateTransferAction();
                break;
            case nameof(SftpPaneViewModel.SelectedCount):
                UpdateTransferAction();
                break;
            case nameof(SftpPaneViewModel.VisibleFiles):
                _table.SetFiles(_pane.VisibleFiles);
                break;
            case nameof(SftpPaneViewModel.Breadcrumbs):
                UpdateBreadcrumbs();
                break;
            case nameof(SftpPaneViewModel.CanGoBack):
            case nameof(SftpPaneViewModel.CanGoForward):
            case nameof(SftpPaneViewModel.CanGoUp):
            case nameof(SftpPaneViewModel.IsLoading):
            case nameof(SftpPaneViewModel.IsNavigating):
                UpdateNavigationState();
                UpdateTransferAction();
                break;
            case nameof(SftpPaneViewModel.FilterText):
                if (!string.Equals(_filter.Text, _pane.FilterText, StringComparison.Ordinal))
                {
                    _filter.Text = _pane.FilterText;
                }

                if (_pane.IsPending)
                {
                    FilterEndpointPicker();
                }
                break;
            case nameof(SftpPaneViewModel.EmptyMessage):
                _table.EmptyMessage = _pane.EmptyMessage;
                break;
            case nameof(SftpPaneViewModel.LoadingMessage):
                _loadingLabel.Text = _pane.LoadingMessage;
                ToolTip.SetTip(_loadingLabel, _pane.LoadingMessage);
                break;
            case nameof(SftpPaneViewModel.ErrorTitle):
                _errorTitle.Text = _pane.ErrorTitle;
                break;
            case nameof(SftpPaneViewModel.ErrorMessage):
                _errorMessage.Text = _pane.ErrorMessage;
                break;
            case nameof(SftpPaneViewModel.ErrorDetail):
                _errorDetail.Text = _pane.ErrorDetail ?? string.Empty;
                _errorDetail.IsVisible = !string.IsNullOrWhiteSpace(_pane.ErrorDetail);
                break;
            case nameof(SftpPaneViewModel.ErrorPath):
                _errorPath.Text = _pane.ErrorPath;
                _errorPath.IsVisible = !string.IsNullOrWhiteSpace(_pane.ErrorPath);
                break;
            case nameof(SftpPaneViewModel.CanRetry):
                _retry.IsVisible = _pane.CanRetry;
                break;
        }
    }

    private void OnEndpointsChanged(object? sender, EventArgs e)
    {
        if (_pane.IsPending)
        {
            RebuildEndpointPicker();
        }
    }

    private void OnBrowserPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SftpBrowserViewModel.CanTransfer))
        {
            UpdateTransferAction();
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        SizeToolbar(e.NewSize.Width);
    }

    private void SizeToolbar(double width)
    {
        _filter.Width = width < 350 ? 94 : 134;
        _switch.MaxWidth = Math.Clamp(width - 178, 50, 154);
    }

    private void UpdateHeader()
    {
        var pending = _pane.IsPending;
        var icon = pending || _pane.Host is not null
            ? Arc.ArcIcons.Server
            : Arc.ArcIcons.Monitor;
        var text = Label(_pane.HeaderTitle, 12, "Ink");
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        var chip = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 5,
            Children =
            {
                Glyph(icon, 14, _pane.Host is not null && !pending ? "Accent" : "Muted"),
            },
        };
        Grid.SetColumn(text, 1);
        chip.Children.Add(text);
        var chevron = Glyph(Arc.ArcIcons.ChevronDown, 11, "Muted");
        Grid.SetColumn(chevron, 2);
        chip.Children.Add(chevron);
        _switch.Content = chip;
        AutomationProperties.SetName(
            _switch,
            _pane.Host is null
                ? SftpText.SwitchEndpoint
                : SftpText.SelectEndpoint(_pane.HeaderTitle));
        ToolTip.SetTip(_switch, _pane.HeaderDetail);
        UpdateTableCaption();
    }

    private void UpdateBreadcrumbs()
    {
        _path.SetPath(
            _pane.CurrentPath,
            _pane.Breadcrumbs.Select(crumb => new Arc.BreadcrumbItem
            {
                Content = crumb.Label,
                Tag = crumb.Path,
            }),
            _pane);
    }

    private void UpdateTableCaption()
    {
        var caption = $"{_pane.HeaderTitle} {_pane.DisplayPath}".Trim();
        _table.Caption = caption.Length == 0 ? SftpText.FileList : caption;
    }

    private void UpdateStateSurfaces()
    {
        _picker.IsVisible = _pane.IsPending;
        if (_pane.IsPending)
        {
            RebuildEndpointPicker();
        }
        else
        {
            _choices.Children.Clear();
        }

        _table.IsVisible = _pane.ShowFileTable;
        _table.EmptyMessage = _pane.EmptyMessage;
        _loadingPanel.IsVisible = _pane.ShowProgress;
        _cancelDelete.IsVisible = _pane.IsDeleting;
        _cancelDelete.IsEnabled = _pane.CanCancelDelete;
        _cancelDelete.Content = Strings.Get("Cancel");
        _errorPanel.IsVisible = _pane.HasError;
        _filter.IsEnabled = _pane.ShowFileTable || _pane.IsPending;
        _filter.Label = _pane.IsPending ? Strings.Get("SearchHostsLabel") : SftpText.FilterFiles;
        _loadingLabel.Text = _pane.LoadingMessage;
        _errorTitle.Text = _pane.ErrorTitle;
        _errorMessage.Text = _pane.ErrorMessage;
        _errorPath.Text = _pane.ErrorPath;
        _errorPath.IsVisible = !string.IsNullOrWhiteSpace(_pane.ErrorPath);
        _errorDetail.Text = _pane.ErrorDetail ?? string.Empty;
        _errorDetail.IsVisible = !string.IsNullOrWhiteSpace(_pane.ErrorDetail);
        _retry.IsVisible = _pane.CanRetry;
    }

    private void ApplyLocalization()
    {
        _endpoints.Label = SftpText.SwitchEndpoint;
        _filter.Placeholder = SftpText.Filter;
        _filter.ClearText = SftpText.ClearFilter;
        _path.Label = SftpText.CurrentDirectory;
        _path.OverflowLabel = SftpText.MoreParents;
        _picker.Label = SftpText.AvailableEndpoints;
        _table.ItemNameOne = SftpText.ItemOne;
        _table.ItemNameOther = SftpText.ItemOther;
        _table.SelectedNoun = SftpText.Selected;
        _table.ClearSelectionLabel = SftpText.ClearSelection;
        _table.SelectAllLabel = SftpText.SelectAll;
        _retry.Content = SftpText.Retry;
        _send.Label = SftpText.Transfer;

        SetButtonLabel(_back, SftpText.Back);
        SetButtonLabel(_forward, SftpText.Forward);
        SetButtonLabel(_up, SftpText.Up);
        SetButtonLabel(_refresh, SftpText.Refresh);
        SetButtonLabel(_driveButton, SftpText.Drives);
        _drives.Label = SftpText.Drives;
        SetButtonLabel(_add, SftpText.AddPane);
        SetButtonLabel(_close, SftpText.ClosePane);
        AutomationProperties.SetName(_sendButton, SftpText.Transfer);

        ApplyColumnHeaders();
        UpdateHeader();
        UpdateStateSurfaces();
        UpdateTransferAction();

        if (_endpoints.IsOpen)
        {
            RebuildEndpointMenu();
        }

        if (_send.IsOpen)
        {
            RebuildTransferMenu();
        }

        if (_chromeCount > 0)
        {
            SetChrome(_chromeIndex, _chromeCount);
        }
    }

    private void ApplyColumnHeaders()
    {
        if (_table.Columns.Count > 0)
        {
            _table.Columns[0].Header = SftpText.Name;
        }

        if (_table.Columns.Count > 1)
        {
            _table.Columns[1].Header = SftpText.Size;
        }

        if (_table.Columns.Count > 2)
        {
            _table.Columns[2].Header = _pane.UsesRemoteColumns ? SftpText.Permissions : Strings.Get("FileKindColumn");
        }

        if (_table.Columns.Count > 3)
        {
            _table.Columns[3].Header = SftpText.Modified;
        }

        if (_table.Columns.Count > 4)
        {
            _table.Columns[4].Header = SftpText.Owner;
        }
    }

    private void UpdateNavigationState()
    {
        var canNavigate = !_pane.IsLoading && !_pane.IsNavigating && !_pane.IsDeleting;
        _back.IsEnabled = canNavigate && _pane.CanGoBack;
        _forward.IsEnabled = canNavigate && _pane.CanGoForward;
        _up.IsEnabled = canNavigate && _pane.CanGoUp;
        _refresh.IsEnabled = canNavigate && _pane.ShowFileTable;
        _drives.IsVisible = OperatingSystem.IsWindows() && _pane.IsLocal;
        _drives.IsEnabled = canNavigate;
    }

    private void RebuildDriveMenu()
    {
        _drives.Items.Clear();
        if (!_pane.IsLocal)
        {
            return;
        }

        try
        {
            foreach (var root in Directory.GetLogicalDrives())
            {
                var item = new Arc.MenuEntry { Header = root, Icon = Arc.ArcIcons.Database };
                item.Click += (_, _) =>
                {
                    if (_pane.IsLocal)
                    {
                        _ = NavigateFromPathBarAsync(root);
                    }
                };
                _drives.Items.Add(item);
            }
        }
        catch (IOException exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, exception.Message);
        }
    }

    private void RebuildColumns()
    {
        var mode = _pane.UsesRemoteColumns ? 2 : _pane.IsLocal ? 1 : 0;
        if (mode == _columnMode)
        {
            return;
        }

        _columnMode = mode;
        _table.Columns.Clear();
        _table.Resources[TableToken.MinTableWidth] =
            _pane.UsesRemoteColumns ? 520d : 300d;

        var name = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
            SftpText.Name,
            file => file.Name,
            "name");
        name.CellTemplate = new FuncDataTemplate<SftpFileItemViewModel>((_, _) =>
        {
            var host = new ContentControl
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            host.DataContextChanged += (_, _) =>
            {
                host.Content = host.DataContext is SftpFileItemViewModel file
                    ? FileNameCell(file)
                    : null;
            };
            return host;
        });
        _table.Columns.Add(name);

        var size = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
            SftpText.Size,
            file => file.SizeText,
            "size");
        size.SortValueSelector = value => ((SftpFileItemViewModel)value).Entry.Size;
        size.Width = new GridLength(65);
        _table.Columns.Add(size);

        if (_pane.UsesRemoteColumns)
        {
            var permissions = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
                SftpText.Permissions,
                file => file.Permissions,
                "permissions");
            permissions.Width = new GridLength(94);
            _table.Columns.Add(permissions);
        }
        else
        {
            var kind = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
                Strings.Get("FileKindColumn"), file => file.KindText, "kind");
            kind.Width = new GridLength(76);
            _table.Columns.Add(kind);
        }

        var modified = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
            SftpText.Modified,
            file => file.ModifiedText,
            "modified");
        modified.SortValueSelector = value =>
            ((SftpFileItemViewModel)value).Entry.LastWriteTimeUtc;
        modified.Width = new GridLength(112);
        _table.Columns.Add(modified);
        if (!_pane.UsesRemoteColumns)
        {
            return;
        }

        var owner = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
            SftpText.Owner,
            file => file.Owner,
            "owner");
        owner.Width = new GridLength(80);
        _table.Columns.Add(owner);
    }

    private Control FileNameCell(SftpFileItemViewModel file)
    {
        var name = Label(file.Name, 13, "Ink");
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 7,
            Children = { SftpFileSymbols.CreateIcon(file.Entry) },
        };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);

        if (!file.IsDirectory)
        {
            return row;
        }

        var open = new Arc.Button
        {
            Content = row,
            Variant = Arc.ButtonVariant.Ghost,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 0,
            Height = 27,
        };
        AutomationProperties.SetName(open, SftpText.OpenFolder(file.Name));
        open.Click += (_, e) =>
        {
            e.Handled = true;
            _ = OpenDirectoryObservedAsync(file);
        };
        return open;
    }

    private void RebuildEndpointPicker()
    {
        _choices.Children.Clear();
        _choices.Children.Add(EndpointRow(null));
        foreach (var host in _browser.SshHosts)
        {
            _choices.Children.Add(EndpointRow(host));
        }

        if (_browser.HasEndpointError)
        {
            var error = Label(SftpText.EndpointLoadFailed, 12, "Amber");
            error.Margin = new Thickness(9, 8, 9, 4);
            error.TextWrapping = TextWrapping.Wrap;
            _choices.Children.Add(error);
        }
        else if (_browser.SshHosts.Count == 0)
        {
            var empty = Label(SftpText.NoSshHosts, 12, "Muted");
            empty.Margin = new Thickness(9, 8, 9, 4);
            _choices.Children.Add(empty);
        }

        _noHostMatches.Text = Strings.Get("NoMatches");
        _choices.Children.Add(_noHostMatches);
        FilterEndpointPicker();
    }

    private void FilterEndpointPicker()
    {
        var terms = HostLibraryQuery.Terms(_pane.FilterText);
        var any = false;
        foreach (var child in _choices.Children)
        {
            if (child is Arc.Button { Tag: string fields } button)
            {
                button.IsVisible = HostLibraryQuery.Matches(fields, terms);
                any |= button.IsVisible;
            }
        }

        _noHostMatches.IsVisible = !any && !_browser.HasEndpointError && _browser.SshHosts.Count > 0;
    }

    private Control EndpointRow(NestDeck.Core.Hosts.HostProfile? host)
    {
        var title = host?.Name ?? SftpText.Local;
        var identity = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Label(title, 14, "Ink") },
        };
        if (host is not null)
        {
            identity.Children.Add(Label(EndpointText(host), 11, "Muted"));
        }

        var body = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 13,
            Children =
            {
                Glyph(
                    host is null ? Arc.ArcIcons.Monitor : Arc.ArcIcons.Server,
                    16,
                    host is null ? "Blue" : "Accent"),
                identity,
            },
        };
        var button = new Arc.Button
        {
            Content = body,
            Tag = host is null ? title : HostLibraryQuery.SearchFields(host, EndpointText(host)),
            Variant = Arc.ButtonVariant.Ghost,
            Size = Arc.ControlSize.Small,
            Padding = new Thickness(9, 4),
            MinHeight = 36,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetName(button, SftpText.SelectEndpoint(title));
        button.Click += async (_, _) =>
        {
            try
            {
                await _browser.OpenEndpointAsync(_pane, host);
            }
            catch (Exception)
            {
                _browser.ReportNotice(SftpText.ConnectionFailed, null);
            }
        };
        return button;
    }

    private void RebuildEndpointMenu()
    {
        _endpoints.Items.Clear();
        var local = new Arc.MenuEntry
        {
            Header = SftpText.Local,
            Icon = Arc.ArcIcons.Monitor,
        };
        local.Click += (_, _) => _ = OpenEndpointObservedAsync(null);
        _endpoints.Items.Add(local);

        foreach (var host in _browser.SshHosts)
        {
            var endpoint = new Arc.MenuEntry
            {
                Header = host.Name,
                Icon = Arc.ArcIcons.Server,
            };
            endpoint.Click += (_, _) => _ = OpenEndpointObservedAsync(host);
            _endpoints.Items.Add(endpoint);
        }

        if (_browser.HasEndpointError)
        {
            _endpoints.Items.Add(new Arc.MenuEntry
            {
                Header = SftpText.EndpointLoadFailed,
                IsEnabled = false,
            });
        }
    }

    private void RebuildTransferMenu()
    {
        _send.Items.Clear();
        if (!_browser.CanTransfer || !_pane.IsRemote)
        {
            _send.Items.Add(new Arc.MenuEntry
            {
                Header = SftpText.TransferUnavailable,
                IsEnabled = false,
            });
            return;
        }

        var sourceContext = _pane.CaptureFileOperationContext();
        var destinations = _browser.GetTransferDestinations(
            _pane,
            sourceContext);
        if (destinations.Count == 0)
        {
            _send.Items.Add(new Arc.MenuEntry
            {
                Header = _browser.GetTransferDestinations(_pane).Count == 0
                    ? TransferText.NoTargetPane
                    : SftpText.TransferUnavailable,
                IsEnabled = false,
            });
            return;
        }

        var activation = _activation.Capture();
        foreach (var destination in destinations)
        {
            var destinationContext =
                destination.CaptureFileOperationContext();
            var selection = _browser.CaptureRemoteTransferSelection(
                _pane,
                sourceContext,
                destination,
                destinationContext);
            if (selection is null)
            {
                continue;
            }

            var item = new Arc.MenuEntry
            {
                Header =
                    $"{destination.HeaderTitle}    {destination.DisplayPath}",
                Icon = destination.IsLocal
                    ? Arc.ArcIcons.Monitor
                    : Arc.ArcIcons.Server,
            };
            item.Click += (_, _) => _ =
                SendToPaneObservedAsync(selection, activation);
            _send.Items.Add(item);
        }
    }

    private void OnTransferDestinationsChanged(object? sender, EventArgs e)
    {
        UpdateTransferAction();
    }

    private void UpdateTransferAction()
    {
        var context = _pane.CaptureFileOperationContext();
        var availableDestinations =
            _browser.GetTransferDestinations(_pane);
        var destinations = _browser.GetTransferDestinations(
            _pane,
            context);
        var files = SelectedFiles();
        var canSend =
            _browser.CanTransfer &&
            _pane.IsRemote &&
            _pane.IsReady &&
            !_pane.IsNavigating &&
            files.Length > 0 &&
            files.All(static file =>
                file.Kind is FileEntryKind.File or FileEntryKind.Directory) &&
            destinations.Count > 0;
        _send.IsEnabled = canSend;

        var help = !_browser.CanTransfer
            ? SftpText.TransferUnavailable
            : !_pane.IsRemote
            ? SftpText.TransferUnavailable
            : availableDestinations.Count == 0
                ? TransferText.NoTargetPane
                : destinations.Count == 0
                    ? SftpText.TransferUnavailable
                : canSend
                    ? SftpText.Transfer
                    : SftpText.TransferUnavailable;
        AutomationProperties.SetHelpText(_send, help);
        AutomationProperties.SetHelpText(_sendButton, help);
        ToolTip.SetTip(_sendButton, help);
    }

    private SftpFileItemViewModel[] SelectedFiles()
    {
        return _pane.SelectedItems.ToArray();
    }

    private void OnTableKeyDown(
        object? sender,
        KeyEventArgs e)
    {
        if (e.Key != Key.C ||
            !e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            _pane.SelectedItems.Count == 0)
        {
            return;
        }

        var context = _pane.CaptureFileOperationContext();
        var activation = _activation.Capture();
        e.Handled = true;
        _ = FileOperationActions.CopyPathAsync(
            this,
            context,
            () =>
                activation.IsCurrent &&
                _pane.IsFileOperationContextCurrent(context),
            _browser.ReportNotice);
    }

    private void RebuildFileOperationMenu()
    {
        var context = _pane.CaptureFileOperationContext();
        var activation = _activation.Capture();
        var transfer = BuildFileOperationTransfer(
            context,
            activation);
        var capabilities = FileOperationPolicy.GetCapabilities(
            context,
            transfer.IsEnabled,
            _pane.IsFileOperationContextCurrent(context),
            _browser.CanUpload,
            fileOperationsAvailable: _pane.CanMutateFiles,
            createFolderAvailable: _pane.CanCreateFolder(context),
            refreshAvailable: _pane.IsReady && !_pane.IsNavigating);

        var uploadTargets = new List<FileOperationMenuTarget>
        {
            new(
                UploadText.ChooseFiles,
                () => _ = PickAndUploadAsync(
                    context,
                    activation,
                    UploadSourceKind.Files)),
            new(
                UploadText.ChooseFolder,
                () => _ = PickAndUploadAsync(
                    context,
                    activation,
                    UploadSourceKind.Folders)),
        };

        FileOperationMenu.Populate(
            _fileMenu.Surface,
            context,
            capabilities,
            command => _ = ExecuteFileOperationAsync(
                context,
                activation,
                command),
            transfer,
            uploadTargets,
            _pane.GetFinishExternalEdit(context));
    }

    private FileOperationMenuTransfer BuildFileOperationTransfer(
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!context.HasFileOrDirectoryItems)
        {
            return new FileOperationMenuTransfer(
                false,
                SftpText.SendToOther);
        }

        var targets = new List<FileOperationMenuTarget>();
        if (_pane.IsRemote && _browser.CanTransfer)
        {
            foreach (var destination in
                     _browser.GetTransferDestinations(_pane, context))
            {
                var destinationContext =
                    destination.CaptureFileOperationContext();
                var selection = _browser.CaptureRemoteTransferSelection(
                    _pane,
                    context,
                    destination,
                    destinationContext);
                if (selection is null)
                {
                    continue;
                }

                targets.Add(new FileOperationMenuTarget(
                    TransferTargetLabel(destination),
                    () => EnqueueRemoteTransfer(
                        activation,
                        selection)));
            }
        }
        else if (_pane.IsLocal && _browser.CanUpload)
        {
            foreach (var destination in _browser.Panes
                         .Where(candidate =>
                             !ReferenceEquals(candidate, _pane) &&
                             candidate.IsRemote &&
                             candidate.IsReady &&
                             !candidate.IsNavigating))
            {
                var destinationContext =
                    destination.CaptureFileOperationContext();
                targets.Add(new FileOperationMenuTarget(
                    TransferTargetLabel(destination),
                    () => _ = UploadLocalSelectionAsync(
                        context,
                        activation,
                        destination,
                        destinationContext)));
            }
        }

        return targets.Count switch
        {
            0 => new FileOperationMenuTransfer(
                false,
                SftpText.SendToOther),
            1 => new FileOperationMenuTransfer(
                true,
                SftpText.SendToOther,
                targets[0].Invoke),
            _ => new FileOperationMenuTransfer(
                true,
                SftpText.SendToOther,
                Targets: targets),
        };
    }

    private static string TransferTargetLabel(SftpPaneViewModel pane)
    {
        return $"{pane.HeaderTitle}    {pane.DisplayPath}".TrimEnd();
    }

    private void OnUploadDragOver(
        object? sender,
        DragEventArgs e)
    {
        if (!CanAcceptUploadDrop(e.DataTransfer, e.DragEffects))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnUploadDrop(
        object? sender,
        DragEventArgs e)
    {
        if (!CanAcceptUploadDrop(e.DataTransfer, e.DragEffects))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var context = _pane.CaptureFileOperationContext();
        var activation = _activation.Capture();
        UploadSourceSelection selection;
        try
        {
            selection = LocalFileDrop.Read(e.DataTransfer);
        }
        catch (Exception)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            _browser.ReportUploadFailure();
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        _ = UploadObservedAsync(context, activation, selection);
    }

    private bool CanAcceptUploadDrop(
        IDataTransfer dataTransfer,
        DragDropEffects allowedEffects)
    {
        if (_disposed ||
            !_activation.Capture().IsCurrent ||
            !_browser.CanUpload ||
            !_pane.IsRemote ||
            !_pane.IsReady ||
            _pane.IsNavigating ||
            (allowedEffects & DragDropEffects.Copy) == 0)
        {
            return false;
        }

        try
        {
            return dataTransfer.Contains(DataFormat.File);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task PickAndUploadAsync(
        FileOperationContext context,
        ViewActivationToken activation,
        UploadSourceKind kind)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!_pane.IsFileOperationContextCurrent(context))
        {
            ReportFileOperationExpired();
            return;
        }

        UploadSourceSelection selection;
        try
        {
            var chooser = ChooseUploadSource ?? UploadPicker.PickAsync;
            selection = await chooser(
                TopLevel.GetTopLevel(this),
                kind);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            _browser.ReportUploadFailure();
            return;
        }

        if (!activation.IsCurrent ||
            !_pane.IsFileOperationContextCurrent(context))
        {
            ReportFileOperationExpired();
            return;
        }

        await UploadObservedAsync(context, activation, selection);
    }

    private async Task UploadObservedAsync(
        FileOperationContext context,
        ViewActivationToken activation,
        UploadSourceSelection selection)
    {
        if (selection.HasRejectedSources)
        {
            _browser.ReportUploadInvalidSource();
            return;
        }

        if (selection.Paths.Count == 0)
        {
            return;
        }

        try
        {
            var result = await _browser.EnqueueUploadsAsync(
                _pane,
                context,
                selection.Paths,
                () =>
                    activation.IsCurrent &&
                    _pane.IsFileOperationContextCurrent(context));
            if (result is null)
            {
                ReportFileOperationExpired();
                return;
            }

            _browser.ReportUploadResult(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException)
        {
            _browser.ReportUploadInvalidSource();
        }
        catch (Exception)
        {
            _browser.ReportUploadFailure();
        }
    }

    private void EnqueueRemoteTransfer(
        ViewActivationToken activation,
        SftpBrowserViewModel.RemoteTransferSelection selection)
    {
        _ = EnqueueRemoteTransferObservedAsync(
            activation,
            selection);
    }

    private async Task UploadLocalSelectionAsync(
        FileOperationContext context,
        ViewActivationToken activation,
        SftpPaneViewModel destination,
        FileOperationContext destinationContext)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!_browser.CanUpload ||
            !_pane.IsFileOperationContextCurrent(context) ||
            !destination.IsFileOperationContextCurrent(
                destinationContext))
        {
            ReportFileOperationExpired();
            return;
        }

        var paths = context.Items
            .Select(static item => item.Path)
            .ToArray();
        try
        {
            var result = await _browser.EnqueueUploadsAsync(
                destination,
                destinationContext,
                paths,
                () =>
                    activation.IsCurrent &&
                    _pane.IsFileOperationContextCurrent(context) &&
                    destination.IsFileOperationContextCurrent(
                        destinationContext));
            if (result is null)
            {
                ReportFileOperationExpired();
                return;
            }

            _browser.ReportUploadResult(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException)
        {
            _browser.ReportUploadInvalidSource();
        }
        catch (Exception)
        {
            _browser.ReportUploadFailure();
        }
    }

    private async Task ExecuteFileOperationAsync(
        FileOperationContext context,
        ViewActivationToken activation,
        FileOperationCommand command)
    {
        Func<bool> isViewCurrent = () => activation.IsCurrent;
        Func<bool> contextCurrent = () =>
            _pane.IsFileOperationContextCurrent(context);
        Func<bool> resultCurrent = () =>
            isViewCurrent() &&
            _pane.IsFileOperationResultContextCurrent(context);
        switch (command)
        {
            case FileOperationCommand.Edit:
            case FileOperationCommand.EditSystem:
            case FileOperationCommand.EditExternal:
            case FileOperationCommand.ChooseEditor:
                await FileOperationActions.EditAsync(this, _pane, context, command, isViewCurrent, _browser.ReportNotice);
                return;
            case FileOperationCommand.ConfigureEditor:
                await FileOperationActions.ConfigureEditorAsync(this, _browser.ReportNotice);
                return;
            case FileOperationCommand.Delete:
                await FileOperationActions.DeleteAsync(
                    this,
                    _pane,
                    context,
                    isViewCurrent,
                    contextCurrent,
                    resultCurrent,
                    FileOperationPrompt,
                    _browser.ReportNotice);
                return;
            case FileOperationCommand.Rename:
                await FileOperationActions.RenameAsync(
                    this,
                    _pane,
                    context,
                    isViewCurrent,
                    contextCurrent,
                    resultCurrent,
                    FileOperationPrompt,
                    _browser.ReportNotice);
                return;
            case FileOperationCommand.Copy:
                await FileOperationActions.CopyAsync(
                    this,
                    _pane,
                    context,
                    isViewCurrent,
                    contextCurrent,
                    resultCurrent,
                    FileOperationPrompt,
                    _browser.ReportNotice);
                return;
            case FileOperationCommand.NewFolder:
                await FileOperationActions.NewFolderAsync(
                    this,
                    _pane,
                    context,
                    isViewCurrent,
                    contextCurrent,
                    resultCurrent,
                    FileOperationPrompt,
                    _browser.ReportNotice);
                return;
            case FileOperationCommand.CopyPath:
                await FileOperationActions.CopyPathAsync(
                    this,
                    context,
                    () =>
                        isViewCurrent() &&
                        contextCurrent(),
                    _browser.ReportNotice);
                return;
            case FileOperationCommand.Open:
                await OpenFileOperationAsync(
                    context,
                    activation);
                return;
            case FileOperationCommand.Refresh:
                await RefreshFileOperationAsync(
                    context,
                    activation);
                return;
            case FileOperationCommand.Permissions:
                break;
            default:
                return;
        }

        if (!activation.IsCurrent)
        {
            return;
        }

        if (!_pane.IsFileOperationContextCurrent(context) ||
            !context.HasSingleItem)
        {
            ReportFileOperationExpired();
            return;
        }

        try
        {
            var entry = await _pane.ReloadFileOperationEntryAsync(
                context,
                context.Items[0],
                CancellationToken.None);
            if (!activation.IsCurrent)
            {
                return;
            }

            if (!_pane.IsFileOperationContextCurrent(context))
            {
                ReportFileOperationExpired();
                return;
            }

            if (entry is null)
            {
                ReportFileOperationMissing();
                return;
            }

            await FilePropertiesDialog.ShowAsync(
                this,
                _pane,
                context,
                activation,
                entry);
        }
        catch (Exception exception)
        {
            var error = SftpErrorPresenter.ForDirectory(exception);
            _browser.ReportNotice(
                Strings.Get(error.TitleKey),
                error.Detail ?? Strings.Get(error.MessageKey));
        }
    }

    private async Task OpenFileOperationAsync(
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!_pane.IsFileOperationContextCurrent(context) ||
            !context.HasSingleItem ||
            context.Items[0].Kind != FileEntryKind.Directory)
        {
            ReportFileOperationExpired();
            return;
        }

        await _pane.OpenDirectoryAsync(context.Items[0]);
    }

    private async Task RefreshFileOperationAsync(
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!_pane.IsFileOperationContextCurrent(context))
        {
            ReportFileOperationExpired();
            return;
        }

        await ReloadObservedAsync();
    }

    private async Task ReloadObservedAsync()
    {
        try
        {
            await _pane.ReloadAsync();
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
        }
    }

    private void ReportFileOperationExpired()
    {
        _browser.ReportNotice(
            SftpText.OperationExpired,
            SftpText.OperationReselect);
    }

    private void ReportFileOperationMissing()
    {
        _browser.ReportNotice(
            SftpText.OperationItemMissing,
            SftpText.OperationReselect);
    }

    private Task SendToPaneObservedAsync(
        SftpBrowserViewModel.RemoteTransferSelection selection,
        ViewActivationToken activation)
    {
        return EnqueueRemoteTransferObservedAsync(
            activation,
            selection);
    }

    private async Task EnqueueRemoteTransferObservedAsync(
        ViewActivationToken activation,
        SftpBrowserViewModel.RemoteTransferSelection selection)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        try
        {
            if (!await _browser.EnqueueRemoteTransfersAsync(
                    selection,
                    () => activation.IsCurrent))
            {
                ReportFileOperationExpired();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            _browser.ReportNotice(
                TransferText.EnqueueFailed,
                null);
        }
    }

    private void AddPane()
    {
        _browser.AddPaneAfter(_pane);
    }

    private void ClosePane()
    {
        _ = ClosePaneObservedAsync();
    }

    private async Task ClosePaneObservedAsync()
    {
        try
        {
            await _browser.ClosePaneAsync(_pane);
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.CloseSessionFailed, null);
        }
    }

    private async Task OpenEndpointObservedAsync(NestDeck.Core.Hosts.HostProfile? host)
    {
        try
        {
            await _browser.OpenEndpointAsync(_pane, host);
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ConnectionFailed, null);
        }
    }

    private async Task OpenDirectoryObservedAsync(SftpFileItemViewModel file)
    {
        try
        {
            await _pane.OpenDirectoryAsync(file);
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
        }
    }

    private async Task<bool> NavigateFromPathBarAsync(string path)
    {
        if (_pane.IsNavigating)
        {
            return false;
        }

        try
        {
            return await _pane.NavigateTypedAsync(path);
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
            return false;
        }
    }

    private async Task GoBackObservedAsync()
    {
        try
        {
            await _pane.GoBackAsync();
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
        }
    }

    private async Task GoForwardObservedAsync()
    {
        try
        {
            await _pane.GoForwardAsync();
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
        }
    }

    private async Task GoUpObservedAsync()
    {
        try
        {
            await _pane.GoUpAsync();
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ReadDirectoryFailed, null);
        }
    }

    private async Task RetryObservedAsync()
    {
        try
        {
            await _pane.RetryAsync();
        }
        catch (Exception)
        {
            _browser.ReportNotice(SftpText.ConnectionFailed, null);
        }
    }

    private static string EndpointText(NestDeck.Core.Hosts.HostProfile host)
    {
        var endpoint = $"{host.Username}@{host.Address}";
        return host.Port is 0 or 22
            ? endpoint
            : $"{endpoint} {host.Port}";
    }

    private static Arc.Button IconButton(
        string label,
        Geometry icon,
        Action? action = null)
    {
        var button = new Arc.Button
        {
            Variant = Arc.ButtonVariant.Ghost,
            Size = Arc.ControlSize.Small,
            Width = 26,
            Height = 26,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Content = Glyph(icon, 14, null),
        };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        if (action is not null)
        {
            button.Click += (_, _) => action();
        }
        return button;
    }

    private static void SetButtonLabel(Arc.Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
    }

    private static Arc.ArcGlyph Glyph(
        Geometry icon,
        double size,
        string? color)
    {
        var glyph = new Arc.ArcGlyph
        {
            Data = icon,
            Size = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        if (color is not null)
        {
            glyph.Bind(
                Arc.ArcGlyph.ForegroundProperty,
                new DynamicResourceExtension(color));
        }

        return glyph;
    }

    private static TextBlock Label(
        string text,
        int size,
        string color)
    {
        var label = new TextBlock
        {
            Text = text,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(size),
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension(color));
        return label;
    }
}
