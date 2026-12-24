using System.Text.Json;
using System.Text.Json.Serialization;
using NestDeck.Core.Connections;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;

namespace NestDeck.Transfers;

public sealed partial class TransferQueue
{
    private readonly string? _journalDirectory;
    private readonly Func<Guid, CancellationToken, Task<HostProfile?>>? _getHost;
    private bool _restored;

    public void RestoreTransfers(ISshConnectionInteraction interaction)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        var restored = new List<TransferTask>();
        lock (_gate)
        {
            if (_restored || _journalDirectory is null || !Directory.Exists(_journalDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(_journalDirectory, "*.json"))
            {
                using var stream = File.OpenRead(file);
                var entry = JsonSerializer.Deserialize(stream, TransferJournalJsonContext.Default.JournalEntry)
                    ?? throw new InvalidDataException("Empty transfer checkpoint.");
                if (entry.Version != 1 || entry.Id == Guid.Empty || entry.SourceSize < 0 ||
                    _tasksById.ContainsKey(entry.Id) || !Enum.IsDefined(entry.EntryKind) ||
                    Path.GetFileNameWithoutExtension(file) != entry.Id.ToString("N") ||
                    (entry.Direction switch
                    {
                        TransferDirection.Download => entry.SourceHost is null || entry.DestinationHost is not null,
                        TransferDirection.Upload => entry.SourceHost is not null || entry.DestinationHost is null,
                        TransferDirection.RemoteCopy => entry.SourceHost is null || entry.DestinationHost is null,
                        _ => true
                    }))
                {
                    throw new InvalidDataException("Invalid transfer checkpoint identifier or version.");
                }

                var sourceHost = entry.SourceHost?.ToHost();
                var destinationHost = entry.DestinationHost?.ToHost();
                var destinationStyle = destinationHost is null ? _localStorage.PathStyle : FilePathStyle.Posix;
                TransferPathPolicy.ValidateDestinationDirectory(entry.DestinationDirectory, destinationStyle);
                TransferPathPolicy.ValidateFileName(entry.FileName, destinationStyle);
                TransferPathPolicy.ValidateSourcePath(entry.SourcePath, sourceHost is null ? _localStorage.PathStyle : FilePathStyle.Posix);
                if (entry.Checkpoint is { } checkpoint)
                {
                    var stagingName = FilePathRules.GetFileName(checkpoint.StagingPath, destinationStyle);
                    if (entry.EntryKind != TransferEntryKind.File || checkpoint.Bytes < 0 || checkpoint.Bytes > entry.SourceSize ||
                        checkpoint.Sha256 is not { Length: 64 } ||
                        !checkpoint.Sha256.All(Uri.IsHexDigit) || !stagingName.StartsWith(".remote-", StringComparison.Ordinal) ||
                        !stagingName.EndsWith(".part", StringComparison.Ordinal) ||
                        !Guid.TryParseExact(stagingName[8..^5], "N", out _) ||
                        FilePathRules.Combine(entry.DestinationDirectory, stagingName, destinationStyle) != checkpoint.StagingPath)
                    {
                        throw new InvalidDataException("Invalid transfer staging checkpoint.");
                    }
                }

                var task = new TransferTask(entry.Id, sourceHost, interaction, destinationHost, interaction, entry.SourcePath,
                    entry.SourceSize, entry.DestinationDirectory, entry.FileName, TransferConflictPolicy.Fail,
                    FilePathRules.Combine(entry.DestinationDirectory, entry.FileName, destinationStyle), entry.SourceLastWriteTimeUtc,
                    entry.Direction, entry.EntryKind, destinationPathStyle: destinationStyle)
                {
                    State = entry.Checkpoint is { Publishing: true } ? TransferState.NeedsReview :
                        entry.ConflictPending && !entry.CancelPending ? TransferState.Failed : TransferState.Paused,
                    Checkpoint = entry.Checkpoint,
                    StagingPath = entry.Checkpoint?.StagingPath,
                    BytesTransferred = entry.Checkpoint?.Bytes ?? 0,
                    FailureReason = entry.Checkpoint is { Publishing: true } ? TransferFailureReason.PublishUnconfirmed :
                        entry.CancelPending ? TransferFailureReason.CleanupFailed : entry.FailureReason,
                    IsFinished = true,
                    IsRestored = true,
                    RestoredParentId = entry.ParentId,
                    CancelCheckpoint = entry.CancelPending,
                    SkipCheckpoint = entry.SkipPending
                };
                restored.Add(task);
            }

            var byId = restored.ToDictionary(task => task.Id);
            foreach (var task in restored)
            {
                if (task.RestoredParentId is { } parentId && byId.TryGetValue(parentId, out var parent))
                {
                    if (parent.EntryKind != TransferEntryKind.Directory || parent.Id == task.Id)
                    {
                        throw new InvalidDataException("Invalid transfer parent checkpoint.");
                    }

                    task.Parent = parent;
                }
            }

            foreach (var task in restored)
            {
                var ancestry = new HashSet<Guid> { task.Id };
                for (var parent = task.Parent; parent is not null; parent = parent.Parent)
                {
                    if (!ancestry.Add(parent.Id))
                    {
                        throw new InvalidDataException("Cyclic transfer parent checkpoint.");
                    }
                }
            }

            foreach (var task in restored)
            {
                _tasks.Add(task);
                _tasksById.Add(task.Id, task);
            }
            _restored = true;
        }

        foreach (var task in restored)
        {
            Notify(task.Snapshot(), TransferChangeKind.Added);
        }
    }

