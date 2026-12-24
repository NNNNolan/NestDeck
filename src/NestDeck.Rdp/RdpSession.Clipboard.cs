using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp;

public sealed partial class RdpSession
{
    private void RaiseClipboardFault(Exception exception, string context) =>
        RaiseFault(exception, context, isClipboard: true);

    private static readonly TimeSpan ClipboardFormatResponseTimeout =
        TimeSpan.FromSeconds(30);

    private readonly object _clipboardGate = new();
    private readonly Dictionary<uint, TaskCompletionSource<byte[]>> _fileResponses = [];
    private readonly HashSet<uint> _remoteClipboardLocks = [];
    private RdpClipboardState _clipboardState = RdpClipboardState.Unavailable;
    private ulong _clipboardGeneration;
    private ulong _clipboardRevision;
    private RdpClipboardFileList? _clipboardFiles;
    private IRdpSession? _clipboardManaged;
    private Channel<RdpClipboardEvent>? _clipboardEvents;
    private CancellationTokenSource? _clipboardWorkerCancellation;
    private Task? _clipboardWorker;
    private Task? _clipboardShutdown;
    private CancellationTokenSource? _clipboardPublicationCancellation;
    private TaskCompletionSource<byte[]>? _formatResponse;
    private RdpClipboardSaveOperation? _clipboardSave;
    private uint _requestedFormat;
    private uint _nextFileStream;
    private byte[]? _publishedText;
    private RdpLocalClipboardFileSet? _publishedFiles;

    public RdpClipboardState ClipboardState
    {
        get
        {
            lock (_clipboardGate)
            {
                return _clipboardState;
            }
        }
    }

    public ulong ClipboardGeneration
    {
        get
        {
            lock (_clipboardGate)
            {
                return _clipboardGeneration;
            }
        }
    }

    public RdpClipboardFileList? ClipboardFiles
    {
        get
        {
            lock (_clipboardGate)
            {
                return _clipboardFiles;
            }
        }
    }

    public event Action<RdpClipboardState>? ClipboardStateChanged;

    public event Action<RdpClipboardText>? ClipboardTextReceived;

    public event Action<RdpClipboardFileList>? ClipboardFilesReceived;

    public async Task<RdpClipboardPublicationResult> PublishClipboardTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        var candidateText = RdpClipboardCodec.EncodeText(text);
        CancellationTokenSource? publication = null;
        byte[]? previousText = null;
        RdpLocalClipboardFileSet? previousFiles = null;
        RdpClipboardStatus status;
        Exception? failure = null;
        var committed = false;
        try
        {
            IRdpSession managed;
            lock (_clipboardGate)
            {
                var publicationStatus = GetClipboardPublicationStatusLocked();
                if (publicationStatus is not null)
                {
                    return new RdpClipboardPublicationResult(
                        0,
                        publicationStatus.Value);
                }

                managed = _clipboardManaged ??
                    throw new InvalidOperationException("The managed clipboard is unavailable.");
                publication = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _lifetime.Token);
                _clipboardPublicationCancellation = publication;
                previousText = _publishedText;
                previousFiles = _publishedFiles;
                _publishedText = candidateText;
                _publishedFiles = null;
            }

            try
            {
                await managed
                    .OfferFormatsAsync(
                        $"{RdpClipboardCodec.UnicodeText}\t\n",
                        publication.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            lock (_clipboardGate)
            {
                if (failure is null &&
                    ReferenceEquals(_clipboardPublicationCancellation, publication) &&
                    !publication.IsCancellationRequested &&
                    _clipboardState == RdpClipboardState.Ready)
                {
                    status = RdpClipboardStatus.Ok;
                    committed = true;
                }
                else
                {
                    if (ReferenceEquals(_clipboardPublicationCancellation, publication) &&
                        _clipboardState == RdpClipboardState.Ready)
                    {
                        _publishedText = previousText;
                        _publishedFiles = previousFiles;
                        previousText = null;
                        previousFiles = null;
                    }

                    status = failure is OperationCanceledException &&
                        publication.IsCancellationRequested
                        ? cancellationToken.IsCancellationRequested ||
                          _clipboardState == RdpClipboardState.Ready
                            ? RdpClipboardStatus.Cancelled
                            : RdpClipboardStatus.Unavailable
                        : failure is null
                            ? RdpClipboardStatus.Cancelled
                            : MapPublicationFailure(failure, cancellationToken);
                }
            }

            if (committed)
            {
                if (previousText is not null)
                {
                    CryptographicOperations.ZeroMemory(previousText);
                }

                previousFiles?.Cancel();
            }
            else
            {
                CryptographicOperations.ZeroMemory(candidateText);
                previousText = null;
                if (previousFiles is not null)
                {
                    previousFiles.Cancel();
                    previousFiles = null;
                }
            }

            lock (_clipboardGate)
            {
                return new RdpClipboardPublicationResult(
                    committed ? ++_clipboardRevision : 0,
                    status);
            }
        }
        finally
        {
            if (!committed)
            {
                CryptographicOperations.ZeroMemory(candidateText);
            }

            if (previousText is not null)
            {
                CryptographicOperations.ZeroMemory(previousText);
                previousText = null;
            }

            previousFiles?.Cancel();

            ReleaseClipboardPublication(publication);
        }
    }

