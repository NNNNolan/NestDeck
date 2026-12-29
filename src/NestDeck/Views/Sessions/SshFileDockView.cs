using NestDeck.Styles;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;
using NestDeck.Models.Transfers;
using NestDeck.Resources;
using NestDeck.ViewModels.Sessions;
using NestDeck.ViewModels.Sftp;
using NestDeck.Views.Sftp;
using Arc = TKCode.Arc;
using TableToken = TKCode.Arc.DesignTokens.TableTokenKind;

namespace NestDeck.Views.Sessions;

public partial class SshFileDockView : UserControl, IDisposable
{
    internal const double TreeWidth = 180;
    private const double CompactTreeWidth = 132;
    private const double SizeColumnMinWidth = 300;
    private const double ModifiedColumnMinWidth = 380;
    private const double MetadataColumnsMinWidth = 600;
    private static readonly FuncValueConverter<object?, bool> HasNodeValue =
        new(static value => value is not null);
    private readonly Dictionary<SshDirectoryNodeViewModel, Arc.TreeViewItem> _nodes = [];
    private readonly FileOperationMenu.Attachment _fileMenu;
    private readonly ViewActivationTracker _activation;
    private SshFileDockViewModel? _viewModel;
    private CancellationTokenSource? _treeSyncCancellation;
    private bool _columnLayoutInitialized;
    private bool _showModifiedColumn = true;
    private bool _showSizeColumn = true;
    private bool _showMetadataColumns = true;
    private double _width = 900;
    private IReadOnlyList<double>? _treeShares;
    private bool _disposed;

