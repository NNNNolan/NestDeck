using System.Security.Cryptography;
using System.Threading.Channels;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sftp;

public sealed partial class SftpPaneViewModel
{
    private readonly List<(int Generation, string Path, Action Finish)> _externalEdits = [];

    internal Action? GetFinishExternalEdit(FileOperationContext context)
    {
        Action? finish = null;
        if (context.HasSingleItem && context.PaneId == InstanceId)
        {
            foreach (var edit in _externalEdits)
            {
                if (edit.Generation == context.RemoteGeneration && edit.Path == context.Items[0].Path)
                {
                    finish += edit.Finish;
                }
            }
        }
        return finish;
    }

    internal async Task EditRemoteFileAsync(FileOperationContext context, Func<string, Action, Task> openEditor,
        bool external = false)
    {
        ArgumentNullException.ThrowIfNull(openEditor);
        if (!IsFileOperationContextCurrent(context) || !CanMutateFiles ||
            !context.HasSingleItem || !context.HasOnlyFiles ||
            _remoteSession is not { } session || session is not IFileStorage storage)
        {
            return;
        }

        var token = _remoteCancellation.Token;
        var entry = context.Items[0];
        string? path = null;
        var changes = Channel.CreateBounded<bool>(1);
        var closed = false;
        void Finish()
        {
            closed = true;
            changes.Writer.TryComplete();
        }

        var syncedHash = new byte[SHA256.HashSizeInBytes];
        var opened = false;
        var cleanup = false;
        try
        {
            byte[] initial;
            await _remoteGate.WaitAsync(token);
            try
            {
                EnsureRemoteSessionCurrent(session, context.RemoteGeneration, token);
                initial = await ReadRemoteEditAsync(storage, entry, token);
            }
            finally
            {
                _remoteGate.Release();
            }

            var directory = Directory.CreateTempSubdirectory("NestDeck-");
            path = Path.Combine(directory.FullName, TemporaryEditName(entry.Name));
            await File.WriteAllBytesAsync(path, initial, token);
            SHA256.HashData(initial, syncedHash);
            initial = [];
            using var watcher = new FileSystemWatcher(directory.FullName, Path.GetFileName(path));
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            watcher.Error += (_, e) => changes.Writer.TryComplete(e.GetException());
            watcher.EnableRaisingEvents = true;
            token.ThrowIfCancellationRequested();
            await openEditor(path, Finish);
            opened = true;
            if (external)
            {
                _externalEdits.Add((context.RemoteGeneration, entry.Path, Finish));
            }

            while (await changes.Reader.WaitToReadAsync(token))
            {
                changes.Reader.TryRead(out _);
                if (!closed)
                {
                    await Task.Delay(400, token);
                }
                if (!closed && !changes.Reader.TryPeek(out _) && File.Exists(path))
                {
                    await SyncAsync();
                }
            }

            // A close can arrive before the file system reports the editor's last atomic save.
            await SyncAsync();
            cleanup = true;

            async Task SyncAsync()
            {
                var saved = await ReadLocalEditAsync(path, token);
                if (MatchesEdit(saved, syncedHash))
                {
                    return;
                }

                await _remoteGate.WaitAsync(token);
                try
                {
                    EnsureRemoteSessionCurrent(session, context.RemoteGeneration, token);
                    await PublishEditAsync(storage, context, syncedHash, saved, token);
                    SHA256.HashData(saved, syncedHash);
                }
                finally
                {
                    _remoteGate.Release();
                }
                ReportNotice(new LocalizedMessage("SftpEditSaved", entry.Name), null);
                if (CurrentPath == context.SourceDirectory && IsReady && !IsNavigating)
                {
                    await ReloadAsync(token);
                }
            }

            void Changed(object sender, FileSystemEventArgs e) => changes.Writer.TryWrite(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            cleanup = closed;
            if (opened && !closed && path is not null && File.Exists(path))
            {
                ReportNotice(new LocalizedMessage("SftpEditorDisconnected"), path);
            }
        }
        catch (Exception error)
        {
            ReportNotice(new LocalizedMessage("SftpEditFailed"), $"{error.Message}\n{path}");
        }
        finally
        {
            if (external && opened)
            {
                _externalEdits.Remove((context.RemoteGeneration, entry.Path, Finish));
            }
            if (path is not null && (!opened || cleanup))
            {
                await CleanupEditAsync(path, opened ? syncedHash : null);
            }
        }
    }

    private async Task CleanupEditAsync(string path, byte[]? syncedHash)
    {
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            if (new DirectoryInfo(directory).LinkTarget is not null || new FileInfo(path).LinkTarget is not null)
            {
                throw new IOException(Strings.Get("SftpEditConflict"));
            }

            // Another save may have replaced the file while the last upload was running.
            if (syncedHash is not null)
            {
                await using var input = File.OpenRead(path);
                var current = await SHA256.HashDataAsync(input);
                if (!current.AsSpan().SequenceEqual(syncedHash))
                {
                    ReportNotice(new LocalizedMessage("SftpEditRetained"), path);
                    return;
                }
            }

            File.Delete(path);
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception error)
        {
            ReportNotice(new LocalizedMessage("SftpEditCleanupFailed"), $"{error.Message}\n{path}");
        }
    }

