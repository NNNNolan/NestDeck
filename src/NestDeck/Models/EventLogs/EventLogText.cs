using System.Globalization;
using NestDeck.Core.Events;
using NestDeck.Resources;

namespace NestDeck.Models.EventLogs;

internal static class EventLogText
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-Hans");

    private static readonly string Vocabulary = BuildVocabulary();

    public static string Category(EventCategory category, CultureInfo culture)
    {
        return Strings.Get(category switch
        {
            EventCategory.Connection => "EventCategoryConnection",
            EventCategory.HostTrust => "EventCategoryHostTrust",
            EventCategory.Authentication => "EventCategoryAuthentication",
            EventCategory.Sftp => "EventCategorySftp",
            EventCategory.SftpTransfer => "EventCategorySftpTransfer",
            EventCategory.AiOperation => "EventCategoryAiOperation",
            _ => throw new ArgumentOutOfRangeException(
                nameof(category),
                category,
                "Unsupported event category."),
        }, culture);
    }

    public static string Stage(EventStage stage, CultureInfo culture)
    {
        return Strings.Get(stage switch
        {
            EventStage.Succeeded => "EventStageSucceeded",
            EventStage.Failed => "EventStageFailed",
            EventStage.Cancelled => "EventStageCancelled",
            EventStage.Denied => "EventStageDenied",
            EventStage.Unknown => "EventStageUnknown",
            _ => throw new ArgumentOutOfRangeException(
                nameof(stage),
                stage,
                "Unsupported event stage."),
        }, culture);
    }

    public static string FailureReason(
        EventFailureReason reason,
        CultureInfo culture)
    {
        return Strings.Get(reason switch
        {
            EventFailureReason.Network => "EventFailureNetwork",
            EventFailureReason.Timeout => "EventFailureTimeout",
            EventFailureReason.Authentication => "EventFailureAuthentication",
            EventFailureReason.HostKeyRejected => "EventFailureHostKeyRejected",
            EventFailureReason.HostKeyUnavailable => "EventFailureHostKeyUnavailable",
            EventFailureReason.PrivateKey => "EventFailurePrivateKey",
            EventFailureReason.Protocol => "EventFailureProtocol",
            EventFailureReason.Configuration => "EventFailureConfiguration",
            EventFailureReason.Disconnected => "EventFailureDisconnected",
            EventFailureReason.Unknown => "EventFailureUnknown",
            _ => throw new ArgumentOutOfRangeException(
                nameof(reason),
                reason,
                "Unsupported event failure reason."),
        }, culture);
    }

    public static string Event(EventLogEntry entry, CultureInfo culture)
    {
        var label = Format(
            culture,
            "EventLogLabelFormat",
            Category(entry.Category, culture),
            Stage(entry.Stage, culture));
        return entry.FailureReason is { } reason
            ? Format(
                culture,
                "EventLogReasonFormat",
                label,
                FailureReason(reason, culture))
            : label;
    }

    public static string Protocol(EventProtocol protocol) => protocol switch
    {
        EventProtocol.Ssh => "SSH",
        EventProtocol.Rdp => "RDP",
        EventProtocol.Sftp => "SFTP",
        EventProtocol.Telnet => "Telnet",
        EventProtocol.Serial => "Serial",
        EventProtocol.Local => "Local",
        EventProtocol.Vnc => "VNC",
        _ => throw new ArgumentOutOfRangeException(
            nameof(protocol),
            protocol,
            "Unsupported event protocol."),
    };

    public static string NoHost(CultureInfo culture)
    {
        return Strings.Get("EventLogNoHost", culture);
    }

    public static string UnknownHost(CultureInfo culture)
    {
        return Strings.Get("EventLogUnknownHost", culture);
    }

    public static string BuildSearchText(
        EventLogEntry entry,
        string hostName,
        bool hasHost,
        bool hostKnown)
    {
        var values = new List<string>
        {
            Event(entry, English),
            Event(entry, Chinese),
            Category(entry.Category, English),
            Category(entry.Category, Chinese),
            Stage(entry.Stage, English),
            Stage(entry.Stage, Chinese),
            entry.FailureReason is { } reason
                ? FailureReason(reason, English)
                : string.Empty,
            entry.FailureReason is { } localizedReason
                ? FailureReason(localizedReason, Chinese)
                : string.Empty,
            ProtocolSearchText(entry.Protocol),
            hostName,
        };
        if (!hasHost)
        {
            values.Add(NoHost(English));
            values.Add(NoHost(Chinese));
        }
        else if (!hostKnown)
        {
            values.Add(UnknownHost(English));
            values.Add(UnknownHost(Chinese));
        }

        return string.Join('\n', values);
    }

    public static bool Matches(
        string searchText,
        string query)
    {
        var terms = Terms(query);
        return terms.Length == 0 ||
               terms.All(term =>
                   searchText.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    public static bool MatchesEventVocabulary(string term)
    {
        return Vocabulary.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    public static string[] Terms(string? query)
    {
        return (query ?? string.Empty).Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries |
            StringSplitOptions.TrimEntries);
    }

    private static string ProtocolSearchText(EventProtocol protocol) => protocol switch
    {
        EventProtocol.Ssh => "SSH secure shell 安全外壳",
        EventProtocol.Rdp => "RDP remote desktop 远程桌面",
        EventProtocol.Sftp => "SFTP file transfer 文件传输",
        EventProtocol.Telnet => "Telnet 终端",
        EventProtocol.Serial => "Serial serial port 串口",
        EventProtocol.Local => "Local shell 本地终端",
        EventProtocol.Vnc => "VNC remote framebuffer 远程桌面",
        _ => string.Empty,
    };

    private static string BuildVocabulary()
    {
        var values = new List<string>();
        foreach (var category in Enum.GetValues<EventCategory>())
        {
            values.Add(Category(category, English));
            values.Add(Category(category, Chinese));
        }

        foreach (var stage in Enum.GetValues<EventStage>())
        {
            values.Add(Stage(stage, English));
            values.Add(Stage(stage, Chinese));
        }

        foreach (var reason in Enum.GetValues<EventFailureReason>())
        {
            values.Add(FailureReason(reason, English));
            values.Add(FailureReason(reason, Chinese));
        }

        foreach (var protocol in Enum.GetValues<EventProtocol>())
        {
            values.Add(Protocol(protocol));
            values.Add(ProtocolSearchText(protocol));
        }

        values.Add(NoHost(English));
        values.Add(NoHost(Chinese));
        values.Add(UnknownHost(English));
        values.Add(UnknownHost(Chinese));
        return string.Join('\n', values);
    }

    private static string Format(
        CultureInfo culture,
        string key,
        params object?[] arguments)
    {
        return string.Format(
            culture,
            Strings.Get(key, culture),
            arguments);
    }
}
