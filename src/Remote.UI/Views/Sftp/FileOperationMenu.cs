using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Remote.UI.Models.Sftp;
using Remote.UI.Models.Transfers;
using Remote.UI.ViewModels.Sftp;
using Remote.UI.Platform;
using Arc = TKCode.Arc;

namespace Remote.UI.Views.Sftp;

internal sealed record FileOperationMenuTarget(
    string Header,
    Action Invoke);

internal sealed record FileOperationMenuTransfer(
    bool IsEnabled,
    string Header,
    Action? Invoke = null,
    IReadOnlyList<FileOperationMenuTarget>? Targets = null,
    Geometry? Icon = null);

internal static class FileOperationMenu
{
    internal sealed class Attachment : IDisposable
    {
        private readonly Arc.Table _table;
        private readonly Func<SftpPaneViewModel?> _paneResolver;
        private readonly Action _prepare;
        private bool _pointerContext;
        private bool _disposed;

        internal Attachment(
            Arc.Table table,
            Arc.MenuSurface surface,
            Func<SftpPaneViewModel?> paneResolver,
            Action prepare)
        {
            _table = table ?? throw new ArgumentNullException(nameof(table));
            Surface = surface ?? throw new ArgumentNullException(nameof(surface));
            _paneResolver = paneResolver ??
                throw new ArgumentNullException(nameof(paneResolver));
            _prepare = prepare ??
                throw new ArgumentNullException(nameof(prepare));

            Surface.FocusReturnTarget = table;
            Arc.ContextMenu.SetMenu(table, Surface);
            table.AddHandler(
                InputElement.PointerPressedEvent,
                OnPointerPressed,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);
            table.AddHandler(
                InputElement.ContextRequestedEvent,
                OnContextRequested,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);
            Surface.Opened += OnOpened;
        }

        public Arc.MenuSurface Surface { get; }

        public void Close()
        {
            _pointerContext = false;
            Surface.Close(false);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Close();
            Surface.Opened -= OnOpened;
            _table.RemoveHandler(
                InputElement.PointerPressedEvent,
                OnPointerPressed);
            _table.RemoveHandler(
                InputElement.ContextRequestedEvent,
                OnContextRequested);
            Arc.ContextMenu.SetMenu(_table, null);
        }

        private void OnPointerPressed(
            object? sender,
            PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(_table).Properties.IsRightButtonPressed)
            {
                _pointerContext = false;
                return;
            }

            _pointerContext = true;
            ApplySource(e.Source, clearWhenMissing: true);
        }

        private void OnContextRequested(
            object? sender,
            ContextRequestedEventArgs e)
        {
            if (_pointerContext)
            {
                _pointerContext = false;
                return;
            }

            ApplySource(e.Source, clearWhenMissing: false);
        }

        private void OnOpened(
            object? sender,
            RoutedEventArgs e)
        {
            _pointerContext = false;
            _prepare();
        }

        private void ApplySource(
            object? source,
            bool clearWhenMissing)
        {
            if (_paneResolver() is not { } pane)
            {
                return;
            }

            var file = FindFileFromSource(source);
            if (file is not null)
            {
                pane.SelectFileForContextMenu(file);
            }
            else if (clearWhenMissing)
            {
                pane.ClearSelectionForContextMenu();
            }
        }