    private static bool MatchesEdit(byte[] content, byte[] syncedHash)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(content, hash);
        return hash.SequenceEqual(syncedHash);
    }

    private static async Task PublishEditAsync(IFileStorage storage, FileOperationContext context,
        byte[] syncedHash, byte[] saved, CancellationToken token)
    {
        var entry = context.Items[0];
        var staging = FilePathRules.Combine(context.SourceDirectory,
            $".remote-{Guid.NewGuid():N}.part", storage.PathStyle);
        var created = false;
        Exception? failure = null;
        try
        {
            await using (var output = await storage.CreateNewAsync(staging, token))
            {
                created = true;
                if (storage is IPosixPermissionStorage permissions)
                {
                    await permissions.SetPermissionsAsync(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
                }
                await output.WriteAsync(saved, token);
                await output.FlushAsync(token);
            }

            var current = await ReadRemoteEditAsync(storage, entry, token);
            if (!MatchesEdit(current, syncedHash))
            {
                throw new IOException(Strings.Get("SftpEditConflict"));
            }
            if (entry.UserId.HasValue || entry.GroupId.HasValue)
            {
                FileEntry? replacement;
                try
                {
                    replacement = await storage.GetEntryAsync(staging, token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    throw new IOException(Strings.Get("SftpEditOwnershipConflict"), error);
                }
                if (replacement is null ||
                    entry.UserId.HasValue && replacement.UserId != entry.UserId ||
                    entry.GroupId.HasValue && replacement.GroupId != entry.GroupId)
                {
                    throw new IOException(Strings.Get("SftpEditOwnershipConflict"));
                }
            }
            if (entry.UnixMode is { } mode && storage is IPosixPermissionStorage posix)
            {
                await posix.SetPermissionsAsync(staging, mode & (UnixFileMode)0x1ff, token);
            }
            await storage.RenameAsync(staging, entry.Path, FilePublishMode.Replace, token);
            created = false;
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            if (created)
            {
                try
                {
                    await storage.DeleteFileAsync(staging, CancellationToken.None);
                }
                catch (Exception cleanupError) when (failure is not null)
                {
                    throw new AggregateException(failure, cleanupError);
                }
            }
        }
    }

    private static async Task<byte[]> ReadRemoteEditAsync(IFileStorage storage, FileEntry entry, CancellationToken token)
    {
        var info = await storage.GetEntryAsync(entry.Path, token);
        if (info is not { Kind: FileEntryKind.File } ||
            entry.UnixMode.HasValue && info.UnixMode != entry.UnixMode)
        {
            throw new IOException(Strings.Get("SftpEditConflict"));
        }
        await using var input = await storage.OpenReadAsync(entry.Path, token);
        return await ReadTextBytesAsync(input, info.Size, token);
    }

    private static async Task<byte[]> ReadLocalEditAsync(string path, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (new FileInfo(path).LinkTarget is not null)
            {
                throw new IOException(Strings.Get("SftpEditConflict"));
            }
            try
            {
                await using var input = File.OpenRead(path);
                return await ReadTextBytesAsync(input, input.Length, token);
            }
            catch (IOException error) when (OperatingSystem.IsWindows() &&
                (error.HResult & 0xffff) is 32 or 33 && attempt < 9)
            {
                await Task.Delay(100, token);
            }
        }
    }

    private static async Task<byte[]> ReadTextBytesAsync(Stream input, long size, CancellationToken token)
    {
        if (size is < 0 or > 16 * 1024 * 1024)
        {
            throw new IOException(Strings.Get("SftpEditLimit"));
        }
        var bytes = new byte[size];
        await input.ReadExactlyAsync(bytes, token);
        if (!SftpTextEncoding.LooksLikeText(bytes) ||
            await input.ReadAsync(new byte[1], token) != 0)
        {
            throw new IOException(Strings.Get("SftpEditLimit"));
        }
        return bytes;
    }

    private static string TemporaryEditName(string name)
    {
        if (name is not "." and not ".." && name.Length <= 120 &&
            name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            return name;
        }

        var extension = Path.GetExtension(name);
        return "edit" + (extension.Length <= 24 && extension.Skip(1).All(char.IsAsciiLetterOrDigit)
            ? extension : ".txt");
    }
}
