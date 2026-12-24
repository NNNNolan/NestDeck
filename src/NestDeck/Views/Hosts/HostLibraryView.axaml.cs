using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Hosts;
using NestDeck.Models.Hosts;
using NestDeck.Resources;
using NestDeck.Styles;
using NestDeck.ViewModels.Hosts;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Primitives;

namespace NestDeck.Views.Hosts;

internal sealed partial class HostCardRow : ObservableObject
{
    public static HostCardRow PinnedHeader { get; } = new() { IsSectionHeader = true, IsPinnedHeader = true };

    public static HostCardRow OtherHostsHeader { get; } = new() { IsSectionHeader = true, IsOtherHostsHeader = true };

    [ObservableProperty] private bool _isSectionHeader;
    [ObservableProperty] private bool _isPinnedHeader;
    [ObservableProperty] private bool _isOtherHostsHeader;
    [ObservableProperty] private int _columns;
    [ObservableProperty] private HostCardViewModel? _first;
    [ObservableProperty] private HostCardViewModel? _second;
    [ObservableProperty] private HostCardViewModel? _third;

    public static void Update(ObservableCollection<HostCardRow> rows, IReadOnlyList<HostCardViewModel> cards, int columns)
    {
        if (cards.Count == 0)
        {
            rows.Clear();
            return;
        }

        var count = (cards.Count + columns - 1) / columns;
        while (rows.Count > count)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        for (var index = 0; index < count; index++)
        {
            var offset = index * columns;
            var row = index < rows.Count ? rows[index] : new HostCardRow();
            row.Columns = columns;
            row.First = cards[offset];
            row.Second = columns >= 2 && offset + 1 < cards.Count ? cards[offset + 1] : null;
            row.Third = columns >= 3 && offset + 2 < cards.Count ? cards[offset + 2] : null;
            if (index == rows.Count)
            {
                rows.Add(row);
            }
        }
    }
}

