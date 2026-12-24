using System.Threading.Channels;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;
using NestDeck.Resources;

namespace NestDeck.ViewModels.Sftp;

public sealed partial class SftpPaneViewModel
{
    internal async Task EditRemoteFileAsync(FileOperationContext context, Func<string, Task> openEditor)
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
        byte[]? synced = null;
        try
        {
            await _remoteGate.WaitAsync(token);
            try
            {
                EnsureRemoteSessionCurrent(session, context.RemoteGeneration, token);
                synced = await ReadRemoteEditAsync(storage, entry, token);
            }
            finally
            {
                _remoteGate.Release();
            }

            var directory = Directory.CreateTempSubdirectory("NestDeck-");
            path = Path.Combine(directory.FullName, TemporaryEditName(entry.Name));
            await File.WriteAllBytesAsync(path, synced, token);
            var changes = Channel.CreateBounded<bool>(1);
            using var watcher = new FileSystemWatcher(directory.FullName, Path.GetFileName(path));
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            watcher.Error += (_, e) => changes.Writer.TryComplete(e.GetException());
            watcher.EnableRaisingEvents = true;
            token.ThrowIfCancellationRequested();
            await openEditor(path);
            await foreach (var change in changes.Reader.ReadAllAsync(token))
            {
                await Task.Delay(400, token);
                if (changes.Reader.TryPeek(out _) || !File.Exists(path))
                {
                    continue;
                }

                var saved = await ReadLocalEditAsync(path, token);
                if (synced.AsSpan().SequenceEqual(saved))
                {
                    continue;
                }

                await _remoteGate.WaitAsync(token);
                try
                {
                    EnsureRemoteSessionCurrent(session, context.RemoteGeneration, token);
                    await PublishEditAsync(storage, context, synced, saved, token);
                    synced = saved;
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
            if (path is not null && File.Exists(path))
            {
                ReportNotice(new LocalizedMessage("SftpEditorDisconnected"), path);
            }
        }
        catch (Exception error)
        {
            ReportNotice(new LocalizedMessage("SftpEditFailed"), $"{error.Message}\n{path}");
        }
    }

    private static async Task PublishEditAsync(IFileStorage storage, FileOperationContext context,
        byte[] synced, byte[] saved, CancellationToken token)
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
            if (!synced.AsSpan().SequenceEqual(current))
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