    public bool Verify(Guid transferId)
    {
        TransferTaskSnapshot snapshot;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_tasksById.TryGetValue(transferId, out var task) ||
                !task.IsFinished || task.State != TransferState.NeedsReview || task.Checkpoint is not { Publishing: true })
            {
                return false;
            }

            RequeueSettled(task);
            snapshot = task.Snapshot();
        }

        Notify(snapshot, TransferChangeKind.Updated);
        return true;
    }

    private void PersistTransfer(TransferTask task)
    {
        if (_journalDirectory is null)
        {
            return;
        }

        var file = Path.Combine(_journalDirectory, task.Id.ToString("N") + ".json");
        if (task.Checkpoint is null && task.State != TransferState.Paused)
        {
            if (Directory.Exists(_journalDirectory))
            {
                File.Delete(file);
            }

            return;
        }

        Directory.CreateDirectory(_journalDirectory);
        var entry = new JournalEntry(1, task.Id, JournalHost.From(task.SourceHost), JournalHost.From(task.DestinationHost),
            task.SourcePath, task.DestinationDirectory, FilePathRules.GetFileName(task.DestinationPath, task.DestinationPathStyle),
            task.SourceSize, task.SourceLastWriteTimeUtc, task.Direction, task.FailureReason, task.Checkpoint,
            task.EntryKind, task.Parent?.Id, task.CancelCheckpoint, task.SkipCheckpoint,
            task.State == TransferState.Failed && task.FailureReason == TransferFailureReason.Conflict);
        var temporary = file + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, entry, TransferJournalJsonContext.Default.JournalEntry);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, file, overwrite: true);
    }

    private void DeleteJournal(TransferTask task)
    {
        try
        {
            PersistTransfer(task);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TraceFailure(task.Id, exception);
            task.FailureReason = TransferFailureReason.CheckpointStoreFailed;
        }
    }

    private sealed record JournalEntry(int Version, Guid Id, JournalHost? SourceHost, JournalHost? DestinationHost,
        string SourcePath, string DestinationDirectory, string FileName, long SourceSize, DateTimeOffset? SourceLastWriteTimeUtc,
        TransferDirection Direction, TransferFailureReason? FailureReason, TransferCheckpoint? Checkpoint,
        TransferEntryKind EntryKind = TransferEntryKind.File, Guid? ParentId = null,
        bool CancelPending = false, bool SkipPending = false, bool ConflictPending = false);

    private sealed record JournalHost(Guid Id, string Name, string Address, int Port, string Username)
    {
        internal static JournalHost? From(HostProfile? host) => host is null
            ? null : new JournalHost(host.Id, host.Name, host.Address, host.Port, host.Username);

        internal HostProfile ToHost() => new()
        {
            Id = Id, Name = Name, Address = Address, Port = Port, Username = Username, Protocol = ConnectionProtocol.Ssh
        };
    }

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(JournalEntry))]
    private partial class TransferJournalJsonContext : JsonSerializerContext
    {
    }
}