        private SftpFileItemViewModel? FindFileFromSource(object? source)
        {
            for (var current = source as StyledElement;
                 current is not null && !ReferenceEquals(current, _table);
                 current = current.Parent)
            {
                // Arc.TableRow is internal; its public Item is the row's source.
                if (current is Control row &&
                    row.GetType().FullName == "TKCode.Arc.TableRow" &&
                    FindRowItem(row)
                        is SftpFileItemViewModel rowFile)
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

        private static object? FindRowItem(Control row)
        {
            return row.GetType()
                .GetProperties()
                .FirstOrDefault(property =>
                    property.Name == "Item" &&
                    property.GetIndexParameters().Length == 0)
                ?.GetValue(row);
        }
    }

    public static Attachment Attach(
        Arc.Table table,
        Func<SftpPaneViewModel?> paneResolver,
        Action prepare)
    {
        return new Attachment(
            table,
            new Arc.MenuSurface(),
            paneResolver,
            prepare);
    }

    public static void Populate(
        Arc.MenuSurface surface,
        FileOperationContext context,
        FileOperationCapabilities capabilities,
        Action<FileOperationCommand> execute,
        FileOperationMenuTransfer? transfer = null,
        IReadOnlyList<FileOperationMenuTarget>? uploadTargets = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(execute);

        surface.Items.Clear();
        if (context.HasItems)
        {
            if (capabilities.CanEdit)
            {
                var editor = new Arc.MenuEntry { Header = SftpText.Edit, Icon = Arc.ArcIcons.Pencil };
                // Arc reserves submenu clicks for expansion. Keep the trailing arrow native.
                editor.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
                {
                    var point = e.GetPosition(editor);
                    if (e.InitialPressMouseButton == MouseButton.Left &&
                        new Rect(editor.Bounds.Size).Contains(point) && point.X < editor.Bounds.Width - 32)
                    {
                        e.Handled = true;
                        surface.Close(false);
                        execute(FileOperationCommand.Edit);
                    }
                }, RoutingStrategies.Tunnel, handledEventsToo: true);
                editor.Items.Add(Entry(SftpText.ProgramEditor, Arc.ArcIcons.Pencil, true,
                    () => execute(FileOperationCommand.Edit)));
                editor.Items.Add(Entry(SftpText.SystemEditor, Arc.ArcIcons.FolderOpen, true,
                    () => execute(FileOperationCommand.EditSystem)));
                if (SftpEditor.Default.EditorPath is { Length: > 0 } path)
                {
                    editor.Items.Add(Entry(Path.GetFileNameWithoutExtension(path), Arc.ArcIcons.Pencil, true,
                        () => execute(FileOperationCommand.EditExternal)));
                }
                editor.Items.Add(Entry(SftpText.ChooseEditor, Arc.ArcIcons.FolderOpen, true,
                    () => execute(FileOperationCommand.ChooseEditor)));
                editor.Items.Add(Entry(SftpText.ConfigureEditor, Arc.ArcIcons.Pencil, true,
                    () => execute(FileOperationCommand.ConfigureEditor)));
                surface.Items.Add(editor);
            }
            else
            {
                surface.Items.Add(Entry(SftpText.Open, Arc.ArcIcons.FolderOpen, capabilities.CanOpen,
                    () => execute(FileOperationCommand.Open)));
            }

            if (transfer is not null)
            {
                surface.Items.Add(TransferEntry(
                    capabilities.CanTransfer,
                    transfer));
            }

            surface.Items.Add(Entry(
                SftpText.Rename,
                Arc.ArcIcons.Pencil,
                capabilities.CanRename,
                () => execute(FileOperationCommand.Rename)));
            surface.Items.Add(Entry(
                SftpText.Permissions,
                Arc.ArcIcons.Lock,
                capabilities.CanShowPermissions,
                () => execute(FileOperationCommand.Permissions)));
            surface.Items.Add(Entry(
                SftpText.CopyPath,
                Arc.ArcIcons.Copy,
                capabilities.CanCopyPath,
                () => execute(FileOperationCommand.CopyPath)));
            surface.Items.Add(Entry(
                SftpText.Delete,
                Arc.ArcIcons.Trash2,
                capabilities.CanDelete,
                () => execute(FileOperationCommand.Delete),
                destructive: true));
            surface.Items.Add(new Arc.MenuEntrySeparator());
        }

        surface.Items.Add(Entry(
            SftpText.NewFolder,
            Arc.ArcIcons.FolderOpen,
            capabilities.CanCreateFolder,
            () => execute(FileOperationCommand.NewFolder)));
        surface.Items.Add(UploadEntry(
            capabilities.CanUpload,
            uploadTargets));
        surface.Items.Add(Entry(
            SftpText.Refresh,
            Arc.ArcIcons.RefreshCw,
            capabilities.CanRefresh,
            () => execute(FileOperationCommand.Refresh)));
    }

    private static Arc.MenuEntry TransferEntry(
        bool canTransfer,
        FileOperationMenuTransfer transfer)
    {
        var isEnabled = canTransfer && transfer.IsEnabled;
        var icon = transfer.Icon ?? Arc.ArcIcons.ArrowUpDown;
        if (transfer.Targets is not { Count: > 0 } targets)
        {
            return Entry(
                transfer.Header,
                icon,
                isEnabled && transfer.Invoke is not null,
                transfer.Invoke ?? (static () => { }));
        }

        var entry = new Arc.MenuEntry
        {
            Header = transfer.Header,
            Icon = icon,
            IsEnabled = isEnabled,
        };
        if (!isEnabled)
        {
            return entry;
        }

        foreach (var target in targets)
        {
            ArgumentNullException.ThrowIfNull(target);
            var child = new Arc.MenuEntry
            {
                Header = target.Header,
                Icon = Arc.ArcIcons.FolderOpen,
            };
            child.Click += (_, _) => target.Invoke();
            entry.Items.Add(child);
        }

        return entry;
    }

    private static Arc.MenuEntry UploadEntry(
        bool isEnabled,
        IReadOnlyList<FileOperationMenuTarget>? targets)
    {
        var entry = new Arc.MenuEntry
        {
            Header = SftpText.UploadMenu,
            Icon = Arc.ArcIcons.Upload,
            IsEnabled = isEnabled && targets is { Count: > 0 },
        };
        if (!entry.IsEnabled || targets is null)
        {
            return entry;
        }

        foreach (var target in targets)
        {
            ArgumentNullException.ThrowIfNull(target);
            var child = new Arc.MenuEntry
            {
                Header = target.Header,
                Icon = Arc.ArcIcons.FolderOpen,
            };
            child.Click += (_, _) => target.Invoke();
            entry.Items.Add(child);
        }

        return entry;
    }

    private static Arc.MenuEntry Entry(
        string header,
        Geometry icon,
        bool isEnabled,
        Action invoke,
        bool destructive = false)
    {
        var entry = new Arc.MenuEntry
        {
            Header = header,
            Icon = icon,
            IsEnabled = isEnabled,
            IsDestructive = destructive,
        };
        if (isEnabled)
        {
            entry.Click += OnEntryClick;
            entry.Tag = invoke;
        }

        return entry;
    }

    private static void OnEntryClick(
        object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Arc.MenuEntry { Tag: Action invoke })
        {
            invoke();
        }
    }
}
