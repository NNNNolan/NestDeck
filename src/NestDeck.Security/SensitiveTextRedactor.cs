using System.Text.RegularExpressions;
using NestDeck.Core.Security;

namespace NestDeck.Security;

public sealed record RedactionResult(string Text, bool CanSend, string? BlockReason)
{
    public static RedactionResult Blocked(string text, string reason) => new(text, false, reason);
}

public sealed partial class SensitiveTextRedactor : IOutboundTextValidator
{
    public const string Replacement = "[已隐藏]";

    public RedactionResult Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return new RedactionResult(string.Empty, true, null);
        }

        if (input.Contains('\0'))
        {
            return RedactionResult.Blocked(string.Empty, "Content contains binary data.");
        }

        try
        {
            var text = AnsiCsi().Replace(input, string.Empty);
            text = AnsiOsc().Replace(text, string.Empty);
            if (text.Contains('\u001b'))
            {
                return RedactionResult.Blocked(string.Empty, "Content contains an unrecognized terminal control sequence.");
            }

            text = PrivateKeyBlock().Replace(text, Replacement);
            if (PrivateKeyBegin().IsMatch(text))
            {
                return RedactionResult.Blocked(string.Empty, "Content contains an incomplete private key.");
            }

            text = AuthorizationHeader().Replace(text, "$1" + Replacement);
            text = CookieHeader().Replace(text, RedactCookieHeader);
            text = UriCredentials().Replace(text, "$1" + Replacement + "@");
            text = DatabaseConnectionUri().Replace(text, Replacement);
            text = SecretAssignment().Replace(text, RedactAssignment);
            text = JsonWebToken().Replace(text, Replacement);
            text = KnownToken().Replace(text, Replacement);

            return new RedactionResult(text, true, null);
        }
        catch (RegexMatchTimeoutException)
        {
            return RedactionResult.Blocked(string.Empty, "Content could not be redacted safely.");
        }
    }

    public OutboundSafetyResult Validate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains('\0'))
        {
            return OutboundSafetyResult.Block("Content contains binary data.");
        }

        try
        {
            if (PrivateKeyBegin().IsMatch(text) ||
                AuthorizationHeader().IsMatch(text) ||
                ContainsUnmaskedCookieHeader(text) ||
                UriCredentials().IsMatch(text) ||
                DatabaseConnectionUri().IsMatch(text) ||
                ContainsUnmaskedSecretAssignment(text) ||
                JsonWebToken().IsMatch(text) ||
                KnownToken().IsMatch(text))
            {
                return OutboundSafetyResult.Block("Content still contains a credential or secret.");
            }

            return OutboundSafetyResult.Allow;
        }
        catch (RegexMatchTimeoutException)
        {
            return OutboundSafetyResult.Block("Content could not be validated safely.");
        }
    }

    public string RedactForLog(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var redacted = Redact(exception.Message);
        return redacted.CanSend
            ? $"{exception.GetType().Name}: {redacted.Text}"
            : $"{exception.GetType().Name}: [内容已抑制]";
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AnsiCsi();

    [GeneratedRegex(@"\x1B\].*?(?:\x07|\x1B\\)", RegexOptions.CultureInvariant | RegexOptions.Singleline, 1000)]
    private static partial Regex AnsiOsc();

    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY-----[\s\S]*?-----END (?:[A-Z0-9]+ )?PRIVATE KEY-----", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PrivateKeyBlock();

    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY-----", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PrivateKeyBegin();

    [GeneratedRegex(@"(?im)\b((?:proxy-)?authorization\s*:\s*)(?:bearer|basic|digest|negotiate)\s+[^\r\n]+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"(?im)\b(?<prefix>(?:set-)?cookie\s*:\s*)(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CookieHeader();

    [GeneratedRegex(@"(?i)\b(https?://)(?!\[已隐藏\]@|\[REDACTED\]@)[^/\s:@]+(?::[^/\s@]*)?@", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UriCredentials();

    [GeneratedRegex(@"(?i)\b(?:postgres(?:ql)?|mysql|mongodb(?:\+srv)?|rediss?)://[^\s""]+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DatabaseConnectionUri();

    [GeneratedRegex(@"(?im)(?<keyQuote>[""']?)\b(?<key>passwd|pass(?:word|phrase)?|pwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|refresh[_-]?token|token|private[_-]?key)\k<keyQuote>(?<separator>\s*[:=]\s*)(?:""(?<doubleValue>(?:\\.|[^""\\\r\n])*)""|'(?<singleValue>(?:\\.|[^'\\\r\n])*)'|(?<bareValue>[^\s,;]+))", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecretAssignment();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex JsonWebToken();

    private const string KnownTokenPattern =
        """\b(?:sk-(?:ant-)?[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])""" +
        """|gh[pousr]_[A-Za-z0-9]{20,}\b""" +
        """|xox[baprs]-[A-Za-z0-9-]{10,}(?![A-Za-z0-9-])""" +
        """|(?:github_pat_|glpat-|gsk_|xai_|hf_)[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])""" +
        """|AIza[A-Za-z0-9_-]{30,}(?![A-Za-z0-9_-])""" +
        """|(?:AKIA|ASIA)[0-9A-Z]{16}\b)""";

    [GeneratedRegex(KnownTokenPattern, RegexOptions.CultureInvariant, 1000)]
    private static partial Regex KnownToken();

    private static bool ContainsUnmaskedCookieHeader(string text)
    {
        foreach (Match match in CookieHeader().Matches(text))
        {
            if (!IsMasked(match.Groups["value"].Value))
            {
                return true;
            }
        }

        return false;
    }

    private static string RedactCookieHeader(Match match)
    {
        return IsMasked(match.Groups["value"].Value)
            ? match.Value
            : match.Groups["prefix"].Value + Replacement;
    }

    private static bool ContainsUnmaskedSecretAssignment(string text)
    {
        foreach (Match match in SecretAssignment().Matches(text))
        {
            if (!IsMaskedValue(match))
            {
                return true;
            }
        }

        return false;
    }

    private static string RedactAssignment(Match match)
    {
        if (IsMaskedValue(match))
        {
            return match.Value;
        }

        var quote = match.Groups["doubleValue"].Success
            ? "\""
            : match.Groups["singleValue"].Success
                ? "'"
                : string.Empty;
        var keyQuote = match.Groups["keyQuote"].Value;
        return keyQuote +
               match.Groups["key"].Value +
               keyQuote +
               match.Groups["separator"].Value +
               quote +
               Replacement +
               quote;
    }

    private static bool IsMaskedValue(Match match)
    {
        return IsMasked(GetAssignmentValue(match));
    }

    private static bool IsMasked(string value)
    {
        var trimmed = value.Trim();
        return string.Equals(trimmed, Replacement, StringComparison.Ordinal) ||
               string.Equals(trimmed, "[REDACTED]", StringComparison.Ordinal);
    }

    private static string GetAssignmentValue(Match match)
    {
        if (match.Groups["doubleValue"].Success)
        {
            return match.Groups["doubleValue"].Value;
        }

        return match.Groups["singleValue"].Success
            ? match.Groups["singleValue"].Value
            : match.Groups["bareValue"].Value;
    }
}
