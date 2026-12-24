using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Mobile.Platform;
using NestDeck.Mobile.Services;
using TKCode.Terminal.Core;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class SshWorkspaceViewModel : ObservableObject, IAsyncDisposable
{
    private readonly MobileSshSession _session;
    private readonly MobilePreferencesService _preferences;
    private readonly IMobilePlatform _platform;
    private readonly List<string> _recentCommands = [];
    private InputEncoder? _inputEncoder;
    private FrameSnapshot? _pendingFrame;
    private int _frameScheduled;
    private string _remotePath = "/";
    private string _localPath = string.Empty;
    private bool _sftpUnavailable;
    private int _terminalColumns;
    private int _terminalRows;
    private int _disposed;

    public SshWorkspaceViewModel(
        MobileSshSession session,
        MobilePreferencesService preferences,
        IMobilePlatform platform)
    {
        _session = session;
        _preferences = preferences;
        _platform = platform;
        _localPath = Path.Combine(platform.AppDataDirectory, "downloads");
        Directory.CreateDirectory(_localPath);
        _statusText = session.StatusText;
        _detailText = session.DetailText;
        _showKeyboardToolbar = preferences.Current.ShowKeyboardToolbar;
        _terminalFontSize = preferences.Current.TerminalFontSize;
        session.Changed += OnSessionChanged;
        session.FrameUpdated += OnFrameUpdated;
    }

    public HostProfile Host => _session.Host;

    public string HostName => Host.Name;

    public string ProtocolLabel => "SSH";

    public string Endpoint => HostProfileRules.FormatEndpoint(Host);

    public ObservableCollection<FileListItem> Files { get; } = [];

    public ObservableCollection<TransferItem> Transfers { get; } = [];

    public Action? CloseRequested { get; set; }

    public Action? BackRequested { get; set; }

    public Action? OpenAiRequested { get; set; }

    [ObservableProperty]
    private FrameSnapshot? _terminalSnapshot;

    [ObservableProperty]
    private bool _hasTerminalSelection;

    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private string _detailText;

    [ObservableProperty]
    private string _errorText = string.Empty;

    partial void OnErrorTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
    }

    [ObservableProperty]
    private int _surfaceIndex;

    partial void OnSurfaceIndexChanged(int value)
    {
        DismissCompletion();
        OnPropertyChanged(nameof(IsTerminalSurface));
        OnPropertyChanged(nameof(IsFileSurface));
    }

    public bool IsTerminalSurface => SurfaceIndex == 0;

    public bool IsFileSurface => SurfaceIndex == 1;

    [ObservableProperty]
    private string _commandDraft = string.Empty;

    partial void OnCommandDraftChanged(string value)
    {
        ScheduleCompletion(value, direct: false);
    }

    [ObservableProperty]
    private string _armedModifier = string.Empty;

    partial void OnArmedModifierChanged(string value)
    {
        OnPropertyChanged(nameof(IsCtrlArmed));
        OnPropertyChanged(nameof(IsAltArmed));
    }

    public bool IsCtrlArmed => ArmedModifier == "CTRL";

    public bool IsAltArmed => ArmedModifier == "ALT";

    public bool CanSend => _session.IsConnected && !IsSending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    private bool _isSending;

    [ObservableProperty]
    private bool _showKeyboardToolbar;

    public double TerminalFontSize => _terminalFontSize;

    private double _terminalFontSize;

    [ObservableProperty]
    private int _fileSourceIndex;

    partial void OnFileSourceIndexChanged(int value)
    {
        CurrentPath = value == 0 ? _remotePath : _localPath;
        _ = LoadFilesAsync();
    }

    [ObservableProperty]
    private string _currentPath = "/";

    [ObservableProperty]
    private bool _isLoadingFiles;

    [ObservableProperty]
    private string _fileErrorText = string.Empty;

    partial void OnFileErrorTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasFileError));
    }

    [ObservableProperty]
    private FileListItem? _selectedFile;

    [ObservableProperty]
    private bool _isTransferListOpen;

    [ObservableProperty]
    private TransferItem? _activeTransfer;

    [ObservableProperty]
    private string _newFolderName = string.Empty;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool HasFileError => !string.IsNullOrWhiteSpace(FileErrorText);

    public bool IsEmptyFiles => Files.Count == 0;

    public bool HasSelectedFile => SelectedFile is not null;

    public bool HasActiveTransfer => ActiveTransfer is not null;

    public bool HasTransfers => Transfers.Count > 0;

    public string FileSourceLabel => FileSourceIndex == 0 ? "远程" : "本机";

    public string ParentPathLabel => FileSourceIndex == 0 ? "远程目录" : "本机目录";

    public string TransferButtonLabel => Transfers.Count > 0 ? $"传输列表 {Transfers.Count}" : "传输列表";

    public async Task ConnectAsync(bool openFiles)
    {
        ErrorText = string.Empty;
        try
        {
            var columns = _terminalColumns > 0 ? _terminalColumns : 80;
            var rows = _terminalRows > 0 ? _terminalRows : 24;
            await _session.ConnectAsync(columns, rows, CancellationToken.None).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                RefreshConnectionState();
                if (_preferences.Current.KeepAwake)
                {
                    await _platform.SetKeepAwakeAsync(true);
                }

                if (openFiles)
                {
                    await SwitchSurfaceAsync(1);
                }
            });
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ErrorText = exception.Message;
                RefreshConnectionState();
            });
        }
    }

    public async Task SwitchSurfaceAsync(int index)
    {
        if (index is < 0 or > 1)
        {
            return;
        }

        if (SurfaceIndex != index)
        {
            SurfaceIndex = index;
        }

        if (index == 1)
        {
            await EnsureSftpAndLoadAsync();
        }
    }

    public async ValueTask SendTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (ArmedModifier == "CTRL" && text.Length == 1)
        {
            text = ((char)(char.ToUpperInvariant(text[0]) & 0x1F)).ToString();
            ArmedModifier = string.Empty;
        }
        else if (ArmedModifier == "ALT")
        {
            text = "\u001b" + text;
            ArmedModifier = string.Empty;
        }

        DismissCompletion();
        try
        {
            await _session.SendTextAsync(text);
            ErrorText = string.Empty;
        }
        catch (Exception exception)
        {
            await ShowSendErrorAsync(exception).ConfigureAwait(false);
        }
    }

    public async Task SendCommandDraftAsync()
    {
        if (IsSending)
        {
            return;
        }

        var command = CommandDraft ?? string.Empty;
        DismissCompletion();
        IsSending = true;
        try
        {
            await _session.SendTextAsync(command + "\r");
            ErrorText = string.Empty;
            RememberCommand(command);
            if (CommandDraft == command)
            {
                CommandDraft = string.Empty;
            }
        }
        catch (Exception exception)
        {
            await ShowSendErrorAsync(exception);
        }
        finally
        {
            IsSending = false;
        }
    }

    public async ValueTask SendKeyInputAsync(KeyInput input)
    {
        if (input.Action != KeyAction.Press && input.Action != KeyAction.Repeat)
        {
            return;
        }

        var modes = InputModes.Defaults;
        _session.TryReadInputModes(out modes);
        _inputEncoder ??= new InputEncoder();
        _inputEncoder.Apply(in modes);
        var mods = input.Mods;
        if (ArmedModifier == "CTRL")
        {
            mods |= KeyMods.Ctrl;
        }
        else if (ArmedModifier == "ALT")
        {
            mods |= KeyMods.Alt;
        }

        Span<byte> destination = stackalloc byte[128];
        var length = _inputEncoder.EncodeKey(input with { Mods = mods }, destination);
        if (length > 0)
        {
            DismissCompletion();
            ArmedModifier = string.Empty;
            try
            {
                await _session.SendBytesAsync(destination[..length].ToArray()).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await ShowSendErrorAsync(exception).ConfigureAwait(false);
            }
        }
    }

    public void RequestClose()
    {
        CloseRequested?.Invoke();
    }

    public void RequestBack()
    {
        BackRequested?.Invoke();
    }

    public void RequestOpenAi()
    {
        OpenAiRequested?.Invoke();
    }

    public async Task SendKeyAsync(string key)
    {
        if (key == "TAB" && HasCompletion)
        {
            await ApplyCompletionAsync();
            return;
        }

        if (key == "ESC" && HasCompletion)
        {
            DismissCompletion();
            return;
        }

        if (key is "CTRL" or "ALT")
        {
            ArmedModifier = ArmedModifier == key ? string.Empty : key;
            return;
        }

        var data = key switch
        {
            "ESC" => "\u001b",
            "TAB" => "\t",
            "^C" => "\u0003",
            "^D" => "\u0004",
            "LEFT" => "\u001b[D",
            "UP" => "\u001b[A",
            "DOWN" => "\u001b[B",
            "RIGHT" => "\u001b[C",
            _ => string.Empty,
        };
        if (data.Length == 0)
        {
            return;
        }

        ArmedModifier = string.Empty;
        await SendTextAsync(data);
    }

    public void ScrollTerminal(bool up)
    {
        ScrollTerminalLines(up ? -3 : 3);
    }

    public void ScrollTerminalLines(int lines)
    {
        if (lines != 0)
        {
            _session.ScrollTerminal(ViewportScroll.Lines(lines));
        }
    }

    public void ResizeTerminal(int columns, int rows)
    {
        columns = Math.Clamp(columns, 20, 500);
        rows = Math.Clamp(rows, 4, 200);
        if (columns == _terminalColumns && rows == _terminalRows)
        {
            return;
        }

        _terminalColumns = columns;
        _terminalRows = rows;
        _session.Resize(columns, rows);
    }

    public void SelectWordAt(ViewportPoint point)
    {
        _session.SelectWord(point);
    }

    public void SelectRange(ViewportPoint start, ViewportPoint end)
    {
        _session.SelectRange(start, end);
    }

    public void ClearSelection()
    {
        _session.ClearSelection();
    }

    public async Task CopySelectionAsync()
    {
        try
        {
            if (_session.GetSelectionText() is not { Length: > 0 } text)
            {
                return;
            }

            await _platform.SetClipboardTextAsync(text, CancellationToken.None).ConfigureAwait(true);
            ErrorText = string.Empty;
            PerformHaptic();
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task PasteClipboardAsync()
    {
        try
        {
            var text = await _platform.GetClipboardTextAsync(CancellationToken.None).ConfigureAwait(true);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var outcome = _session.EncodePaste(text, out var encoded);
            if (outcome == PasteOutcome.RequiresConfirmation)
            {
                var confirmed = await MobileHost
                    .ConfirmAsync("粘贴到终端", "剪贴板内容包含换行或制表符")
                    .ConfigureAwait(true);
                if (!confirmed)
                {
                    return;
                }

                outcome = _session.EncodePaste(text, out encoded, confirmed: true);
            }

            if (outcome != PasteOutcome.Written)
            {
                ErrorText = "剪贴板内容无法粘贴";
                return;
            }

            DismissCompletion();
            _session.ClearSelection();
            await _session.SendBytesAsync(encoded, CancellationToken.None).ConfigureAwait(true);
            ErrorText = string.Empty;
        }
        catch (Exception exception)
        {
            ErrorText = exception.Message;
        }
    }

    public async Task ToggleTransferListAsync()
    {
        IsTransferListOpen = !IsTransferListOpen;
    }

    public void CloseTransferList()
    {
        IsTransferListOpen = false;
    }

    public void SelectFile(FileListItem item)
    {
        SelectedFile = item;
        OnPropertyChanged(nameof(HasSelectedFile));
    }

    public async Task OpenFileAsync(FileListItem item)
    {
        if (!item.IsDirectory)
        {
            SelectFile(item);
            return;
        }

        if (FileSourceIndex == 0)
        {
            _remotePath = item.Entry.Path;
        }
        else
        {
            _localPath = item.Entry.Path;
        }

        CurrentPath = item.Entry.Path;
        await LoadFilesAsync();
    }

    public async Task GoUpAsync()
    {
        if (FileSourceIndex == 0)
        {
            if (string.IsNullOrEmpty(_remotePath) || _remotePath == "/")
            {
                return;
            }

            var index = _remotePath.TrimEnd('/').LastIndexOf('/');
            _remotePath = index <= 0 ? "/" : _remotePath[..index];
            CurrentPath = _remotePath;
        }
        else
        {
            var parent = Directory.GetParent(_localPath);
            if (parent is null)
            {
                return;
            }

            _localPath = parent.FullName;
            CurrentPath = _localPath;
        }

        await LoadFilesAsync();
    }

    public async Task RefreshFilesAsync()
    {
        await LoadFilesAsync();
    }

    public async Task UploadAsync(
        Stream source,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        await EnsureSftpAsync().ConfigureAwait(true);
        if (_session.Sftp is not { } sftp)
        {
            return;
        }

        if (sftp is not IFileStorage storage)
        {
            FileErrorText = "服务器不支持文件写入";
            return;
        }

        TransferItem? transfer = null;
        try
        {
            var target = await MakeUniqueRemotePathAsync(
                    sftp,
                    _remotePath,
                    fileName,
                    cancellationToken)
                .ConfigureAwait(true);
            var length = source.CanSeek ? source.Length - source.Position : 0;
            transfer = new TransferItem(Path.GetFileName(target), isUpload: true, length)
            {
                Status = "传输中",
            };
            AddTransfer(transfer);
            await using var destination = await storage
                .CreateNewAsync(target, cancellationToken)
                .ConfigureAwait(true);
            await CopyWithProgressAsync(
                    source,
                    destination,
                    transfer,
                    cancellationToken)
                .ConfigureAwait(true);
            transfer.Status = "已完成";
            transfer.Speed = string.Empty;
            await LoadFilesAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            if (transfer is not null)
            {
                transfer.Status = "失败";
                transfer.Speed = string.Empty;
            }

            FileErrorText = exception.Message;
        }
    }

    public async Task DownloadAsync(
        FileListItem item,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        await EnsureSftpAsync().ConfigureAwait(true);
        if (_session.Sftp is not IFileStorage storage)
        {
            return;
        }

        TransferItem? transfer = null;
        try
        {
            transfer = new TransferItem(item.Name, isUpload: false, item.Entry.Size)
            {
                Status = "传输中",
            };
            AddTransfer(transfer);
            await using var source = await storage
                .OpenReadAsync(item.Entry.Path, cancellationToken)
                .ConfigureAwait(true);
            await CopyWithProgressAsync(
                    source,
                    destination,
                    transfer,
                    cancellationToken)
                .ConfigureAwait(true);
            await destination.FlushAsync(cancellationToken).ConfigureAwait(true);
            transfer.Status = "已完成";
            transfer.Speed = string.Empty;
        }
        catch (Exception exception)
        {
            if (transfer is not null)
            {
                transfer.Status = "失败";
                transfer.Speed = string.Empty;
            }

            FileErrorText = exception.Message;
        }
    }

    public async Task UploadLocalSelectedAsync()
    {
        if (SelectedFile is not { IsDirectory: false } item)
        {
            return;
        }

        await using var source = File.OpenRead(item.Entry.Path);
        await UploadAsync(source, item.Name);
    }

    public async Task DeleteSelectedAsync()
    {
        if (SelectedFile is not { } item)
        {
            return;
        }

        var confirmed = await MobileHost
            .ConfirmAsync("删除文件", $"将删除 {item.Name}")
            .ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        try
        {
            if (FileSourceIndex == 0)
            {
                await EnsureSftpAsync().ConfigureAwait(true);
                if (_session.Sftp is not IFileDirectoryStorage storage)
                {
                    FileErrorText = "服务器不支持删除";
                    return;
                }

                if (item.IsDirectory)
                {
                    await storage
                        .DeleteDirectoryAsync(item.Entry.Path, CancellationToken.None)
                        .ConfigureAwait(true);
                }
                else
                {
                    await storage
                        .DeleteFileAsync(item.Entry.Path, CancellationToken.None)
                        .ConfigureAwait(true);
                }
            }
            else if (item.IsDirectory)
            {
                Directory.Delete(item.Entry.Path);
            }
            else
            {
                File.Delete(item.Entry.Path);
            }

            SelectedFile = null;
            OnPropertyChanged(nameof(HasSelectedFile));
            await LoadFilesAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            FileErrorText = exception.Message;
        }
    }

    public async Task CreateFolderAsync()
    {
        var name = NewFolderName.Trim();
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\'))
        {
            return;
        }

        try
        {
            if (FileSourceIndex == 0)
            {
                await EnsureSftpAsync().ConfigureAwait(true);
                if (_session.Sftp is not IFileStorage storage)
                {
                    FileErrorText = "服务器不支持创建目录";
                    return;
                }

                var path = _remotePath.TrimEnd('/') + "/" + name;
                await storage.EnsureDirectoryAsync(path, CancellationToken.None).ConfigureAwait(true);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(_localPath, name));
            }

            NewFolderName = string.Empty;
            await LoadFilesAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            FileErrorText = exception.Message;
        }
    }

    public async Task OnHiddenAsync()
    {
        if (_preferences.Current.KeepAwake)
        {
            await _platform.SetKeepAwakeAsync(false);
        }
    }

    public void PerformHaptic()
    {
        if (_preferences.Current.Haptics)
        {
            _platform.PerformHaptic();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DismissCompletion();
        _inputEncoder?.Dispose();
        _session.Changed -= OnSessionChanged;
        _session.FrameUpdated -= OnFrameUpdated;
        await _session.DisposeAsync().ConfigureAwait(false);
        await _platform.SetKeepAwakeAsync(false).ConfigureAwait(false);
    }

    private async Task EnsureSftpAndLoadAsync()
    {
        if (!_sftpUnavailable)
        {
            await EnsureSftpAsync().ConfigureAwait(false);
        }

        await LoadFilesAsync().ConfigureAwait(false);
    }

    private async Task EnsureSftpAsync()
    {
        if (_session.Sftp is not null)
        {
            if (string.IsNullOrEmpty(_remotePath) || _remotePath == "/")
            {
                _remotePath = _session.Sftp.WorkingDirectory;
            }

            return;
        }

        FileErrorText = string.Empty;
        try
        {
            var sftp = await _session.OpenSftpAsync(CancellationToken.None).ConfigureAwait(true);
            _sftpUnavailable = false;
            if (string.IsNullOrEmpty(_remotePath) || _remotePath == "/")
            {
                _remotePath = sftp.WorkingDirectory;
            }

            if (FileSourceIndex == 0)
            {
                CurrentPath = _remotePath;
            }
        }
        catch (Exception exception)
        {
            _sftpUnavailable = true;
            FileErrorText = exception.Message;
        }
    }

    private async Task LoadFilesAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        IsLoadingFiles = true;
        FileErrorText = string.Empty;
        try
        {
            IReadOnlyList<FileEntry> entries;
            if (FileSourceIndex == 0)
            {
                if (_session.Sftp is null)
                {
                    await EnsureSftpAsync().ConfigureAwait(true);
                }

                if (_session.Sftp is null)
                {
                    entries = [];
                }
                else
                {
                    entries = await _session.Sftp
                        .ListAsync(_remotePath, CancellationToken.None)
                        .ConfigureAwait(true);
                }
            }
            else
            {
                Directory.CreateDirectory(_localPath);
                entries = new DirectoryInfo(_localPath)
                    .EnumerateFileSystemInfos()
                    .Select(ToFileEntry)
                    .ToArray();
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Files.Clear();
                foreach (var entry in entries
                             .OrderByDescending(entry => entry.Kind == FileEntryKind.Directory)
                             .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
                {
                    Files.Add(new FileListItem(entry));
                }

                SelectedFile = null;
                OnPropertyChanged(nameof(HasSelectedFile));
                OnPropertyChanged(nameof(IsEmptyFiles));
                CurrentPath = FileSourceIndex == 0 ? _remotePath : _localPath;
            });
        }
        catch (Exception exception)
        {
            FileErrorText = exception.Message;
        }
        finally
        {
            IsLoadingFiles = false;
        }
    }

    private async Task<string> MakeUniqueRemotePathAsync(
        ISftpDirectorySession sfpt,
        string directory,
        string fileName,
        CancellationToken cancellationToken)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "file";
        }

        var candidate = directory.TrimEnd('/') + "/" + safeName;
        if (await ExistsAsync(sfpt, candidate, cancellationToken).ConfigureAwait(false) is false)
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var extension = Path.GetExtension(safeName);
        for (var index = 1; index < 10_000; index++)
        {
            candidate = directory.TrimEnd('/') + $"/{stem} ({index}){extension}";
            if (!await ExistsAsync(sfpt, candidate, cancellationToken).ConfigureAwait(false))
            {
                return candidate;
            }
        }

        throw new RemoteFileException(
            RemoteFileError.Conflict,
            "无法生成不重复的文件名");
    }

    private static async ValueTask<bool> ExistsAsync(
        ISftpDirectorySession sftp,
        string path,
        CancellationToken cancellationToken)
    {
        if (sftp is not IFileStorage storage)
        {
            return false;
        }

        try
        {
            return await storage.GetEntryAsync(path, cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (RemoteFileException exception) when (exception.Error == RemoteFileError.NotFound)
        {
            return false;
        }
    }

    private void AddTransfer(TransferItem transfer)
    {
        Transfers.Insert(0, transfer);
        ActiveTransfer = transfer;
        OnPropertyChanged(nameof(HasActiveTransfer));
        OnPropertyChanged(nameof(HasTransfers));
        OnPropertyChanged(nameof(TransferButtonLabel));
    }

    private async Task CopyWithProgressAsync(
        Stream source,
        Stream destination,
        TransferItem transfer,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        var stopwatch = Stopwatch.StartNew();
        long lastBytes = 0;
        var lastTime = TimeSpan.Zero;
        while (true)
        {
            var read = await source
                .ReadAsync(buffer, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await destination
                .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            var completed = transfer.CompletedBytes + read;
            await Dispatcher.UIThread.InvokeAsync(() => transfer.CompletedBytes = completed);
            if (stopwatch.Elapsed - lastTime >= TimeSpan.FromMilliseconds(500))
            {
                var seconds = Math.Max(0.001, (stopwatch.Elapsed - lastTime).TotalSeconds);
                var speed = (completed - lastBytes) / seconds;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    transfer.Speed = $"{FileListItem.FormatBytes((long)speed)}/s";
                });
                lastBytes = completed;
                lastTime = stopwatch.Elapsed;
            }
        }
    }

    private static FileEntry ToFileEntry(FileSystemInfo info)
    {
        var isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
        var size = !isDirectory && info is FileInfo file ? file.Length : 0;
        return new FileEntry(
            info.FullName,
            info.Name,
            isDirectory ? FileEntryKind.Directory : FileEntryKind.File,
            size,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    private void OnSessionChanged()
    {
        Dispatcher.UIThread.Post(RefreshConnectionState);
    }

    private async Task ShowSendErrorAsync(Exception exception)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ErrorText = exception.Message;
                RefreshConnectionState();
            }
        });
    }

    private void RefreshConnectionState()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        StatusText = _session.StatusText;
        DetailText = _session.DetailText;
        OnPropertyChanged(nameof(CanSend));
        if (!_session.IsConnected)
        {
            DismissCompletion();
        }
    }

    private void OnFrameUpdated(FrameSnapshot frame)
    {
        Interlocked.Exchange(ref _pendingFrame, frame);
        if (Interlocked.CompareExchange(ref _frameScheduled, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(FlushPendingFrame, DispatcherPriority.Background);
        }
    }

    private void FlushPendingFrame()
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0 &&
                Interlocked.Exchange(ref _pendingFrame, null) is { } frame)
            {
                TerminalSnapshot = frame;
                HasTerminalSelection = frame.Selection.Length != 0;
                ObservePrompt(frame);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _frameScheduled, 0);
            if (Volatile.Read(ref _disposed) == 0 &&
                Volatile.Read(ref _pendingFrame) is not null &&
                Interlocked.CompareExchange(ref _frameScheduled, 1, 0) == 0)
            {
                Dispatcher.UIThread.Post(FlushPendingFrame, DispatcherPriority.Background);
            }
        }
    }

    private void RememberCommand(string command)
    {
        var normalized = command.Trim();
        if (!NestDeck.Ssh.Completion.PosixCompletionCatalog.IsPublicInlineCompletionDraft(normalized))
        {
            return;
        }

        _recentCommands.RemoveAll(existing =>
            string.Equals(existing, normalized, StringComparison.Ordinal));
        _recentCommands.Insert(0, normalized);
        if (_recentCommands.Count > 40)
        {
            _recentCommands.RemoveAt(40);
        }
    }

}
