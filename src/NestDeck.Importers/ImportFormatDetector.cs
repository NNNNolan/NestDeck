using NestDeck.Core.Importing;

namespace NestDeck.Importers;

internal static class ImportFormatDetector
{
    public static ImportFormat Detect(string text, string fileName)
    {
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        var lowerName = fileName.ToLowerInvariant();

        if (trimmed.StartsWith("Windows Registry Editor", StringComparison.Ordinal) ||
            trimmed.StartsWith("REGEDIT4", StringComparison.Ordinal) ||
            LooksLikePuttySessions(text))
        {
            return ImportFormat.PuTTY;
        }

        if (text.Contains("\"format\"", StringComparison.Ordinal) &&
            text.Contains("motty-host-catalog", StringComparison.Ordinal))
        {
            return ImportFormat.Motty;
        }

        if (trimmed.StartsWith('[') &&
            text.Contains("\"Protocol\"", StringComparison.Ordinal) &&
            text.Contains("\"ClassVersion\"", StringComparison.Ordinal))
        {
            return ImportFormat.OneRemoteJson;
        }

        if (LooksLikeMobaXterm(text))
        {
            return ImportFormat.MobaXterm;
        }

        if (text.Contains("S:\"Hostname\"=", StringComparison.Ordinal) ||
            text.Contains("S:\"Protocol Name\"=", StringComparison.Ordinal))
        {
            return ImportFormat.SecureCrt;
        }

        if (lowerName.EndsWith(".xsh", StringComparison.Ordinal) &&
            text.Contains("[CONNECTION]", StringComparison.OrdinalIgnoreCase))
        {
            return ImportFormat.Xshell;
        }

        if (trimmed.StartsWith('{') &&
            (lowerName.EndsWith(SessionFolderImporter.FinalShellSuffix, StringComparison.Ordinal) ||
             (text.Contains("\"host\"", StringComparison.Ordinal) &&
              text.Contains("\"user_name\"", StringComparison.Ordinal))))
        {
            return ImportFormat.FinalShell;
        }

        if ((lowerName.EndsWith(".yaml", StringComparison.Ordinal) ||
             lowerName.EndsWith(".yml", StringComparison.Ordinal)) &&
            HasTopLevelTrueValue(trimmed, "encrypted"))
        {
            return ImportFormat.Tabby;
        }

        if (text.Contains("profiles:", StringComparison.OrdinalIgnoreCase) &&
            (lowerName.EndsWith(".yaml", StringComparison.Ordinal) ||
             lowerName.EndsWith(".yml", StringComparison.Ordinal) ||
             text.Contains("type: ssh", StringComparison.OrdinalIgnoreCase)))
        {
            return ImportFormat.Tabby;
        }

        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (firstLine.Contains("Hostname/IP", StringComparison.OrdinalIgnoreCase) &&
            firstLine.Contains("Protocol", StringComparison.OrdinalIgnoreCase) &&
            firstLine.Contains("ProxyJump", StringComparison.OrdinalIgnoreCase))
        {
            return ImportFormat.Netcatty;
        }

        if (lowerName.EndsWith(".csv", StringComparison.Ordinal) ||
            firstLine.Contains(',') && LooksLikeCsvHeader(firstLine))
        {
            return ImportFormat.Csv;
        }

        if (LooksLikeOpenSsh(text) || string.Equals(fileName, "config", StringComparison.OrdinalIgnoreCase))
        {
            return ImportFormat.OpenSsh;
        }

        throw new ImportFormatException(
            "format-unknown",
            "无法识别导入格式",
            new ImportSourceLocation(fileName));
    }

    private static bool LooksLikeCsvHeader(string line)
    {
        var cells = line
            .Split(',')
            .Select(cell => cell.Trim().Trim('"').ToLowerInvariant())
            .ToArray();
        var addressHeaders = new HashSet<string>
        {
            "host", "hostname", "address", "ip", "server", "hostname/ip", "主机", "地址", "主机地址", "ip地址", "服务器"
        };
        return cells.Any(addressHeaders.Contains);
    }

    private static bool LooksLikePuttySessions(string text)
    {
        return text.Contains(
            @"\Software\SimonTatham\PuTTY\Sessions",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeMobaXterm(string text)
    {
        var inBookmarks = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '[')
            {
                inBookmarks = MobaXtermImporter.IsBookmarksSection(line);
                continue;
            }

            if (!inBookmarks)
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var value = line[(separator + 1)..].Trim();
            if (!MobaXtermImporter.TryGetSessionFields(value, out var fields))
            {
                continue;
            }

            if (fields.Length > 0 &&
                int.TryParse(fields[0].Trim(), out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTopLevelTrueValue(string text, string key)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            var separator = line.IndexOf(':');
            if (separator <= 0 ||
                !line[..separator].Trim().Equals(
                    key,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[(separator + 1)..]
                .Split('#', 2)[0]
                .Trim()
                .Trim('"', '\'');
            if (bool.TryParse(value, out var parsed) && parsed)
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeOpenSsh(string text)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("Host ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Match ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Include ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