public partial class HostLibraryView : UserControl
{
    private int _columns;
    private readonly ObservableCollection<HostCardRow> _pinnedRows = [];
    private readonly ObservableCollection<HostCardRow> _otherRows = [];
    private readonly ObservableCollection<HostCardRow> _cardItems = [];
    private HostLibraryViewModel? _viewModel;
    private Combobox? _groupCombobox;
    private IDisposable? _surfaceBackground;
    private readonly SolidColorBrush _fieldBackground = new();
    private readonly SolidColorBrush _fieldBorder = new();
    private IDisposable? _surfaceBorder;
    private string _groupSearchDraft = string.Empty;
    private bool _groupSelectionMade;
    private bool _restoreSidebar;
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.OrdinalIgnoreCase);
    private HostGroupFilter? _dragSource;
    private Point _dragOrigin;
    private IPointer? _dragPointer;
    private readonly MenuSurface _groupContextMenu;
    private readonly MenuEntry _renameGroupMenuEntry;
    private readonly MenuEntry _deleteGroupMenuEntry;
    private string? _groupContextPath;
    private bool _loaded;
    private bool _visualCachesReleased;

    internal Func<TopLevel?, Task<string?>>? ChoosePrivateKeyFile { get; set; }

    internal void ReleaseVisualCaches()
    {
        CancelGroupDrag();
        _groupContextMenu.Close(false);
        _groupContextPath = null;
        OnHostGroupComboboxUnloaded(_groupCombobox, new RoutedEventArgs());
        CardScroll.Offset = default;
        _pinnedRows.Clear();
        _otherRows.Clear();
        _cardItems.Clear();
        GroupTree.SetCurrentValue(ItemsControl.ItemsSourceProperty, null);
        HostTable.SetCurrentValue(ItemsControl.ItemsSourceProperty, null);
        HostCardItems.SetCurrentValue(ItemsControl.ItemsSourceProperty, null);
        _visualCachesReleased = true;
    }

    internal void RestoreVisualCaches()
    {
        if (_viewModel is null)
        {
            return;
        }

        if (!_visualCachesReleased)
        {
            return;
        }

        _visualCachesReleased = false;
        HostTable.SetCurrentValue(ItemsControl.ItemsSourceProperty, _viewModel.TableHosts);
        HostCardItems.SetCurrentValue(ItemsControl.ItemsSourceProperty, _cardItems);
        UpdateRows();
        SyncGroupTree();
        SyncScopeSelection();
    }

    public HostLibraryView()
    {
        // Apply the sizing tokens before controls start observing dynamic resources.
        SetCompactSizing(Resources, 12);
        Resources[ButtonTokens.Key(ButtonTokenKind.InlinePaddingSM)] = new Thickness(10, 0);
        Resources[BadgeTokens.Key(BadgeTokenKind.PillHeightSM)] = 18d;
        Resources[BadgeTokens.Key(BadgeTokenKind.InlinePaddingSM)] = new Thickness(5, 0);
        Resources[TreeViewTokens.Key(TreeViewTokenKind.TreePadding)] = new Thickness(0);
        Resources[TreeViewTokens.Key(TreeViewTokenKind.RowRadius)] = 6d;
        Resources[TreeViewTokens.Key(TreeViewTokenKind.RowInlinePadding)] = 4d;
        Resources[TreeViewTokens.Key(TreeViewTokenKind.IndentWidth)] = 18d;
        Resources[SegmentedControlTokens.Key(SegmentedControlTokenKind.TrackInset)] = new Thickness(2);
        Resources[SegmentedControlTokens.Key(SegmentedControlTokenKind.SegmentInset)] = new Thickness(9, 0);
        Resources[SegmentedControlTokens.Key(SegmentedControlTokenKind.SegmentRadius)] = new CornerRadius(6);
        Resources[SegmentedControlTokens.Key(SegmentedControlTokenKind.SelectionRadius)] = new CornerRadius(6);
        Resources[SegmentedItemTokens.Key(SegmentedItemTokenKind.SegmentMinHeight)] = 24d;

        InitializeComponent();
        foreach (var protocol in HostLibraryViewModel.FilterProtocols)
        {
            ProtocolFilter.Items.Add(new SegmentedOption(protocol, HostCardViewModel.FormatProtocol(protocol)));
        }

        HostCardItems.ItemsSource = _cardItems;
        GroupTree.ChildrenSelector = item => ((HostGroupFilter)item).Children;
        _groupContextMenu = new MenuSurface { FocusReturnTarget = GroupTree };
        _renameGroupMenuEntry = new MenuEntry
        {
            Header = Strings.Get("RenameGroup"),
            Icon = ArcIcons.Pencil
        };
        _deleteGroupMenuEntry = new MenuEntry
        {
            Header = Strings.Get("DeleteGroup"),
            Icon = ArcIcons.Trash2,
            IsDestructive = true
        };
        _groupContextMenu.Items.Add(_renameGroupMenuEntry);
        _groupContextMenu.Items.Add(_deleteGroupMenuEntry);
        _groupContextMenu.Opened += (_, _) =>
        {
            _renameGroupMenuEntry.Header = Strings.Get("RenameGroup");
            _deleteGroupMenuEntry.Header = Strings.Get("DeleteGroup");
            var enabled = _groupContextPath is not null &&
                          _viewModel is { IsMutating: false, IsBusy: false };
            _renameGroupMenuEntry.IsEnabled = enabled;
            _deleteGroupMenuEntry.IsEnabled = enabled;
        };
        _renameGroupMenuEntry.Click += (_, _) =>
        {
            if (_groupContextPath is { } path)
            {
                _viewModel?.OpenRenameGroupCommand.Execute(path);
            }
        };
        _deleteGroupMenuEntry.Click += (_, _) =>
        {
            if (_groupContextPath is { } path)
            {
                _viewModel?.OpenDeleteGroupCommand.Execute(path);
            }
        };
        GroupTree.AddHandler(
            InputElement.ContextRequestedEvent,
            OnGroupContextRequested,
            RoutingStrategies.Tunnel);
        TKCode.Arc.ContextMenu.SetMenu(GroupTree, _groupContextMenu);
        GroupTree.AddHandler(PointerPressedEvent, OnGroupPressed, RoutingStrategies.Tunnel);
        GroupTree.AddHandler(PointerMovedEvent, OnGroupMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        GroupTree.AddHandler(PointerReleasedEvent, OnGroupReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        GroupTree.PointerCaptureLost += (_, _) => CancelGroupDrag();
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Escape && _dragPointer is not null)
            {
                CancelGroupDrag();
                args.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        GroupTree.ItemCollapsed += (_, args) => _collapsedGroups.Add(((HostGroupFilter)args.Item).Path);
        GroupTree.ItemExpanded += (_, args) => _collapsedGroups.Remove(((HostGroupFilter)args.Item).Path);
        HostPageSurface.SizeChanged += OnPageSizeChanged;
        LibraryContent.SizeChanged += (_, change) => HostInspector.IsVisible = change.NewSize.Width >= 836;
        HostCollection.SizeChanged += (_, change) =>
        {
            var columns = change.NewSize.Width switch { < 482 => 1, < 682 => 2, _ => 3 };
            if (_columns != columns)
            {
                _columns = columns;
                UpdateRows();
            }
        };
        HostTable.Resources[TableTokens.Key(TableTokenKind.CompactBreakpoint)] = 490d;
        HostTable.Resources[TableTokens.Key(TableTokenKind.HeaderHeight)] = 34d;
        HostTable.Resources[TableTokens.Key(TableTokenKind.RowHeight)] = 42d;
        HostCollection.AddHandler(PointerPressedEvent, OnHostPressed, RoutingStrategies.Tunnel);
        HostTable.Resources[TableTokens.Key(TableTokenKind.CellBlockPadding)] = 3d;
        HostTable.Resources[TableTokens.Key(TableTokenKind.CellInlinePadding)] = 11d;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private static void SetCompactSizing(IResourceDictionary resources, double radius)
    {
        resources[ArcDesignTokens.Key(ArcDesignTokenKind.ControlSizeSM)] = 28d;
        resources[ArcDesignTokens.Key(ArcDesignTokenKind.RadiusControl)] = new CornerRadius(7);
        resources[ArcDesignTokens.Key(ArcDesignTokenKind.RadiusPanel)] = new CornerRadius(radius);
        resources[FieldTokens.Key(FieldTokenKind.LabelMargin)] = new Thickness(0, 0, 0, 4);
    }

    private void OnThemeChanged(object? sender, EventArgs args)
    {
        var palette = Application.Current!.Resources;
        // Arc dialog content retains the brushes captured when it was opened.
        _fieldBackground.Color = ((ISolidColorBrush)palette["SurfaceSubtle"]!).Color;
        _fieldBorder.Color = ((ISolidColorBrush)palette["Line"]!).Color;
        ApplyFieldColors(HostSearch.Resources);
    }

    private void ApplyFieldColors(IResourceDictionary resources)
    {
        resources[ArcDesignTokens.Key(ArcDesignTokenKind.Surface)] = _fieldBackground;
        resources[ArcDesignTokens.Key(ArcDesignTokenKind.BorderStrong)] = _fieldBorder;
    }

    private void OnPageSizeChanged(object? sender, SizeChangedEventArgs change)
    {
        if (change.NewSize.Width <= 0 || _viewModel is null)
        {
            return;
        }

        var floating = change.NewSize.Width <= 815 - 46;
        if (floating == HostPageSurface.Classes.Contains("floating"))
        {
            return;
        }

        HostPageSurface.Classes.Set("floating", floating);
        if (floating)
        {
            _restoreSidebar = _viewModel.IsSidebarOpen;
            _viewModel.IsSidebarOpen = false;
        }
        else if (_restoreSidebar)
        {
            _viewModel.IsSidebarOpen = true;
        }
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        _loaded = true;
        Palette.ThemeChanged += OnThemeChanged;
        OnThemeChanged(null, EventArgs.Empty);
        _ = _viewModel?.InitializeAsync();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _loaded = false;
        Palette.ThemeChanged -= OnThemeChanged;
        OnHostGroupComboboxUnloaded(_groupCombobox, new RoutedEventArgs());
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.FocusSearchRequested -= OnFocusSearchRequested;
            _viewModel.PropertyChanged -= OnHostLibraryPropertyChanged;
        }

        _viewModel = DataContext as HostLibraryViewModel;
        _groupContextPath = null;
        UpdateRows();
        _collapsedGroups.Clear();
        SyncGroupTree();
        if (_viewModel is not null)
        {
            _viewModel.FocusSearchRequested += OnFocusSearchRequested;
            _viewModel.PropertyChanged += OnHostLibraryPropertyChanged;
            SyncScopeSelection();
            ResetGroupDraft();
            if (_loaded)
            {
                _ = _viewModel.InitializeAsync();
            }
        }
    }

    private void OnFocusSearchRequested(object? sender, EventArgs e)
    {
        HostSearch.Focus();
    }

    private async void OnChoosePrivateKeyFile(object? sender, RoutedEventArgs e)
    {
        await PickPrivateKeyFileAsync(sender as Control);
    }

    internal async Task PickPrivateKeyFileAsync(Control? source = null)
    {
        var editor = _viewModel?.Editor;
        if (editor is null || !editor.CanChoosePrivateKeyFile)
        {
            return;
        }

        var current = true;
        void OnEditorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(HostEditorViewModel.Protocol) or
                nameof(HostEditorViewModel.SshAuthenticationMethod) or
                nameof(HostEditorViewModel.IsOpen))
            {
                current = false;
            }
        }

        var anchor = source ?? this;
        var topLevel = TopLevel.GetTopLevel(anchor);
        bool IsCurrent() => current &&
            ReferenceEquals(_viewModel?.Editor, editor) &&
            editor.IsOpen && editor.ShowPrivateKeyReference &&
            ReferenceEquals(TopLevel.GetTopLevel(anchor), topLevel);

        editor.PropertyChanged += OnEditorChanged;
        editor.IsChoosingPrivateKeyFile = true;
        try
        {
            var path = ChoosePrivateKeyFile is { } choose
                ? await choose(topLevel)
                : await PickPrivateKeyFileAsync(topLevel);
            if (path is not null && IsCurrent())
            {
                editor.SetPrivateKeyFile(path);
            }
        }
        catch (Exception)
        {
            if (IsCurrent())
            {
                editor.ReportPrivateKeyPickerError();
            }
        }
        finally
        {
            editor.PropertyChanged -= OnEditorChanged;
            editor.IsChoosingPrivateKeyFile = false;
        }
    }

    private static async Task<string?> PickPrivateKeyFileAsync(TopLevel? topLevel)
    {
        var provider = topLevel?.StorageProvider;
        if (provider?.CanOpen != true)
        {
            throw new InvalidOperationException("The file picker is unavailable.");
        }

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.Get("PrivateKeyFilePickerTitle"),
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.All]
        });
        try
        {
            if (files.Count == 0)
            {
                return null;
            }

            if (files.Count != 1 || files[0].TryGetLocalPath() is not { } path)
            {
                throw new InvalidDataException("The selection is not a local private key file.");
            }

            return path;
        }
        finally
        {
            foreach (var file in files)
            {
                file.Dispose();
            }
        }
    }

    private void OnHostPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_viewModel is not { IsSelectionMode: false } library ||
            !args.GetCurrentPoint(HostCollection).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (TableHit.Find<HostCardViewModel>(args.Source, HostCollection) is { } card)
        {
            library.InspectedHost = card;
            if (args.ClickCount == 2 && args.Source is Visual source &&
                source is not TKCode.Arc.Button && source.FindAncestorOfType<TKCode.Arc.Button>() is null &&
                card.ConnectCommand.CanExecute(null))
            {
                args.Handled = true;
                card.ConnectCommand.Execute(null);
            }
        }
    }

    private async void OnCopyAddress(object? sender, RoutedEventArgs args)
    {
        if (sender is not Control { DataContext: HostCardViewModel card } || _viewModel is null)
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                ?? throw new InvalidOperationException(Strings.Get("HostCopyUnavailable"));
            await clipboard.SetTextAsync(card.Profile.Address);
        }
        catch (Exception exception)
        {
            _viewModel.ReportOperationError(exception);
        }
    }

    private void OnHostLibraryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_visualCachesReleased)
        {
            return;
        }

        if (e.PropertyName is nameof(HostLibraryViewModel.Hosts) or nameof(HostLibraryViewModel.IsTableView))
        {
            UpdateRows();
            HostTable.ItemsSource = _viewModel?.TableHosts;
        }
        if (e.PropertyName is nameof(HostLibraryViewModel.InspectedHost) or nameof(HostLibraryViewModel.IsTableView) or nameof(HostLibraryViewModel.Hosts))
        {
            HostTable.SelectedItems = _viewModel is { IsTableView: true, InspectedHost: { } selected } ? new[] { selected } : null;
        }
        else if (e.PropertyName == nameof(HostLibraryViewModel.Editor))
        {
            ResetGroupDraft();
        }
        else if (e.PropertyName == nameof(HostLibraryViewModel.GroupRoots))
        {
            SyncGroupTree();
        }
        else if (e.PropertyName == nameof(HostLibraryViewModel.SelectedGroup))
        {
            SyncScopeSelection();
        }
    }

    private void UpdateRows()
    {
        var cards = _viewModel is { IsTableView: false } && _columns > 0 ? _viewModel : null;
        CardScroll.Offset = default;
        HostCardRow.Update(_pinnedRows, cards?.PinnedHosts ?? [], _columns);
        HostCardRow.Update(_otherRows, cards?.OtherHosts ?? [], _columns);
        var index = 0;
        if (cards is null)
        {
            TrimCardItems(index);
            return;
        }

        if (cards.HasBothSections)
        {
            SetCardItem(index++, HostCardRow.PinnedHeader);
        }

        foreach (var row in _pinnedRows)
        {
            SetCardItem(index++, row);
        }

        if (cards.HasBothSections)
        {
            SetCardItem(index++, HostCardRow.OtherHostsHeader);
        }

        foreach (var row in _otherRows)
        {
            SetCardItem(index++, row);
        }

        TrimCardItems(index);
    }

    private void SetCardItem(int index, HostCardRow row)
    {
        if (index == _cardItems.Count)
        {
            _cardItems.Add(row);
        }
        else if (!ReferenceEquals(_cardItems[index], row))
        {
            _cardItems[index] = row;
        }
    }

    private void TrimCardItems(int count)
    {
        while (_cardItems.Count > count)
        {
            _cardItems.RemoveAt(_cardItems.Count - 1);
        }
    }

    private void SyncGroupTree()
    {
        CancelGroupDrag();
        GroupTree.CollapseAll();
        GroupTree.ItemsSource = _viewModel?.GroupRoots;
        GroupTree.ExpandAll();
        if (_viewModel is not null && _collapsedGroups.Count > 0)
        {
            _collapsedGroups.IntersectWith(_viewModel.Groups.Select(group => group.Path));
            foreach (var folder in _viewModel.Groups.Where(group => _collapsedGroups.Contains(group.Path)))
            {
                GroupTree.Collapse(folder);
            }
        }
    }

    private void OnGroupContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        var hasPoint = args.TryGetPosition(GroupTree, out var point);
        var group = FindGroupFromSource(args.Source) ??
                    (hasPoint ? GroupAt(point).Group : _viewModel?.SelectedGroup);
        if (group is not { Scope: HostScope.Group } ||
            _viewModel is not { IsMutating: false, IsBusy: false })
        {
            _groupContextPath = null;
            args.Handled = true;
            return;
        }

        _groupContextPath = group.Path;
    }

    private HostGroupFilter? FindGroupFromSource(object? source)
    {
        for (var current = source as StyledElement;
             current is not null && !ReferenceEquals(current, GroupTree);
             current = current.Parent)
        {
            if (current.DataContext is HostGroupFilter { Scope: HostScope.Group } group)
            {
                return group;
            }
        }

        return null;
    }

    private (HostGroupFilter? Group, bool After, double Edge) GroupAt(Point position)
    {
        if (!new Rect(GroupTree.Bounds.Size).Contains(position))
        {
            return default;
        }

        foreach (var row in GroupTree.GetVisualDescendants().OfType<Grid>())
        {
            if (!row.Classes.Contains("scopeRow") || row.DataContext is not HostGroupFilter group ||
                !row.IsEffectivelyVisible || row.TranslatePoint(new Rect(row.Bounds.Size).Center, GroupTree) is not { } center)
            {
                continue;
            }

            var half = GroupTree.RowHeight / 2;
            if (Math.Abs(position.Y - center.Y) <= half)
            {
                var after = position.Y >= center.Y;
                return (group, after, center.Y + (after ? half : -half));
            }
        }

        return default;
    }

    private void OnGroupPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.Pointer.Type != PointerType.Mouse || !args.GetCurrentPoint(GroupTree).Properties.IsLeftButtonPressed ||
            _viewModel is not { IsBusy: false, IsMutating: false })
        {
            return;
        }

        _dragOrigin = args.GetPosition(GroupTree);
        _dragSource = GroupAt(_dragOrigin).Group;
    }

    private void OnGroupMoved(object? sender, PointerEventArgs args)
    {
        if (_dragSource is not { } source)
        {
            return;
        }

        if (!args.GetCurrentPoint(GroupTree).Properties.IsLeftButtonPressed)
        {
            CancelGroupDrag();
            return;
        }

        var position = args.GetPosition(GroupTree);
        if (_dragPointer is null)
        {
            if (Math.Abs(position.Y - _dragOrigin.Y) < 5)
            {
                return;
            }

            args.Pointer.Capture(GroupTree);
            _dragPointer = args.Pointer;
        }

        var (target, _, edge) = GroupAt(position);
        GroupDropLine.IsVisible = target is not null && target != source && HostProfileRules.ParentGroup(source.Path)
            .Equals(HostProfileRules.ParentGroup(target.Path), StringComparison.OrdinalIgnoreCase);
        GroupDropLine.RenderTransform = new TranslateTransform(0, edge - 1);
        args.Handled = true;
    }

    private async void OnGroupReleased(object? sender, PointerReleasedEventArgs args)
    {
        var source = _dragSource;
        var (target, after, _) = GroupAt(args.GetPosition(GroupTree));
        var dragging = _dragPointer == args.Pointer;
        CancelGroupDrag();
        if (!dragging)
        {
            return;
        }

        args.Handled = true;
        if (source is not null && target is not null && _viewModel is { } library)
        {
            await library.ReorderGroupAsync(source, target, after);
        }
    }

    private void CancelGroupDrag()
    {
        var pointer = _dragPointer;
        _dragSource = null;
        _dragPointer = null;
        GroupDropLine.IsVisible = false;
        if (pointer?.Captured == GroupTree)
        {
            pointer.Capture(null);
        }
    }

    private void SyncScopeSelection()
    {
        var selected = _viewModel?.SelectedGroup;
        if (selected?.Scope == HostScope.Group)
        {
            foreach (var parent in _viewModel!.Groups.Where(group => group.Scope == HostScope.Group &&
                         selected.Path.StartsWith(group.Path + "/", StringComparison.OrdinalIgnoreCase)))
            {
                GroupTree.Expand(parent);
            }
        }

        ScopeTree.SelectedItem = selected?.Scope is HostScope.All or HostScope.Pinned or HostScope.Recent ? selected : null;
        GroupTree.SelectedItem = selected?.Scope == HostScope.Group ? selected : null;
        TagTree.SelectedItem = selected?.Scope == HostScope.Tag ? selected : null;
    }

    private void OnScopeChanged(object? sender, TreeViewSelectionChangedEventArgs args)
    {
        if (_viewModel is { } library && args.NewItem is HostGroupFilter selected && selected != library.SelectedGroup)
        {
            library.SelectScope(selected);
            if (HostPageSurface.Classes.Contains("floating"))
            {
                library.IsSidebarOpen = false;
            }
        }
    }

    private void OnHostGroupComboboxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not Combobox combobox)
        {
            return;
        }

        if (e.Property.Name == nameof(Combobox.SearchText))
        {
            if (!combobox.IsOpen)
            {
                return;
            }

            var text = combobox.SearchText?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                _groupSearchDraft = string.Empty;
                return;
            }

            _groupSearchDraft = text;

            var selected = combobox.SelectedItem as HostGroupChoice;
            if (selected is null ||
                (!string.Equals(text, selected.Path, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(text, selected.Label, StringComparison.OrdinalIgnoreCase)))
            {
                _groupSelectionMade = false;
            }

            return;
        }

        if (e.Property.Name == nameof(Combobox.IsOpen))
        {
            if (combobox.IsOpen)
            {
                ResetGroupDraft();
            }
            else
            {
                CommitGroupDraft();
            }

            return;
        }

        if (e.Property.Name == nameof(SelectingItemsControl.SelectedItem) &&
            e.NewValue is HostGroupChoice)
        {
            _groupSelectionMade = true;
            _groupSearchDraft = string.Empty;
        }
    }

    private void CommitGroupDraft()
    {
        var draft = _groupSearchDraft;
        var selectionMade = _groupSelectionMade;
        ResetGroupDraft();
        if (!selectionMade &&
            draft.Length > 0 &&
            _viewModel?.Editor is { IsOpen: true } editor)
        {
            editor.SetGroupPath(draft);
        }
    }

    private void ResetGroupDraft()
    {
        _groupSearchDraft = string.Empty;
        _groupSelectionMade = false;
    }

    private async void OnHostEditorOpened(object? sender, EventArgs e)
    {
        RestoreEditorSurface();
        var passwordLoad = _viewModel?.Editor?.LoadStoredLoginPasswordAsync();
        var surface = HostEditorDialog.Surface;
        if (surface is null)
        {
            if (passwordLoad is not null)
            {
                await passwordLoad;
            }

            return;
        }

        var palette = Application.Current!.Resources;
        SetCompactSizing(surface.Resources, 14);
        surface.CornerRadius = new CornerRadius(14);
        surface.Resources[FieldTokens.Key(FieldTokenKind.LabelLineHeight)] = 16d;
        surface.Resources[FieldTokens.Key(FieldTokenKind.LabelLineHeightSM)] = 16d;
        surface.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.Space2)] = 4d;
        surface.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.TypeSM)] = palette["HostEndpointSize"];
        ApplyFieldColors(surface.Resources);
        surface.Resources[DialogSurfaceTokens.Key(DialogSurfaceTokenKind.CloseButtonBackground)] = Brushes.Transparent;
        surface.Resources[DialogSurfaceTokens.Key(DialogSurfaceTokenKind.CloseButtonSize)] = 24d;
        surface.Resources[DialogSurfaceTokens.Key(DialogSurfaceTokenKind.PanelWidthMD)] = 680d;
        surface.Resources[DialogSurfaceTokens.Key(
            DialogSurfaceTokenKind.HeaderPadding)] = new Thickness(20, 10);
        surface.Resources[DialogSurfaceTokens.Key(
            DialogSurfaceTokenKind.BodyPadding)] =
            new Thickness(20, 6, 20, 0);
        surface.Resources[DialogSurfaceTokens.Key(
            DialogSurfaceTokenKind.ActionsMargin)] =
            new Thickness(20, 20, 20, 18);

        _surfaceBackground = surface.Bind(
            TemplatedControl.BackgroundProperty,
            new DynamicResourceExtension("Surface"));
        _surfaceBorder = surface.Bind(
            TemplatedControl.BorderBrushProperty,
            new DynamicResourceExtension("Line"));

        if (passwordLoad is not null)
        {
            await passwordLoad;
        }
    }

    private void OnHostProtocolLoaded(object? sender, RoutedEventArgs args)
    {
        if (sender is SegmentedControl { SelectedItem: SegmentedItem item } &&
            !HostEditorForm.IsKeyboardFocusWithin)
        {
            item.Focus();
        }
    }

    private void OnHostGroupComboboxLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Combobox combobox)
        {
            return;
        }

        OnHostGroupComboboxUnloaded(null, new RoutedEventArgs());
        _groupCombobox = combobox;
        _groupCombobox.PropertyChanged += OnHostGroupComboboxPropertyChanged;
    }

    private void OnHostGroupComboboxUnloaded(object? sender, RoutedEventArgs e)
    {
        if (_groupCombobox is null)
        {
            return;
        }

        _groupCombobox.PropertyChanged -= OnHostGroupComboboxPropertyChanged;
        _groupCombobox = null;
        ResetGroupDraft();
    }

    private void OnHostEditorClosing(object? sender, OverlayClosingEventArgs e)
    {
        var editor = _viewModel?.Editor;
        if (e.Reason != DismissReason.Programmatic &&
            editor is not null &&
            (editor.IsSaving || editor.IsReloading))
        {
            e.Cancel = true;
        }
    }

    private void OnHostEditorClosed(object? sender, OverlayClosedEventArgs e)
    {
        RestoreEditorSurface();
        ResetGroupDraft();
    }

    private void RestoreEditorSurface()
    {
        _surfaceBackground?.Dispose();
        _surfaceBackground = null;
        _surfaceBorder?.Dispose();
        _surfaceBorder = null;
    }
}