    public async Task<RdpClipboardPublicationResult> PublishClipboardFilesAsync(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenSource? publication = null;
        RdpLocalClipboardFileSet? fileSet = null;
        var committed = false;
        RdpClipboardStatus status = RdpClipboardStatus.Cancelled;
        Exception? failure = null;
        try
        {
            IRdpSession managed;
            lock (_clipboardGate)
            {
                var publicationStatus = GetClipboardPublicationStatusLocked();
                if (publicationStatus is not null)
                {
                    return new RdpClipboardPublicationResult(
                        0,
                        publicationStatus.Value);
                }

                if (_supportsFileClipboard?.Invoke() != true)
                {
                    return new RdpClipboardPublicationResult(
                        0,
                        RdpClipboardStatus.FormatUnavailable);
                }

                managed = _clipboardManaged ??
                    throw new InvalidOperationException("The managed clipboard is unavailable.");
                publication = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _lifetime.Token);
                _clipboardPublicationCancellation = publication;
            }

            fileSet = await RdpLocalClipboardFileSet
                .CreateAsync(localPaths, publication.Token)
                .ConfigureAwait(false);
            byte[]? previousText = null;
            RdpLocalClipboardFileSet? previousFiles = null;
            lock (_clipboardGate)
            {
                if (!ReferenceEquals(_clipboardPublicationCancellation, publication) ||
                    _clipboardState != RdpClipboardState.Ready)
                {
                    fileSet.Cancel();
                    return new RdpClipboardPublicationResult(
                        0,
                        RdpClipboardStatus.Cancelled);
                }

                previousText = _publishedText;
                previousFiles = _publishedFiles;
                _publishedText = null;
                _publishedFiles = fileSet;
            }

            try
            {
                await managed
                    .OfferFormatsAsync(
                        $"{RdpClipboardCodec.FileGroupDescriptorW}\tFileGroupDescriptorW\n" +
                        $"{RdpClipboardCodec.FileContents}\tFileContents\n",
                        publication.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            lock (_clipboardGate)
            {
                if (failure is null &&
                    ReferenceEquals(_clipboardPublicationCancellation, publication) &&
                    !publication.IsCancellationRequested &&
                    _clipboardState == RdpClipboardState.Ready)
                {
                    status = RdpClipboardStatus.Ok;
                    committed = true;
                }
                else
                {
                    if (ReferenceEquals(_clipboardPublicationCancellation, publication) &&
                        _clipboardState == RdpClipboardState.Ready)
                    {
                        _publishedText = previousText;
                        _publishedFiles = previousFiles;
                        previousText = null;
                        previousFiles = null;
                    }

                    status = failure is OperationCanceledException &&
                        publication.IsCancellationRequested
                        ? cancellationToken.IsCancellationRequested ||
                          _clipboardState == RdpClipboardState.Ready
                            ? RdpClipboardStatus.Cancelled
                            : RdpClipboardStatus.Unavailable
                        : failure is null
                            ? RdpClipboardStatus.Cancelled
                            : MapPublicationFailure(failure, cancellationToken);
                }
            }

            if (committed)
            {
                if (previousText is not null)
                {
                    CryptographicOperations.ZeroMemory(previousText);
                }

                previousFiles?.Cancel();
            }
            else
            {
                fileSet?.Cancel();
                if (previousText is not null)
                {
                    CryptographicOperations.ZeroMemory(previousText);
                    previousText = null;
                }

                if (previousFiles is not null)
                {
                    previousFiles.Cancel();
                    previousFiles = null;
                }
            }

            lock (_clipboardGate)
            {
                return new RdpClipboardPublicationResult(
                    committed ? ++_clipboardRevision : 0,
                    status);
            }
        }
        finally
        {
            if (!committed)
            {
                fileSet?.Cancel();
            }

            ReleaseClipboardPublication(publication);
        }
    }

    public void CancelClipboardPublication()
    {
        CancellationTokenSource? publication;
        lock (_clipboardGate)
        {
            publication = _clipboardPublicationCancellation;
        }

        publication?.Cancel();
    }

    private void AttachClipboard(IRdpSession managed)
    {
        var events = Channel.CreateUnbounded<RdpClipboardEvent>(
            new UnboundedChannelOptions
            {
                AllowSynchronousContinuations = false,
                SingleReader = true,
                SingleWriter = false
            });
        var cancellation = new CancellationTokenSource();
        lock (_clipboardGate)
        {
            _clipboardManaged = managed;
            _clipboardEvents = events;
            _clipboardWorkerCancellation = cancellation;
            _clipboardShutdown = null;
            _clipboardState = RdpClipboardState.Unavailable;
            _clipboardGeneration = 0;
            _clipboardFiles = null;
        }

        managed.ClipboardEvent += OnClipboardEvent;
        _clipboardWorker = Task.Run(
            () => RunClipboardWorkerAsync(
                managed,
                events.Reader,
                cancellation.Token));
    }

    private void OnClipboardEvent(RdpClipboardEvent value)
    {
        switch (value.Kind)
        {
            case 2:
                SetClipboardState(RdpClipboardState.Ready);
                return;
            case 5:
                CompleteFormatResponse(value);
                return;
            case 7:
                CompleteFileResponse(value);
                return;
            case 10:
                SetClipboardState(RdpClipboardState.Disconnected);
                RaiseClipboardFault(
                    new IOException(
                        Encoding.UTF8.GetString(value.Data)),
                    "clipboard channel");
                return;
        }

        ChannelWriter<RdpClipboardEvent>? writer;
        lock (_clipboardGate)
        {
            writer = _clipboardEvents?.Writer;
        }

        if (writer is null || !writer.TryWrite(value))
        {
            RaiseClipboardFault(
                new InvalidOperationException(
                    "The managed RDP clipboard event queue is closed."),
                "clipboard queue");
        }
    }

    private async Task RunClipboardWorkerAsync(
        IRdpSession managed,
        ChannelReader<RdpClipboardEvent> reader,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var value in reader
                               .ReadAllAsync(cancellationToken)
                               .ConfigureAwait(false))
            {
                try
                {
                    switch (value.Kind)
                    {
                        case 3:
                        case 9:
                            await HandleRemoteFormatsAsync(
                                    managed,
                                    value,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        case 4:
                            await RespondLocalFormatAsync(
                                    managed,
                                    value.A,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        case 6:
                            await RespondLocalFileAsync(
                                    managed,
                                    value,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            break;
                        case 11:
                        case 12:
                            HandleClipboardLock(value);
                            break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    RaiseClipboardFault(exception, "clipboard worker");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task HandleRemoteFormatsAsync(
        IRdpSession managed,
        RdpClipboardEvent value,
        CancellationToken cancellationToken)
    {
        Dictionary<uint, string> formats = [];
        if (value.Kind == 3)
        {
            foreach (var line in Encoding.UTF8
                         .GetString(value.Data)
                         .Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t', 2);
                if (parts.Length == 2 &&
                    uint.TryParse(parts[0], out var format))
                {
                    formats[format] = parts[1];
                }
            }
        }

        ulong generation;
        lock (_clipboardGate)
        {
            if (_clipboardState != RdpClipboardState.Ready ||
                !ReferenceEquals(_clipboardManaged, managed))
            {
                return;
            }

            generation = ++_clipboardGeneration;
            _clipboardFiles = null;
            CancelClipboardSaveLocked(RdpClipboardSaveFailure.StaleGeneration);
        }

        if (_supportsFileClipboard?.Invoke() == true &&
            formats.TryGetValue(
                RdpClipboardCodec.FileGroupDescriptorW,
                out var fileFormatName) &&
            fileFormatName.Equals(
                "FileGroupDescriptorW",
                StringComparison.OrdinalIgnoreCase))
        {
            var data = await RequestFormatAsync(
                    managed,
                    RdpClipboardCodec.FileGroupDescriptorW,
                    cancellationToken)
                .ConfigureAwait(false);
            var files = CreateClipboardFileList(generation, data);
            if (files is null)
            {
                return;
            }

            lock (_clipboardGate)
            {
                if (generation != _clipboardGeneration ||
                    _clipboardState != RdpClipboardState.Ready)
                {
                    return;
                }

                _clipboardFiles = files;
            }

            DispatchClipboardFiles(files);
            return;
        }

        if (formats.ContainsKey(RdpClipboardCodec.UnicodeText))
        {
            var data = await RequestFormatAsync(
                    managed,
                    RdpClipboardCodec.UnicodeText,
                    cancellationToken)
                .ConfigureAwait(false);
            var text = RdpClipboardCodec.DecodeText(data);
            lock (_clipboardGate)
            {
                if (generation != _clipboardGeneration ||
                    _clipboardState != RdpClipboardState.Ready)
                {
                    return;
                }
            }

            DispatchClipboardText(new RdpClipboardText(generation, text));
        }
    }

    private RdpClipboardFileList? CreateClipboardFileList(
        ulong generation,
        byte[] data)
    {
        IReadOnlyList<RdpWireClipboardFile> wireFiles;
        try
        {
            wireFiles = RdpClipboardCodec.DecodeFiles(data);
        }
        catch (InvalidDataException exception)
        {
            RaiseClipboardFault(exception, "clipboard file list");
            return null;
        }

        var files = new RdpClipboardFile[wireFiles.Count];
        for (var index = 0; index < files.Length; index++)
        {
            var file = wireFiles[index];
            if (!RdpClipboardPathRules.TryNormalizeRelative(
                    file.Name,
                    out var relativePath) ||
                !string.Equals(relativePath, file.Name, StringComparison.Ordinal))
            {
                RaiseClipboardFault(
                    new InvalidDataException(
                        "The remote clipboard file path is invalid."),
                    "clipboard file list");
                return null;
            }

            files[index] = new RdpClipboardFile(
                (uint)index,
                relativePath,
                file.IsDirectory,
                file.IsDirectory || file.IsSizeKnown,
                file.Length);
        }

        return new RdpClipboardFileList(generation, files);
    }

    private async Task<byte[]> RequestFormatAsync(
        IRdpSession managed,
        uint format,
        CancellationToken cancellationToken)
    {
        var response =
            new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_clipboardGate)
        {
            if (_formatResponse is not null)
            {
                throw new InvalidOperationException(
                    "Only one managed RDP clipboard format request can be pending.");
            }

            _formatResponse = response;
            _requestedFormat = format;
        }

        try
        {
            await managed.RequestFormatAsync(format, cancellationToken).ConfigureAwait(false);
            return await response.Task
                .WaitAsync(ClipboardFormatResponseTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_clipboardGate)
            {
                if (ReferenceEquals(_formatResponse, response))
                {
                    _formatResponse = null;
                }
            }
        }
    }

    private void CompleteFormatResponse(RdpClipboardEvent value)
    {
        TaskCompletionSource<byte[]>? response;
        uint requestedFormat;
        lock (_clipboardGate)
        {
            response = _formatResponse;
            requestedFormat = _requestedFormat;
            if (response is null || value.B != requestedFormat)
            {
                return;
            }

            _formatResponse = null;
        }

        if (value.A != 0)
        {
            response.TrySetResult(value.Data);
        }
        else
        {
            response.TrySetException(
                new IOException("The remote clipboard rejected the format request."));
        }
    }

    private async Task RespondLocalFormatAsync(
        IRdpSession managed,
        uint format,
        CancellationToken cancellationToken)
    {
        byte[]? data = null;
        lock (_clipboardGate)
        {
            if (format == RdpClipboardCodec.UnicodeText)
            {
                data = _publishedText;
            }
            else if (format == RdpClipboardCodec.FileGroupDescriptorW)
            {
                data = _publishedFiles?.DescriptorBytes;
            }
        }

        await managed
            .RespondFormatAsync(data ?? [], data is not null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RespondLocalFileAsync(
        IRdpSession managed,
        RdpClipboardEvent request,
        CancellationToken cancellationToken)
    {
        var success = false;
        var fileSetCancellationToken = CancellationToken.None;
        try
        {
            if (request.Data.Length is not (16 or 20))
            {
                throw new InvalidDataException("Invalid clipboard file request.");
            }

            var flags = BinaryPrimitives.ReadUInt32LittleEndian(request.Data);
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(request.Data.AsSpan(4));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(request.Data.AsSpan(12));
            RdpLocalClipboardFileSet? fileSet;
            lock (_clipboardGate)
            {
                if (_clipboardState != RdpClipboardState.Ready)
                {
                    return;
                }

                fileSet = _publishedFiles;
                fileSetCancellationToken = fileSet?.Cancellation.Token ??
                    CancellationToken.None;
            }

            if (fileSet is null || !fileSet.TryGetEntry(request.B, out var entry))
            {
                throw new InvalidDataException("The clipboard file source is stale.");
            }

            using var fileSetCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                fileSetCancellationToken);
            var responseCancellationToken = fileSetCancellation.Token;

            if (!entry.IsCurrent())
            {
                throw new InvalidDataException("The clipboard file source is stale.");
            }

            byte[] data;
            if (flags == 1 && !entry.IsDirectory)
            {
                data = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(data, entry.Size);
            }
            else if (flags == 2)
            {
                if (entry.IsDirectory ||
                    length > RdpClipboardLimits.MaxRangeBytes ||
                    offset > entry.Size)
                {
                    throw new InvalidDataException("Invalid clipboard file range.");
                }

                using var content = entry.OpenContent();
                if (!entry.IsCurrent(content.SafeFileHandle))
                {
                    throw new InvalidDataException("The clipboard file source is stale.");
                }

                data = new byte[(int)Math.Min((ulong)length, entry.Size - offset)];
                var read = 0;
                while (read < data.Length)
                {
                    var count = await RandomAccess.ReadAsync(
                            content.SafeFileHandle,
                            data.AsMemory(read),
                            checked((long)offset + read),
                            responseCancellationToken)
                        .ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new EndOfStreamException(
                            "The local clipboard file changed during transfer.");
                    }

                    read += count;
                }
            }
            else
            {
                throw new InvalidDataException("Invalid clipboard file request flags.");
            }

            if (!entry.IsCurrent())
            {
                throw new InvalidDataException("The local clipboard file changed.");
            }

            await managed
                .RespondFileAsync(request.A, data, true, responseCancellationToken)
                .ConfigureAwait(false);
            success = true;
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested ||
            fileSetCancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or
                UnauthorizedAccessException or ArgumentException)
        {
            RaiseClipboardFault(exception, "clipboard file request");
        }
        finally
        {
            if (!success &&
                !cancellationToken.IsCancellationRequested &&
                !fileSetCancellationToken.IsCancellationRequested)
            {
                try
                {
                    await managed
                        .RespondFileAsync(request.A, [], false, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }
        }
    }

    private void HandleClipboardLock(RdpClipboardEvent value)
    {
        lock (_clipboardGate)
        {
            if (value.Kind == 11)
            {
                if (!_remoteClipboardLocks.Add(value.A))
                {
                    throw new InvalidDataException(
                        "The remote clipboard locked the same data version twice.");
                }
            }
            else if (!_remoteClipboardLocks.Remove(value.A))
            {
                throw new InvalidDataException(
                    "The remote clipboard unlocked data it did not lock.");
            }
        }
    }

    internal async Task<byte[]> RequestClipboardFileAsync(
        ulong generation,
        uint listIndex,
        uint flags,
        ulong offset,
        uint length,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        IRdpSession managed;
        uint stream;
        var response =
            new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_clipboardGate)
        {
            if (_clipboardState != RdpClipboardState.Ready ||
                generation != _clipboardGeneration)
            {
                throw new InvalidOperationException("The clipboard generation is stale.");
            }

            if (length > RdpClipboardLimits.MaxRangeBytes)
            {
                throw new InvalidDataException("The clipboard request range is too large.");
            }

            managed = _clipboardManaged ??
                throw new InvalidOperationException("The managed clipboard is unavailable.");
            stream = unchecked(++_nextFileStream);
            if (stream == 0 || !_fileResponses.TryAdd(stream, response))
            {
                throw new InvalidOperationException("Clipboard request identifiers were exhausted.");
            }
        }

        try
        {
            await managed
                .RequestFileAsync(
                    stream,
                    listIndex,
                    flags,
                    offset,
                    length,
                    cancellationToken)
                .ConfigureAwait(false);
            return await response.Task
                .WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_clipboardGate)
            {
                _fileResponses.Remove(stream);
            }
        }
    }

    private void CompleteFileResponse(RdpClipboardEvent value)
    {
        TaskCompletionSource<byte[]>? response;
        lock (_clipboardGate)
        {
            if (!_fileResponses.Remove(value.A, out response))
            {
                return;
            }
        }

        var responseFlags = value.ResponseFlags ??
            (value.B != 0 ? (ushort)1 : (ushort)2);
        if (responseFlags == 1)
        {
            response.TrySetResult(value.Data);
        }
        else
        {
            response.TrySetException(
                new IOException(
                    responseFlags == 2
                        ? "The remote clipboard rejected the file request."
                        : "The remote clipboard returned invalid file response flags."));
        }
    }

    private void SetClipboardState(RdpClipboardState state)
    {
        var changed = false;
        lock (_clipboardGate)
        {
            if (_clipboardState == state)
            {
                return;
            }

            _clipboardState = state;
            changed = true;
            if (state != RdpClipboardState.Ready)
            {
                InvalidateClipboardLocked(
                    state == RdpClipboardState.Disconnected
                        ? RdpClipboardStatus.Unavailable
                        : RdpClipboardStatus.Cancelled);
            }
        }

        if (changed)
        {
            DispatchClipboardState(state);
        }
    }

    private void CancelClipboardLocked(RdpClipboardStatus status)
    {
        lock (_clipboardGate)
        {
            if (_clipboardState == RdpClipboardState.Unavailable &&
                _clipboardManaged is null)
            {
                return;
            }

            _clipboardState = status == RdpClipboardStatus.Cancelled
                ? RdpClipboardState.Disconnected
                : RdpClipboardState.Unavailable;
            InvalidateClipboardLocked(status);
        }
    }

    private void InvalidateClipboardLocked(RdpClipboardStatus status)
    {
        _clipboardGeneration = 0;
        _clipboardFiles = null;
        _remoteClipboardLocks.Clear();
        _publishedFiles?.Cancel();
        _publishedFiles = null;
        if (_publishedText is not null)
        {
            CryptographicOperations.ZeroMemory(_publishedText);
            _publishedText = null;
        }

        _clipboardPublicationCancellation?.Cancel();
        _formatResponse?.TrySetCanceled(_clipboardWorkerCancellation?.Token ??
            CancellationToken.None);
        _formatResponse = null;
        foreach (var response in _fileResponses.Values)
        {
            response.TrySetCanceled(
                _clipboardWorkerCancellation?.Token ?? CancellationToken.None);
        }

        _fileResponses.Clear();
        CancelClipboardSaveLocked(
            status == RdpClipboardStatus.Cancelled
                ? RdpClipboardSaveFailure.Canceled
                : RdpClipboardSaveFailure.Unavailable);
    }

    private Task StopClipboardAsync()
    {
        lock (_clipboardGate)
        {
            return _clipboardShutdown ??= StopClipboardCoreAsync();
        }
    }

    private async Task StopClipboardCoreAsync()
    {
        IRdpSession? managed;
        Channel<RdpClipboardEvent>? events;
        CancellationTokenSource? cancellation;
        Task? worker;
        lock (_clipboardGate)
        {
            managed = _clipboardManaged;
            _clipboardManaged = null;
            events = _clipboardEvents;
            _clipboardEvents = null;
            cancellation = _clipboardWorkerCancellation;
            _clipboardWorkerCancellation = null;
            worker = _clipboardWorker;
            _clipboardWorker = null;
            InvalidateClipboardLocked(RdpClipboardStatus.Unavailable);
            _clipboardState = RdpClipboardState.Disconnected;
        }

        if (managed is not null)
        {
            managed.ClipboardEvent -= OnClipboardEvent;
        }

        cancellation?.Cancel();
        events?.Writer.TryComplete();
        if (worker is not null)
        {
            try
            {
                await worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
            {
            }
        }

        cancellation?.Dispose();
        DispatchClipboardState(RdpClipboardState.Disconnected);
    }

    private RdpClipboardStatus? GetClipboardPublicationStatusLocked()
    {
        if (_closing || _disposed || _cancelRequested || _terminal is not null)
        {
            return RdpClipboardStatus.Unavailable;
        }

        if (_clipboardState != RdpClipboardState.Ready)
        {
            return RdpClipboardStatus.Unavailable;
        }

        return _clipboardPublicationCancellation is not null
            ? RdpClipboardStatus.Busy
            : null;
    }

    private void ReleaseClipboardPublication(
        CancellationTokenSource? publication)
    {
        if (publication is null)
        {
            return;
        }

        lock (_clipboardGate)
        {
            if (ReferenceEquals(_clipboardPublicationCancellation, publication))
            {
                _clipboardPublicationCancellation = null;
            }
        }

        publication.Dispose();
    }

    private static RdpClipboardStatus MapPublicationFailure(
        Exception exception,
        CancellationToken callerToken)
    {
        return exception switch
        {
            OperationCanceledException when callerToken.IsCancellationRequested =>
                RdpClipboardStatus.Cancelled,
            OperationCanceledException => RdpClipboardStatus.Unavailable,
            TimeoutException => RdpClipboardStatus.NativeFailure,
            InvalidOperationException or NotSupportedException =>
                RdpClipboardStatus.Unavailable,
            IOException => RdpClipboardStatus.RemoteRejected,
            _ => RdpClipboardStatus.NativeFailure
        };
    }

    private Exception? DispatchClipboardState(RdpClipboardState state)
    {
        Exception? failure = null;
        var handlers = ClipboardStateChanged;
        if (handlers is null)
        {
            return null;
        }

        foreach (var handler in Delegate.EnumerateInvocationList<Action<RdpClipboardState>>(handlers))
        {
            try
            {
                handler(state);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            RaiseClipboardFault(failure, "clipboard state callback");
        }

        return failure;
    }

    private void DispatchClipboardText(RdpClipboardText text)
    {
        var handlers = ClipboardTextReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList<Action<RdpClipboardText>>(handlers))
        {
            try
            {
                handler(text);
            }
            catch (Exception exception)
            {
                RaiseClipboardFault(exception, "clipboard text callback");
            }
        }
    }

    private void DispatchClipboardFiles(RdpClipboardFileList files)
    {
        var handlers = ClipboardFilesReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList<Action<RdpClipboardFileList>>(handlers))
        {
            try
            {
                handler(files);
            }
            catch (Exception exception)
            {
                RaiseClipboardFault(exception, "clipboard file callback");
            }
        }
    }
}

internal sealed class RdpLocalClipboardFileSet
{
    private RdpLocalClipboardFileSet(
        RdpLocalClipboardEntry[] entries,
        byte[] descriptorBytes)
    {
        Entries = entries;
        DescriptorBytes = descriptorBytes;
    }

    internal RdpLocalClipboardEntry[] Entries { get; }

    internal byte[] DescriptorBytes { get; }

    internal CancellationTokenSource Cancellation { get; } = new();

    private int _disposed;

    internal static async ValueTask<RdpLocalClipboardFileSet> CreateAsync(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken)
    {
        return await Task.Run(
            () => Create(localPaths, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    internal static RdpLocalClipboardFileSet Create(
        IReadOnlyList<string> localPaths,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        if (localPaths.Count == 0)
        {
            throw new ArgumentException(
                "At least one local clipboard path is required.",
                nameof(localPaths));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var entries = new List<RdpLocalClipboardEntry>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var localPath in localPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSelectedPath(localPath);
            var fullPath = Path.GetFullPath(localPath);
            ValidateSelectedFullPath(fullPath);
            var rootName = Path.GetFileName(
                Path.TrimEndingDirectorySeparator(fullPath));
            if (!rootNames.Add(rootName))
            {
                throw new IOException(
                    "Clipboard root file names must be unique.");
            }

            AddSelectedPath(
                fullPath,
                entries,
                paths,
                cancellationToken);
        }

        entries.Sort(static (left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(
                left.RelativePath,
                right.RelativePath));
        var normalized = new RdpLocalClipboardEntry[entries.Count];
        var wire = new RdpWireClipboardFile[entries.Count];
        var total = 0UL;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index] with { ListIndex = (uint)index };
            normalized[index] = entry;
            wire[index] = new RdpWireClipboardFile(
                entry.RelativePath,
                entry.IsDirectory,
                entry.Size);
            if (!entry.IsDirectory)
            {
                total = checked(total + entry.Size);
                if (total > RdpClipboardLimits.MaxTotalBytes)
                {
                    throw new IOException(
                        "The local clipboard selection exceeds the supported total size.");
                }
            }
        }

        return new RdpLocalClipboardFileSet(
            normalized,
            RdpClipboardCodec.EncodeFiles(wire));
    }

    internal void Cancel()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Cancellation.Cancel();
        Cancellation.Dispose();
    }

    internal bool TryGetEntry(uint listIndex, out RdpLocalClipboardEntry entry)
    {
        if (listIndex >= Entries.Length)
        {
            entry = default;
            return false;
        }

        entry = Entries[listIndex];
        return true;
    }

    private static void AddSelectedPath(
        string fullPath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException(
                "A root directory cannot be published as a clipboard item.",
                nameof(fullPath));
        }

        var attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Reparse points cannot be published to the clipboard.");
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            AddFile(fullPath, name, entries, paths);
            return;
        }

        AddDirectory(fullPath, name, entries, paths);
        foreach (var child in EnumerateSortedEntries(fullPath, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddChildPath(
                child,
                name,
                entries,
                paths,
                cancellationToken);
        }
    }

    private static void AddChildPath(
        string childFullPath,
        string parentRelativePath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = Path.GetFileName(childFullPath);
        var relativePath = $"{parentRelativePath}\\{name}";
        var attributes = File.GetAttributes(childFullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            AddDirectory(childFullPath, relativePath, entries, paths);
            foreach (var child in EnumerateSortedEntries(
                         childFullPath,
                         cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddChildPath(
                    child,
                    relativePath,
                    entries,
                    paths,
                    cancellationToken);
            }

            return;
        }

        AddFile(childFullPath, relativePath, entries, paths);
    }

    private static List<string> EnumerateSortedEntries(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var children = new List<string>();
        foreach (var child in Directory.EnumerateFileSystemEntries(fullPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            children.Add(child);
        }

        children.Sort(StringComparer.OrdinalIgnoreCase);
        return children;
    }

    private static void AddDirectory(
        string fullPath,
        string relativePath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths)
    {
        AddEntry(
            new RdpLocalClipboardEntry(
                0,
                NormalizeRelativePath(relativePath),
                fullPath,
                true,
                0),
            entries,
            paths);
    }

    private static void AddFile(
        string fullPath,
        string relativePath,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths)
    {
        var info = new FileInfo(fullPath);
        var size = checked((ulong)info.Length);
        if (size > RdpClipboardLimits.MaxFileBytes)
        {
            throw new IOException(
                "A local clipboard file exceeds the supported size limit.");
        }

        AddEntry(
            new RdpLocalClipboardEntry(
                0,
                NormalizeRelativePath(relativePath),
                fullPath,
                false,
                size),
            entries,
            paths);
    }

    private static void AddEntry(
        RdpLocalClipboardEntry entry,
        List<RdpLocalClipboardEntry> entries,
        HashSet<string> paths)
    {
        if (entries.Count >= RdpClipboardLimits.MaxFileCount)
        {
            throw new IOException(
                "The local clipboard selection exceeds the supported item count.");
        }

        if (!paths.Add(entry.RelativePath))
        {
            throw new IOException(
                "The local clipboard selection contains duplicate relative paths.");
        }

        entries.Add(entry);
    }

    private static string NormalizeRelativePath(string value)
    {
        if (!RdpClipboardPathRules.TryNormalizeRelative(value, out var normalized))
        {
            throw new IOException(
                "A local clipboard path cannot be represented safely.");
        }

        return normalized;
    }

    private static void ValidateSelectedPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new ArgumentException(
                "A local clipboard path cannot be empty.",
                nameof(localPath));
        }

        foreach (var character in localPath)
        {
            if (char.IsControl(character))
            {
                throw new IOException(
                    "A local clipboard path cannot contain control characters.");
            }
        }

        if (!Path.IsPathFullyQualified(localPath))
        {
            throw new IOException("A local clipboard path must be absolute.");
        }
    }

    private static void ValidateSelectedFullPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            throw new IOException("Device paths cannot be published to the clipboard.");
        }

        if (OperatingSystem.IsWindows())
        {
            var rootLength = Path.GetPathRoot(fullPath)?.Length ?? 0;
            if (rootLength == 0 || fullPath.IndexOf(':', rootLength) >= 0)
            {
                throw new IOException(
                    "Alternate data streams cannot be published to the clipboard.");
            }
        }

        if (Path.GetDirectoryName(
                Path.TrimEndingDirectorySeparator(fullPath)) is null)
        {
            throw new ArgumentException(
                "A root directory cannot be published as a clipboard item.",
                nameof(fullPath));
        }
    }
}

internal readonly record struct RdpLocalClipboardEntry(
    uint ListIndex,
    string RelativePath,
    string FullPath,
    bool IsDirectory,
    ulong Size)
{
    internal bool IsCurrent()
    {
        if (IsDirectory)
        {
            return Directory.Exists(FullPath) &&
                (File.GetAttributes(FullPath) & FileAttributes.ReparsePoint) == 0;
        }

        try
        {
            var attributes = File.GetAttributes(FullPath);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                checked((ulong)new FileInfo(FullPath).Length) == Size;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal bool IsCurrent(Microsoft.Win32.SafeHandles.SafeFileHandle contentHandle)
    {
        if (IsDirectory || contentHandle.IsClosed)
        {
            return false;
        }

        try
        {
            var attributes = File.GetAttributes(FullPath);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                checked((ulong)RandomAccess.GetLength(contentHandle)) == Size;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal FileStream OpenContent() => new(
        FullPath,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read | FileShare.Delete,
        1,
        FileOptions.RandomAccess);
}

internal static class RdpClipboardPathRules
{
    private static readonly HashSet<string> ReservedNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "CON",
            "PRN",
            "AUX",
            "NUL",
            "CONIN$",
            "CONOUT$",
            "CLOCK$"
        };

    internal static bool TryNormalizeRelative(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(value) ||
            value.Length >= RdpClipboardLimits.MaxNameChars ||
            value[0] is '\\' or '/' ||
            Path.IsPathRooted(value))
        {
            return false;
        }

        var parts = value.Split(['\\', '/'], StringSplitOptions.None);
        if (parts.Length == 0)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (!IsValidComponent(part))
            {
                return false;
            }
        }

        normalized = string.Join('\\', parts);
        return true;
    }

    private static bool IsValidComponent(string value)
    {
        if (value.Length == 0 ||
            value.Length > 255 ||
            value is "." or ".." ||
            value[^1] is ' ' or '.')
        {
            return false;
        }

        var deviceStem = DeviceStem(value);
        if (ReservedNames.Contains(deviceStem) ||
            IsReservedPortName(deviceStem))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character < 0x20 ||
                character is ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReservedPortName(string value)
    {
        if (value.Length != 4 ||
            !(value.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
              value.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return value[3] is
            >= '1' and <= '9' or
            '¹' or
            '²' or
            '³';
    }

    private static string DeviceStem(string value)
    {
        var separator = value.IndexOf('.');
        var stem = separator < 0 ? value : value[..separator];
        return stem.TrimEnd(' ', '.');
    }
}