    public SshFileDockView()
    {
        InitializeComponent();
        PaneLayout.LayoutChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, PaneLayout) && args.Sizes.Count == 2)
            {
                _treeShares = args.Sizes;
            }
        };
        AutomationProperties.SetName(this, SftpText.FileBrowser);

        FileTable.Resources[TableToken.CompactBreakpoint] = 0d;
        FileTable.Resources[TableToken.MinTableWidth] = 300d;
        FileTable.Resources[TableToken.HeaderHeight] = 21d;
        FileTable.Resources[TableToken.RowHeight] = 27d;
        FileTable.Resources[TableToken.CellInlinePadding] = 12d;
        FileTable.Resources[TableToken.SelectColumnWidth] = 32d;
        FileTable.Resources[TableToken.FooterHeight] = 28d;
        PathBar.Label = SftpText.CurrentDirectory;
        PathBar.OverflowLabel = SftpText.MoreParents;
        BuildColumns();
        _activation = new ViewActivationTracker(this);
        _fileMenu = FileOperationMenu.Attach(
            FileTable,
            () => _viewModel?.Pane,
            RebuildFileOperationMenu);
        FileTable.AddHandler(
            InputElement.KeyDownEvent,
            OnFileTableKeyDown,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        DragDrop.SetAllowDrop(FileTable, true);
        FileTable.AddHandler(DragDrop.DragOverEvent, OnUploadDragOver);
        FileTable.AddHandler(DragDrop.DropEvent, OnUploadDrop);
        FileTable.AddHandler(
            InputElement.PointerPressedEvent,
            OnFileTablePointerPressed,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        FileTable.SizeChanged += OnFileTableSizeChanged;

        DirectoryTree.ItemTemplate = new FuncDataTemplate<Arc.TreeViewItem>(
            (_, _) => FolderRow());
        DirectoryTree.ItemExpanded += OnTreeItemExpanded;
        DirectoryTree.ItemInvoked += OnTreeItemInvoked;

        BackButton.Click += async (_, _) => await ExecuteAsync(GoBackAsync);
        ForwardButton.Click += async (_, _) =>
            await ExecuteAsync(GoForwardAsync);
        UpButton.Click += async (_, _) => await ExecuteAsync(GoUpAsync);
        RetryButton.Click += async (_, _) => await ExecuteAsync(RetryAsync);
        RefreshButton.Click += async (_, _) => await ExecuteAsync(RefreshAsync);
        DownloadButton.Click += async (_, _) => await DownloadSelectedAsync();
        CloseButton.Click += (_, _) =>
        {
            _activation.Invalidate();
            CloseFileOperationMenu();
            _viewModel?.RequestClose();
        };
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
        UpdateStateSurfaces();
        UpdateNavigation();
        UpdateTreeVisibility();
    }

    public SshFileDockViewModel? ViewModel => _viewModel;

    internal Func<TopLevel?, Task<string?>>? ChooseDownloadDirectory { get; set; }

    internal Func<
        TopLevel?,
        UploadSourceKind,
        Task<UploadSourceSelection>>? ChooseUploadSource { get; set; }

    internal IFileOperationPrompt FileOperationPrompt { get; set; } =
        ArcFileOperationPrompt.Instance;

    internal Arc.Table FileTableControl => FileTable;

    internal Arc.DropdownMenu UploadMenuControl => UploadMenu;

    internal Arc.TreeView DirectoryTreeControl => DirectoryTree;

    internal PathBar PathBarControl => PathBar;

    internal Arc.Button RefreshButtonControl => RefreshButton;

    internal ViewActivationToken CaptureViewActivation()
    {
        return _activation.Capture();
    }

    internal bool IsViewActivationCurrent(
        ViewActivationToken token)
    {
        return _activation.IsCurrent(token);
    }

    internal static double CalculateHeight(double hostHeight)
    {
        return Math.Clamp(hostHeight * 0.32, 200, 216);
    }

    internal static bool ShowsTreeAt(double width) => width > 630;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activation.Dispose();
        _fileMenu.Dispose();
        CancelTreeSync();
        FileTable.RemoveHandler(
            InputElement.KeyDownEvent,
            OnFileTableKeyDown);
        FileTable.SizeChanged -= OnFileTableSizeChanged;
        FileTable.RemoveHandler(
            InputElement.PointerPressedEvent,
            OnFileTablePointerPressed);
        PathBar.NavigateAsync = null;
        DetachViewModel();
    }

    private void BuildColumns(
        bool showModified = true,
        bool showSize = true,
        bool showMetadata = true)
    {
        FileTable.Columns.Clear();

        var name = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
            SftpText.Name,
            file => file.Name,
            "name");
        name.Width = new GridLength(2, GridUnitType.Star);
        name.CellTemplate = new FuncDataTemplate<SftpFileItemViewModel>(
            (_, _) =>
            {
                var host = new ContentControl
                {
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                host.DataContextChanged += (_, _) =>
                {
                    host.Content =
                        host.DataContext is SftpFileItemViewModel file
                            ? FileNameCell(file)
                            : null;
                };
                return host;
            });
        FileTable.Columns.Add(name);

        if (showSize)
        {
            var size = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
                SftpText.Size,
                file => file.SizeText,
                "size");
            size.SortValueSelector = value =>
                ((SftpFileItemViewModel)value).Entry.Size;
            size.Width = new GridLength(96);
            FileTable.Columns.Add(size);
        }

        if (showMetadata)
        {
            var permissions = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
                SftpText.Permissions,
                file => file.Permissions,
                "permissions");
            permissions.Width = new GridLength(124);
            FileTable.Columns.Add(permissions);
        }

        if (showModified)
        {
            var modified = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
                SftpText.Modified,
                file => file.ModifiedText,
                "modified");
            modified.SortValueSelector = value =>
                ((SftpFileItemViewModel)value).Entry.LastWriteTimeUtc;
            modified.Width = new GridLength(120);
            FileTable.Columns.Add(modified);
        }

        if (showMetadata)
        {
            var owner = Arc.DataTableColumn.Create<SftpFileItemViewModel>(
                SftpText.Owner,
                file => file.Owner,
                "owner");
            owner.Width = new GridLength(96);
            FileTable.Columns.Add(owner);
        }
    }

    internal void UpdateColumnsForWidth(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var showSize = width >= SizeColumnMinWidth;
        var showModified = width >= ModifiedColumnMinWidth;
        var showMetadata = width >= MetadataColumnsMinWidth;
        if (_columnLayoutInitialized &&
            showModified == _showModifiedColumn &&
            showSize == _showSizeColumn &&
            showMetadata == _showMetadataColumns)
        {
            return;
        }

        _columnLayoutInitialized = true;
        _showModifiedColumn = showModified;
        _showSizeColumn = showSize;
        _showMetadataColumns = showMetadata;
        BuildColumns(showModified, showSize, showMetadata);
        ApplyColumnHeaders();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        var viewModel = DataContext as SshFileDockViewModel;
        if (ReferenceEquals(viewModel, _viewModel))
        {
            return;
        }

        CancelTreeSync();
        CloseFileOperationMenu();
        _activation.Invalidate();
        DetachViewModel();
        _viewModel = viewModel;
        AttachViewModel();
        RebuildTree();
        if (_viewModel?.Pane.IsReady == true)
        {
            ScheduleTreeSync();
        }

        UpdateStateSurfaces();
        UpdateBreadcrumbs();
        UpdateNavigation();
        UpdateHeader();
        UpdateTreeVisibility();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Pane.PropertyChanged += OnPanePropertyChanged;
        _viewModel.Root.Children.CollectionChanged += OnRootChildrenChanged;
        var pane = _viewModel.Pane;
        PathBar.NavigateAsync = path => NavigateFromPathBarAsync(pane, path);
        FileTable.SetFiles(_viewModel.Pane.VisibleFiles);
        FileTable.Bind(
            Arc.Table.SelectedItemsProperty,
            new Binding(nameof(SftpPaneViewModel.SelectedItems))
            {
                Source = _viewModel.Pane,
                Mode = BindingMode.TwoWay,
            });
    }

    private void DetachViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Pane.PropertyChanged -= OnPanePropertyChanged;
            _viewModel.Root.Children.CollectionChanged -= OnRootChildrenChanged;
        }

        _nodes.Clear();
        DirectoryTree.Items.Clear();
        PathBar.CancelEdit();
        PathBar.NavigateAsync = null;
        PathBar.SetPath(string.Empty, []);
        FileTable.SetFiles(null);
    }

    private void OnViewModelPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SshFileDockViewModel.ShowTree))
        {
            UpdateTreeVisibility();
        }
    }

    private void OnPanePropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            ApplyLocalization();
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(SftpPaneViewModel.IsDeleting):
                UpdateStateSurfaces();
                break;
            case nameof(SftpPaneViewModel.State):
                UpdateStateSurfaces();
                UpdateNavigation();
                UpdateHeader();
                if (_viewModel?.Pane is { IsReady: true })
                {
                    foreach (var node in _nodes.Keys.ToArray())
                    {
                        if (node.Path == _viewModel.Pane.CurrentPath)
                        {
                            RefreshNode(node);
                        }
                    }
                    ScheduleTreeSync();
                }

                break;
            case nameof(SftpPaneViewModel.Host):
                _activation.Invalidate();
                UpdateHeader();
                UpdateTreeVisibility();
                break;
            case nameof(SftpPaneViewModel.CurrentPath):
                _activation.Invalidate();
                UpdateHeader();
                UpdateTreeVisibility();
                ScheduleTreeSync();
                break;
            case nameof(SftpPaneViewModel.VisibleFiles):
                FileTable.SetFiles(_viewModel?.Pane.VisibleFiles);
                break;
            case nameof(SftpPaneViewModel.Breadcrumbs):
                UpdateBreadcrumbs();
                break;
            case nameof(SftpPaneViewModel.CanGoBack):
            case nameof(SftpPaneViewModel.CanGoForward):
            case nameof(SftpPaneViewModel.CanGoUp):
            case nameof(SftpPaneViewModel.IsLoading):
                UpdateNavigation();
                break;
            case nameof(SftpPaneViewModel.IsNavigating):
                UpdateNavigation();
                UpdateStateSurfaces();
                break;
            case nameof(SftpPaneViewModel.ErrorPath):
                UpdateErrorVisibility();
                break;
            case nameof(SftpPaneViewModel.ErrorDetail):
                UpdateErrorVisibility();
                break;
        }
    }

    private void OnRootChildrenChanged(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel is { } viewModel)
            RefreshNode(viewModel.Root);
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _width = e.NewSize.Width;
        FilterField.IsVisible = ShowsTreeAt(_width);
        UpdateTreeVisibility();
    }

    private void OnFileTableSizeChanged(
        object? sender,
        SizeChangedEventArgs e)
    {
        UpdateColumnsForWidth(e.NewSize.Width);
    }

    private void UpdateStateSurfaces()
    {
        var pane = _viewModel?.Pane;
        DirectoryTree.IsEnabled = pane?.IsDeleting != true;
        FilterField.IsEnabled = pane is
        {
            IsReady: true,
            IsNavigating: false,
            IsDeleting: false,
        };
        UpdateNavigation();
        UpdateErrorVisibility();
        UpdateTreeVisibility();
    }

    private void OnCancelDeleteClick(object? sender, RoutedEventArgs e) => _viewModel?.Pane.CancelDelete();

    private void UpdateErrorVisibility()
    {
        var pane = _viewModel?.Pane;
        ErrorPathText.Text = pane?.ErrorPath ?? string.Empty;
        ErrorPathText.IsVisible =
            !string.IsNullOrWhiteSpace(ErrorPathText.Text);
        ErrorDetailText.Text = pane?.ErrorDetail ?? string.Empty;
        ErrorDetailText.IsVisible =
            !string.IsNullOrWhiteSpace(ErrorDetailText.Text);
    }

    private void UpdateNavigation()
    {
        var pane = _viewModel?.Pane;
        var canNavigate = pane is
        {
            IsLoading: false,
            IsNavigating: false,
            IsDeleting: false,
        };
        BackButton.IsEnabled = canNavigate && pane?.CanGoBack == true;
        ForwardButton.IsEnabled = canNavigate && pane?.CanGoForward == true;
        UpButton.IsEnabled = canNavigate && pane?.CanGoUp == true;
        RefreshButton.IsEnabled = pane is
        {
            IsReady: true,
            IsNavigating: false,
            IsDeleting: false,
        };
        RetryButton.IsVisible = pane?.CanRetry == true;
    }

    private void UpdateBreadcrumbs()
    {
        var items = new List<Arc.BreadcrumbItem>();
        var pane = _viewModel?.Pane;
        if (pane is not null)
        {
            for (var index = 0; index < pane.Breadcrumbs.Count; index++)
            {
                var crumb = pane.Breadcrumbs[index];
                items.Add(new Arc.BreadcrumbItem
                {
                    Content = crumb.Label,
                    Tag = crumb.Path,
                });
            }
        }

        PathBar.SetPath(
            pane?.CurrentPath ?? string.Empty,
            items,
            pane);
    }

    private void UpdateHeader()
    {
        FileTable.Caption =
            _viewModel?.FileListCaption ?? SftpText.FileList;
    }

    private void ApplyLocalization()
    {
        AutomationProperties.SetName(this, SftpText.FileBrowser);
        ApplyColumnHeaders();
        FileTable.EmptyMessage =
            _viewModel?.Pane.EmptyMessage ?? string.Empty;
        PathBar.Label = SftpText.CurrentDirectory;
        PathBar.OverflowLabel = SftpText.MoreParents;
        UpdateHeader();
        RebuildTree();
        if (_viewModel?.Pane.IsReady == true)
            ScheduleTreeSync();
    }

    private void ApplyColumnHeaders()
    {
        SetColumnHeader("name", SftpText.Name);
        SetColumnHeader("modified", SftpText.Modified);
        SetColumnHeader("size", SftpText.Size);
        SetColumnHeader("permissions", SftpText.Permissions);
        SetColumnHeader("owner", SftpText.Owner);
    }

    private void SetColumnHeader(string key, string header)
    {
        var column = FileTable.Columns.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, key, StringComparison.Ordinal));
        if (column is not null)
        {
            column.Header = header;
        }
    }

    private void UpdateTreeVisibility()
    {
        var viewModel = _viewModel;
        var show =
            ShowsTreeAt(_width) &&
            viewModel?.ShowTree == true &&
            viewModel.Pane.IsReady;
        DirectoryTree.IsVisible = show;
        if (!show)
        {
            PaneLayout.Panels.Remove(TreePanel);
            return;
        }

        if (!PaneLayout.Panels.Contains(TreePanel))
        {
            PaneLayout.Panels.Insert(0, TreePanel);
        }

        var treeWidth = _width <= 700 ? CompactTreeWidth : TreeWidth;
        var share = treeWidth * 100 / (_width - PaneLayout.Gap);
        PaneLayout.Sizes = _treeShares ?? [share, 100 - share];
    }

    private void RebuildTree()
    {
        _nodes.Clear();
        DirectoryTree.SelectedItem = null;
        DirectoryTree.Items.Clear();
        if (_viewModel is null)
        {
            return;
        }

        foreach (var root in _viewModel.Roots)
        {
            DirectoryTree.Items.Add(CreateTreeNode(root));
        }
    }

    private Arc.TreeViewItem CreateTreeNode(SshDirectoryNodeViewModel node)
    {
        var item = new Arc.TreeViewItem
        {
            Header = node.Name,
            Value = node,
        };
        _nodes[node] = item;
        RefreshChildren(item, node);
        return item;
    }

    private void RefreshNode(SshDirectoryNodeViewModel node)
    {
        if (!_nodes.TryGetValue(node, out var item))
            return;

        item.Header = node.Name;
        RefreshChildren(item, node);
    }

    private void RefreshChildren(
        Arc.TreeViewItem item,
        SshDirectoryNodeViewModel node)
    {
        if (node.HasLoadError)
        {
            ShowTreeNodePlaceholder(item, SftpText.ReadDirectoryFailed);
            return;
        }

        if (!node.IsLoaded)
        {
            ShowTreeNodePlaceholder(item, string.Empty);
            return;
        }

        var desiredNodes = node.Children.ToArray();
        var desired = new Arc.TreeViewItem[desiredNodes.Length];
        for (var index = 0; index < desiredNodes.Length; index++)
        {
            var child = desiredNodes[index];
            desired[index] = _nodes.TryGetValue(child, out var childItem)
                ? childItem
                : CreateTreeNode(child);
        }

        var desiredSet = desiredNodes.ToHashSet();
        for (var index = item.Items.Count - 1; index >= 0; index--)
        {
            if (item.Items[index] is Arc.TreeViewItem
                {
                    Value: SshDirectoryNodeViewModel child,
                } &&
                desiredSet.Contains(child))
            {
                continue;
            }

            if (item.Items[index] is Arc.TreeViewItem
                {
                    Value: SshDirectoryNodeViewModel removed,
                })
            {
                RemoveNode(removed);
            }

            item.Items.RemoveAt(index);
        }

        for (var index = 0; index < desired.Length; index++)
        {
            if (index < item.Items.Count &&
                ReferenceEquals(item.Items[index], desired[index]))
            {
                continue;
            }

            var existingIndex = -1;
            for (var search = index + 1;
                 search < item.Items.Count;
                 search++)
            {
                if (ReferenceEquals(item.Items[search], desired[index]))
                {
                    existingIndex = search;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                item.Items.RemoveAt(existingIndex);
            }

            item.Items.Insert(index, desired[index]);
        }
    }

    private void ShowTreeNodePlaceholder(
        Arc.TreeViewItem item,
        string header)
    {
        if (item.Items.Count == 1 &&
            item.Items[0] is Arc.TreeViewItem
            {
                Value: null,
                IsDisabled: true,
            } placeholder &&
            string.Equals(
                placeholder.Header as string,
                header,
                StringComparison.Ordinal))
        {
            return;
        }

        RemoveMappedChildren(item);
        item.Items.Clear();
        item.Items.Add(new Arc.TreeViewItem
        {
            Header = header,
            IsDisabled = true,
        });
    }

    private void RemoveMappedChildren(Arc.TreeViewItem item)
    {
        foreach (var child in item.Items
                     .OfType<Arc.TreeViewItem>()
                     .Select(static child => child.Value)
                     .OfType<SshDirectoryNodeViewModel>()
                     .ToArray())
        {
            RemoveNode(child);
        }
    }

    private void RemoveNode(SshDirectoryNodeViewModel node)
    {
        if (!_nodes.Remove(node))
            return;

        foreach (var child in node.Children)
        {
            RemoveNode(child);
        }
    }

    private void ScheduleTreeSync()
    {
        if (_disposed ||
            _viewModel is not { Pane.IsReady: true } viewModel ||
            string.IsNullOrWhiteSpace(viewModel.Pane.CurrentPath))
        {
            CancelTreeSync();
            return;
        }

        CancelTreeSync();
        var cancellation = new CancellationTokenSource();
        _treeSyncCancellation = cancellation;
        _ = SyncTreeToCurrentPathAsync(
            viewModel,
            viewModel.Pane.CurrentPath,
            cancellation);
    }

    private async Task SyncTreeToCurrentPathAsync(
        SshFileDockViewModel viewModel,
        string path,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            if (DirectoryTree.SelectedItem is Arc.TreeViewItem
                {
                    Value: SshDirectoryNodeViewModel selected,
                } &&
                !string.Equals(selected.Path, path, StringComparison.Ordinal))
            {
                DirectoryTree.SelectedItem = null;
            }

            var chain = new List<(
                SshDirectoryNodeViewModel Node,
                Arc.TreeViewItem Item)>();
            var current = viewModel.Root;
            if (!_nodes.TryGetValue(current, out var currentItem))
                return;

            chain.Add((current, currentItem));
            var currentPath = "/";

            foreach (var segment in path.Split(
                         '/',
                         StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!current.IsLoaded)
                {
                    await viewModel
                        .ExpandNodeAsync(current, cancellationToken)
                        .ConfigureAwait(true);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!current.IsLoaded)
                    {
                        return;
                    }

                    RefreshNode(current);
                }

                currentPath = currentPath == "/"
                    ? $"/{segment}"
                    : $"{currentPath}/{segment}";
                var next = current.Children.FirstOrDefault(child =>
                    string.Equals(
                        child.Path,
                        currentPath,
                        StringComparison.Ordinal));
                if (next is null)
                {
                    break;
                }

                current = next;
                if (!_nodes.TryGetValue(current, out currentItem))
                {
                    currentItem = CreateTreeNode(current);
                    chain[^1].Item.Items.Add(currentItem);
                }

                chain.Add((current, currentItem));
            }

            if (_disposed ||
                !ReferenceEquals(_viewModel, viewModel) ||
                !ReferenceEquals(_treeSyncCancellation, cancellation) ||
                !string.Equals(
                    viewModel.Pane.CurrentPath,
                    path,
                    StringComparison.Ordinal))
            {
                return;
            }

            foreach (var ancestor in chain.Take(chain.Count - 1))
            {
                ancestor.Item.IsExpanded = true;
            }

            DirectoryTree.SelectedItem = string.Equals(
                current.Path,
                path,
                StringComparison.Ordinal)
                ? currentItem
                : null;
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_disposed && ReferenceEquals(_viewModel, viewModel))
            {
                viewModel.ReportUnexpected(exception);
            }
        }
        finally
        {
            if (ReferenceEquals(_treeSyncCancellation, cancellation))
            {
                _treeSyncCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void CancelTreeSync()
    {
        var cancellation = _treeSyncCancellation;
        _treeSyncCancellation = null;
        cancellation?.Cancel();
    }

    private async void OnTreeItemExpanded(
        object? sender,
        Arc.TreeViewItemEventArgs e)
    {
        if (e.Item is not Arc.TreeViewItem
            {
                Value: SshDirectoryNodeViewModel node,
            } item ||
            _viewModel is not { } viewModel)
        {
            return;
        }

        await ExecuteAsync(async () =>
        {
            await viewModel.ExpandNodeAsync(node);
            if (!_disposed && ReferenceEquals(_viewModel, viewModel))
            {
                RefreshNode(node);
            }
        });
    }

    private async void OnTreeItemInvoked(
        object? sender,
        Arc.TreeViewItemEventArgs e)
    {
        if (e.Item is Arc.TreeViewItem
            {
                Value: SshDirectoryNodeViewModel node,
            } &&
            _viewModel is { } viewModel)
        {
            await ExecuteAsync(
                () => viewModel.Pane.NavigateAsync(node.Path));
        }
    }

    private Control FileNameCell(SftpFileItemViewModel file)
    {
        var name = new TextBlock
        {
            Text = file.Name,
            [!TextBlock.FontSizeProperty] = Palette.UiFontSize(13),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.Bind(
            TextBlock.ForegroundProperty,
            new DynamicResourceExtension("Ink"));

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
            Variant = Arc.ButtonVariant.Text,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 0,
            Height = 27,
        };
        AutomationProperties.SetName(open, SftpText.OpenFolder(file.Name));
        open.Click += async (_, e) =>
        {
            e.Handled = true;
            if (_viewModel is
                {
                    Pane.IsNavigating: false,
                } viewModel)
            {
                await ExecuteAsync(
                    () => viewModel.Pane.OpenDirectoryAsync(file));
            }
        };
        return open;
    }

    private static Control FolderRow()
    {
        var text = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        text.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(Arc.TreeViewItem.Header)));

        var icon = SftpFileSymbols.CreateIcon(SftpFileSymbol.Folder);
        icon.Bind(
            Visual.IsVisibleProperty,
            new Binding(nameof(Arc.TreeViewItem.Value))
            {
                Converter = HasNodeValue,
            });
        AutomationProperties.SetAccessibilityView(
            icon,
            AccessibilityView.Raw);

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, text },
        };
    }

    private Task GoBackAsync()
    {
        return _viewModel is { } viewModel
            ? viewModel.Pane.GoBackAsync()
            : Task.CompletedTask;
    }

    private Task GoForwardAsync()
    {
        return _viewModel is { } viewModel
            ? viewModel.Pane.GoForwardAsync()
            : Task.CompletedTask;
    }

    private Task GoUpAsync()
    {
        return _viewModel is { } viewModel
            ? viewModel.Pane.GoUpAsync()
            : Task.CompletedTask;
    }

    private Task RefreshAsync()
    {
        return _viewModel is
            {
                Pane:
                {
                    IsReady: true,
                    IsNavigating: false,
                },
            } viewModel
            ? viewModel.Pane.ReloadAsync()
            : Task.CompletedTask;
    }

    private Task RetryAsync()
    {
        return _viewModel is { } viewModel
            ? viewModel.Pane.RetryAsync()
            : Task.CompletedTask;
    }

    private async Task<bool> NavigateFromPathBarAsync(
        SftpPaneViewModel pane,
        string path)
    {
        if (_disposed ||
            pane.IsNavigating ||
            !ReferenceEquals(_viewModel?.Pane, pane))
        {
            return false;
        }

        try
        {
            var navigated = await pane.NavigateTypedAsync(path);
            return navigated &&
                   !_disposed &&
                   ReferenceEquals(_viewModel?.Pane, pane);
        }
        catch (Exception exception)
        {
            if (!_disposed && ReferenceEquals(_viewModel?.Pane, pane))
            {
                _viewModel.ReportUnexpected(exception);
            }

            return false;
        }
    }

    private void OnFileTablePointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 ||
            !e.GetCurrentPoint(FileTable).Properties.IsLeftButtonPressed ||
            FindFileFromSource(e.Source) is not
            {
                IsDirectory: true,
            } file ||
            _viewModel is not
            {
                Pane.IsNavigating: false,
            } viewModel)
        {
            return;
        }

        e.Handled = true;
        _ = ExecuteAsync(
            () => viewModel.Pane.OpenDirectoryAsync(file));
    }

    private static SftpFileItemViewModel? FindFileFromSource(object? source)
    {
        for (var current = source as StyledElement;
             current is not null && current is not Arc.Table;
             current = current.Parent)
        {
            if (current is Control row &&
                row.GetType().FullName == "TKCode.Arc.TableRow" &&
                row.GetType()
                    .GetProperties()
                    .FirstOrDefault(static property =>
                        property.Name == "Item" &&
                        property.GetIndexParameters().Length == 0)
                    ?.GetValue(row) is SftpFileItemViewModel rowFile)
            {
                return rowFile;
            }

            if (current.DataContext is SftpFileItemViewModel file)
            {
                return file;
            }
        }

        return null;
    }

    private void OnFileTableKeyDown(
        object? sender,
        KeyEventArgs e)
    {
        if (e.Key != Key.C ||
            !e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            _viewModel is not { } viewModel ||
            viewModel.Pane.SelectedItems.Count == 0)
        {
            return;
        }

        var context = viewModel.CaptureFileOperationContext();
        var activation = _activation.Capture();
        e.Handled = true;
        _ = FileOperationActions.CopyPathAsync(
            this,
            context,
            () =>
                ReferenceEquals(_viewModel, viewModel) &&
                activation.IsCurrent &&
                viewModel.IsFileOperationContextCurrent(context),
            viewModel.ReportFileOperationNotice);
    }

    private void RebuildFileOperationMenu()
    {
        if (_viewModel is not { } viewModel)
        {
            _fileMenu.Surface.Items.Clear();
            return;
        }

        var context = viewModel.CaptureFileOperationContext();
        var activation = _activation.Capture();
        var capabilities = FileOperationPolicy.GetCapabilities(
            context,
            viewModel.CanDownload,
            viewModel.IsFileOperationContextCurrent(context),
            viewModel.CanUpload,
            fileOperationsAvailable: viewModel.Pane.CanMutateFiles,
            createFolderAvailable:
                viewModel.Pane.CanCreateFolder(context),
            refreshAvailable:
                viewModel.Pane.IsReady &&
                !viewModel.Pane.IsNavigating);
        var uploadTargets = new List<FileOperationMenuTarget>
        {
            new(
                UploadText.ChooseFiles,
                () => _ = PickAndUploadAsync(
                    viewModel,
                    context,
                    activation,
                    UploadSourceKind.Files)),
            new(
                UploadText.ChooseFolder,
                () => _ = PickAndUploadAsync(
                    viewModel,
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
            new FileOperationMenuTransfer(
                capabilities.CanTransfer,
                SftpText.DownloadTo,
                () => _ = ExecuteFileOperationAsync(
                    context,
                    activation,
                    FileOperationCommand.Download),
                Icon: Arc.ArcIcons.Download),
            uploadTargets: uploadTargets,
            finishExternalEdit: viewModel.Pane.GetFinishExternalEdit(context));
    }

    private async Task ExecuteFileOperationAsync(
        FileOperationContext context,
        ViewActivationToken activation,
        FileOperationCommand command)
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        try
        {
            Func<bool> isViewCurrent = () => activation.IsCurrent;
            Func<bool> contextCurrent = () =>
                viewModel.IsFileOperationContextCurrent(context);
            Func<bool> resultCurrent = () =>
                isViewCurrent() &&
                viewModel.Pane.IsFileOperationResultContextCurrent(context);
            switch (command)
            {
                case FileOperationCommand.Edit:
                case FileOperationCommand.EditSystem:
                case FileOperationCommand.EditExternal:
                case FileOperationCommand.ChooseEditor:
                    await FileOperationActions.EditAsync(this, viewModel.Pane, context, command, isViewCurrent, viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.ConfigureEditor:
                    await FileOperationActions.ConfigureEditorAsync(this, viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.Open:
                    await OpenFileOperationAsync(
                        viewModel,
                        context,
                        activation);
                    break;
                case FileOperationCommand.Delete:
                    await FileOperationActions.DeleteAsync(
                        this,
                        viewModel.Pane,
                        context,
                        isViewCurrent,
                        contextCurrent,
                        resultCurrent,
                        FileOperationPrompt,
                        viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.Rename:
                    await FileOperationActions.RenameAsync(
                        this,
                        viewModel.Pane,
                        context,
                        isViewCurrent,
                        contextCurrent,
                        resultCurrent,
                        FileOperationPrompt,
                        viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.Copy:
                    await FileOperationActions.CopyAsync(
                        this,
                        viewModel.Pane,
                        context,
                        isViewCurrent,
                        contextCurrent,
                        resultCurrent,
                        FileOperationPrompt,
                        viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.NewFolder:
                    await FileOperationActions.NewFolderAsync(
                        this,
                        viewModel.Pane,
                        context,
                        isViewCurrent,
                        contextCurrent,
                        resultCurrent,
                        FileOperationPrompt,
                        viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.CopyPath:
                    await FileOperationActions.CopyPathAsync(
                        this,
                        context,
                        () =>
                            isViewCurrent() &&
                            contextCurrent(),
                        viewModel.ReportFileOperationNotice);
                    break;
                case FileOperationCommand.Refresh:
                    await RefreshFileOperationAsync(
                        viewModel,
                        context,
                        activation);
                    break;
                case FileOperationCommand.Download:
                    await DownloadFileOperationAsync(
                        viewModel,
                        context,
                        activation);
                    break;
                case FileOperationCommand.Permissions:
                    await ShowFilePropertiesAsync(
                        viewModel,
                        context,
                        activation);
                    break;
            }
        }
        catch (Exception exception)
        {
            viewModel.ReportUnexpected(exception);
        }
    }

    private async Task OpenFileOperationAsync(
        SshFileDockViewModel viewModel,
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!ReferenceEquals(_viewModel, viewModel) ||
            !activation.IsCurrent)
        {
            return;
        }

        if (!viewModel.IsFileOperationContextCurrent(context) ||
            !context.HasSingleItem ||
            context.Items[0].Kind != FileEntryKind.Directory)
        {
            viewModel.ReportFileOperationExpired();
            return;
        }

        await viewModel.Pane.OpenDirectoryAsync(context.Items[0]);
    }

    private async Task RefreshFileOperationAsync(
        SshFileDockViewModel viewModel,
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!ReferenceEquals(_viewModel, viewModel) ||
            !activation.IsCurrent)
        {
            return;
        }

        if (!viewModel.IsFileOperationContextCurrent(context))
        {
            viewModel.ReportFileOperationExpired();
            return;
        }

        try
        {
            await viewModel.Pane.ReloadAsync();
        }
        catch (Exception)
        {
            viewModel.ReportFileOperationNotice(
                SftpText.ReadDirectoryFailed,
                null);
        }
    }

    private async Task DownloadFileOperationAsync(
        SshFileDockViewModel viewModel,
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!viewModel.IsFileOperationContextCurrent(context))
        {
            viewModel.ReportFileOperationExpired();
            return;
        }

        try
        {
            var chooser = ChooseDownloadDirectory ?? ChooseFolderAsync;
            var directory = await chooser(TopLevel.GetTopLevel(this));
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            if (!activation.IsCurrent)
            {
                return;
            }

            if (!await viewModel.EnqueueFileOperationDownloadsAsync(
                    context,
                    directory,
                    () => activation.IsCurrent))
            {
                viewModel.ReportFileOperationExpired();
            }
        }
        catch (Exception)
        {
            viewModel.ReportDownloadFailure();
        }
    }

    private async Task ShowFilePropertiesAsync(
        SshFileDockViewModel viewModel,
        FileOperationContext context,
        ViewActivationToken activation)
    {
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!viewModel.IsFileOperationContextCurrent(context) ||
            !context.HasSingleItem)
        {
            viewModel.ReportFileOperationExpired();
            return;
        }

        var entry = await viewModel.ReloadFileOperationEntryAsync(
            context,
            context.Items[0],
            CancellationToken.None);
        if (!activation.IsCurrent)
        {
            return;
        }

        if (!viewModel.IsFileOperationContextCurrent(context))
        {
            viewModel.ReportFileOperationExpired();
            return;
        }

        if (entry is null)
        {
            viewModel.ReportFileOperationMissing();
            return;
        }

        await FilePropertiesDialog.ShowAsync(
            this,
            viewModel.Pane,
            context,
            activation,
            entry);
    }

    private void CloseFileOperationMenu()
    {
        _fileMenu.Close();
    }

    private void OnUploadMenuOpened(
        object? sender,
        RoutedEventArgs e)
    {
        UploadMenu.Items.Clear();
        if (_viewModel is not { CanUpload: true } viewModel)
        {
            return;
        }

        var context = viewModel.CaptureFileOperationContext();
        var activation = _activation.Capture();
        var canUpload =
            activation.IsCurrent &&
            viewModel.IsFileOperationContextCurrent(context);
        UploadMenu.Items.Add(UploadMenuEntry(
            UploadText.ChooseFiles,
            Arc.ArcIcons.FileText,
            () => _ = PickAndUploadAsync(
                viewModel,
                context,
                activation,
                UploadSourceKind.Files),
            canUpload));
        UploadMenu.Items.Add(UploadMenuEntry(
            UploadText.ChooseFolder,
            Arc.ArcIcons.FolderOpen,
            () => _ = PickAndUploadAsync(
                viewModel,
                context,
                activation,
                UploadSourceKind.Folders),
            canUpload));
    }

    private Arc.MenuEntry UploadMenuEntry(
        string header,
        Geometry icon,
        Action execute,
        bool isEnabled)
    {
        ArgumentNullException.ThrowIfNull(execute);
        var entry = new Arc.MenuEntry
        {
            Header = header,
            Icon = icon,
            IsEnabled = isEnabled,
        };
        if (isEnabled)
        {
            entry.Click += (_, _) => execute();
        }

        return entry;
    }

    private async Task PickAndUploadAsync(
        SshFileDockViewModel viewModel,
        FileOperationContext context,
        ViewActivationToken activation,
        UploadSourceKind kind)
    {
        if (!ReferenceEquals(_viewModel, viewModel) ||
            !activation.IsCurrent)
        {
            return;
        }

        if (!viewModel.IsFileOperationContextCurrent(context))
        {
            viewModel.ReportFileOperationExpired();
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
            viewModel.ReportUploadFailure();
            return;
        }

        if (!activation.IsCurrent ||
            !viewModel.IsFileOperationContextCurrent(context))
        {
            viewModel.ReportFileOperationExpired();
            return;
        }

        await UploadObservedAsync(
            viewModel,
            context,
            activation,
            selection);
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
        if (_viewModel is not { CanUpload: true } viewModel ||
            !CanAcceptUploadDrop(e.DataTransfer, e.DragEffects))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var context = viewModel.CaptureFileOperationContext();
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
            viewModel.ReportUploadFailure();
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        _ = UploadObservedAsync(
            viewModel,
            context,
            activation,
            selection);
    }

    private bool CanAcceptUploadDrop(
        IDataTransfer dataTransfer,
        DragDropEffects allowedEffects)
    {
        if (_disposed ||
            !_activation.Capture().IsCurrent ||
            _viewModel is not { CanUpload: true } ||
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

    private async Task UploadObservedAsync(
        SshFileDockViewModel viewModel,
        FileOperationContext context,
        ViewActivationToken activation,
        UploadSourceSelection selection)
    {
        if (selection.HasRejectedSources)
        {
            viewModel.ReportUploadInvalidSource();
            return;
        }

        if (selection.Paths.Count == 0)
        {
            return;
        }

        try
        {
            var result = await viewModel.EnqueueUploadsAsync(
                context,
                selection.Paths,
                () =>
                    ReferenceEquals(_viewModel, viewModel) &&
                    activation.IsCurrent &&
                    viewModel.IsFileOperationContextCurrent(context));
            if (result is null)
            {
                viewModel.ReportFileOperationExpired();
                return;
            }

            viewModel.ReportUploadResult(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException)
        {
            viewModel.ReportUploadInvalidSource();
        }
        catch (Exception)
        {
            viewModel.ReportUploadFailure();
        }
    }

    internal async Task DownloadSelectedAsync()
    {
        if (_viewModel is not { CanDownload: true } viewModel)
        {
            return;
        }

        var context = viewModel.CaptureFileOperationContext();
        if (!context.HasFileOrDirectoryItems)
        {
            return;
        }

        var activation = _activation.Capture();
        try
        {
            var chooser = ChooseDownloadDirectory ?? ChooseFolderAsync;
            var directory = await chooser(TopLevel.GetTopLevel(this));
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            if (!await viewModel.EnqueueFileOperationDownloadsAsync(
                    context,
                    directory,
                    () => activation.IsCurrent))
            {
                viewModel.ReportFileOperationExpired();
            }
        }
        catch (Exception)
        {
            viewModel.ReportDownloadFailure();
        }
    }

    private static async Task<string?> ChooseFolderAsync(TopLevel? topLevel)
    {
        var provider = topLevel?.StorageProvider;
        if (provider is null)
        {
            return null;
        }

        var folders = await provider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = TransferText.DownloadFolderTitle,
                AllowMultiple = false,
            });
        if (folders.Count == 0)
        {
            return null;
        }

        return folders[0].TryGetLocalPath()
            ?? throw new InvalidOperationException(
                "The selected folder has no local path.");
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception) when (_viewModel is { } viewModel)
        {
            viewModel.ReportUnexpected(exception);
        }
    }
}
