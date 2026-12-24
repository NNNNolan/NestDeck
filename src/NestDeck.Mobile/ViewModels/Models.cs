using CommunityToolkit.Mvvm.ComponentModel;
using NestDeck.Core.Files;
using NestDeck.Core.Hosts;
using NestDeck.Mobile.Services;

namespace NestDeck.Mobile.ViewModels;

public sealed partial class HostCardItem : ObservableObject
{
    public HostCardItem(HostProfile host)
    {
        Host = host;
    }

    public HostProfile Host { get; }

    public string Name => Host.Name;

    public string Endpoint => HostProfileRules.FormatEndpoint(Host);

    public string ProtocolLabel => Host.Protocol == ConnectionProtocol.Rdp ? "RDP" : "SSH";

    public bool IsRdp => Host.Protocol == ConnectionProtocol.Rdp;

    public bool IsSsh => Host.Protocol == ConnectionProtocol.Ssh;

    public string ActionLabel =>
        Host.Protocol == ConnectionProtocol.Rdp ? "连接" : "终端";

    public string GroupLabel => string.IsNullOrWhiteSpace(Host.GroupPath) ? "未分组" : Host.GroupPath.Split('/')[^1];

    public IReadOnlyList<string> Tags => Host.Tags.Take(2).ToArray();

    public bool HasTags => Host.Tags.Count > 0;

    public string PinnedLabel => Host.IsPinned ? "置顶" : string.Empty;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isCurrentSession;
}

public sealed partial class HostGroupItem : ObservableObject
{
    public HostGroupItem(string key, string label, int count)
    {
        Key = key;
        Label = label;
        Count = count;
    }

    public string Key { get; }

    public string Label { get; }

    public int Count { get; }

    public string Display => $"{Label} {Count}";

    [ObservableProperty]
    private bool _isSelected;
}

public sealed class FileListItem
{
    public FileListItem(FileEntry entry)
    {
        Entry = entry;
    }

    public FileEntry Entry { get; }

    public string Name => Entry.Name;

    public bool IsDirectory => Entry.Kind == FileEntryKind.Directory;

    public string KindLabel => IsDirectory
        ? "文件夹"
        : FormatBytes(Entry.Size);

    public string ModifiedLabel => Entry.LastWriteTimeUtc is { } time
        ? time.ToLocalTime().ToString("MM-dd HH:mm")
        : string.Empty;

    public string Detail => IsDirectory
        ? ModifiedLabel
        : $"{KindLabel} {ModifiedLabel}".Trim();

    public string IconKey => IsDirectory ? "Folder" : "File";

    public bool IsSelected { get; set; }

    public static string FormatBytes(long size)
    {
        return size switch
        {
            < 1024 => $"{size} B",
            < 1024 * 1024 => $"{size / 1024d:0.#} KB",
            < 1024L * 1024 * 1024 => $"{size / 1024d / 1024:0.#} MB",
            _ => $"{size / 1024d / 1024 / 1024:0.##} GB",
        };
    }
}

public sealed partial class TransferItem : ObservableObject
{
    public TransferItem(string name, bool isUpload, long totalBytes)
    {
        Name = name;
        IsUpload = isUpload;
        TotalBytes = totalBytes;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public string Name { get; }

    public bool IsUpload { get; }

    public string DirectionLabel => IsUpload ? "上传" : "下载";

    public long TotalBytes { get; }

    [ObservableProperty]
    private long _completedBytes;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _status = "等待";

    [ObservableProperty]
    private string _speed = string.Empty;

    public string Summary => TotalBytes > 0
        ? $"{FileListItem.FormatBytes(CompletedBytes)} / {FileListItem.FormatBytes(TotalBytes)} {Speed}".Trim()
        : Speed;

    partial void OnCompletedBytesChanged(long value)
    {
        Progress = TotalBytes > 0
            ? Math.Clamp(value * 100d / TotalBytes, 0d, 100d)
            : 0d;
        OnPropertyChanged(nameof(Summary));
    }

    partial void OnSpeedChanged(string value)
    {
        OnPropertyChanged(nameof(Summary));
    }
}

public sealed partial class AiMessageItem : ObservableObject
{
    public AiMessageItem(string roleLabel, string text, bool isUser)
    {
        RoleLabel = roleLabel;
        _text = text;
        IsUser = isUser;
        Timestamp = DateTimeOffset.Now.ToString("HH:mm");
    }

    public string RoleLabel { get; }

    public bool IsUser { get; }

    public bool IsAssistant => !IsUser;

    public string Timestamp { get; }

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private bool _isStreaming;
}

public sealed class AiHistoryItem
{
    public AiHistoryItem(NestDeck.Core.AI.AiHistorySummary summary)
    {
        Summary = summary;
    }

    public NestDeck.Core.AI.AiHistorySummary Summary { get; }

    public Guid Id => Summary.ConversationId;

    public string Title => Summary.Title;

    public string HostLabel => Summary.HostId.HasValue ? "当前主机" : "通用对话";

    public string TimeLabel => Summary.LastActivityUtc.ToLocalTime().ToString("MM-dd HH:mm");
}

public sealed partial class SessionItem : ObservableObject
{
    public SessionItem(MobileSessionRecord record, bool isRecent)
    {
        Record = record;
        IsRecent = isRecent;
    }

    public MobileSessionRecord Record { get; }

    public bool IsRecent { get; }

    public string HostName => Record.Host.Name;

    public string ProtocolLabel => Record.ProtocolLabel;

    public bool IsRdp => string.Equals(ProtocolLabel, "RDP", StringComparison.OrdinalIgnoreCase);

    public bool IsSsh => !IsRdp;

    public string Status => IsRecent
        ? Record.ClosedUtc is { } closed
            ? $"已结束 {closed.ToLocalTime():HH:mm}"
            : "已结束"
        : Record.Runtime.StatusText;

    public string Detail => IsRecent
        ? NestDeck.Core.Hosts.HostProfileRules.FormatEndpoint(Record.Host)
        : Record.Runtime.DetailText;

    public string Duration
    {
        get
        {
            var end = Record.ClosedUtc ?? DateTimeOffset.UtcNow;
            var elapsed = end - Record.StartedUtc;
            return elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分"
                : $"{Math.Max(0, elapsed.Minutes)} 分 {Math.Max(0, elapsed.Seconds)} 秒";
        }
    }

    public void RefreshLive()
    {
        OnPropertyChanged(nameof(HostName));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(Duration));
    }
}
