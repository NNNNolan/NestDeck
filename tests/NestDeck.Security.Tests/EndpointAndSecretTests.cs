using NestDeck.Core.Connections;
using NestDeck.Core.Security;
using NestDeck.Security;

namespace NestDeck.Security.Tests;

[TestClass]
public sealed class EndpointAndSecretTests
{
    [TestMethod]
    public void NetworkEndpoint_NormalizesDnsCaseAndTrailingDot()
    {
        var endpoint = NetworkEndpoint.Create("  EXAMPLE.COM.  ", 22);

        Assert.AreEqual("example.com", endpoint.Host);
        Assert.AreEqual("example.com:22", endpoint.Authority);
    }

    [TestMethod]
    public void NetworkEndpoint_NormalizesBracketedIpv6()
    {
        var endpoint = NetworkEndpoint.Create("[2001:0DB8::1]", 2222);

        Assert.AreEqual("2001:db8::1", endpoint.Host);
        Assert.AreEqual("[2001:db8::1]:2222", endpoint.Authority);
    }

    [TestMethod]
    public void NetworkEndpoint_RejectsInvalidAuthorityParts()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NetworkEndpoint.Create("host", 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NetworkEndpoint.Create("host", 65536));
        Assert.ThrowsExactly<ArgumentException>(() => NetworkEndpoint.Create("user@host", 22));
        Assert.ThrowsExactly<ArgumentException>(() => NetworkEndpoint.Create("https://host", 22));
        Assert.ThrowsExactly<ArgumentException>(() => NetworkEndpoint.Create("host name", 22));
    }

    [TestMethod]
    public void SecretMaterial_HidesValueAndClearsOnDispose()
    {
        var secret = SecretMaterial.FromString("correct horse battery staple");

        Assert.AreEqual("[REDACTED]", secret.ToString());
        Assert.AreEqual("correct horse battery staple", secret.CopyAsString());

        secret.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => secret.CopyAsString());
    }

    [TestMethod]
    public void SensitiveTextRedactor_RemovesCredentialFormsAndAllowsRedactedText()
    {
        var redactor = new SensitiveTextRedactor();
        const string cookieValue = "browser-session-value";
        const string uriPassword = "dummy-uri-password";
        var apiKeyValue = string.Concat("test-api-", "key-value");
        var input =
            "password=hunter2 user=admin\n" +
            "Authorization: Bearer abc.def.ghi\n" +
            $"Cookie: session={cookieValue}\n" +
            $"https://alice:{uriPassword}@example.test/path\n" +
            $"api_key={apiKeyValue}";

        var result = redactor.Redact(input);

        Assert.IsTrue(result.CanSend);
        Assert.IsFalse(result.Text.Contains("hunter2", StringComparison.Ordinal));
        Assert.IsFalse(result.Text.Contains("abc.def.ghi", StringComparison.Ordinal));
        Assert.IsFalse(result.Text.Contains(cookieValue, StringComparison.Ordinal));
        Assert.IsFalse(result.Text.Contains(uriPassword, StringComparison.Ordinal));
        Assert.IsFalse(result.Text.Contains(apiKeyValue, StringComparison.Ordinal));
        Assert.IsTrue(redactor.Validate(result.Text).CanSend);
    }

    [TestMethod]
    public void SensitiveTextRedactor_RedactsDatabaseUrisAndPasswdPreservingOtherText()
    {
        var redactor = new SensitiveTextRedactor();
        var databaseUris = new[]
        {
            "postgres://synthetic-user:synthetic-db-password@db.example.test:5432/app?sslmode=require",
            "postgres://synthetic-user:synthetic-db-password'fragment@db.example.test:5432/app?sslmode=require",
            "postgresql://synthetic-user:synthetic-db-password@db.example.test:5432/app?sslmode=require",
            "postgresql://db.example.test/app?sslmode=require",
            "mysql://synthetic-user:synthetic-db-password@db.example.test:3306/app?tls=true",
            "mongodb://synthetic-user:synthetic-db-password@db.example.test:27017/app?retryWrites=true",
            "mongodb+srv://synthetic-user:synthetic-db-password@db.example.test/app?retryWrites=true",
            "redis://synthetic-user:synthetic-db-password@cache.example.test:6379/0",
            "rediss://synthetic-user:synthetic-db-password@cache.example.test:6379/0",
        };

        foreach (var uri in databaseUris)
        {
            Assert.IsFalse(redactor.Validate(uri).CanSend);
            var redacted = redactor.Redact(uri);
            Assert.IsTrue(redacted.CanSend);
            Assert.AreEqual(SensitiveTextRedactor.Replacement, redacted.Text);
            Assert.IsTrue(redactor.Validate(redacted.Text).CanSend);
            Assert.AreEqual(redacted.Text, redactor.Redact(redacted.Text).Text);
        }

        const string assignment = "passwd=synthetic-passwd-value";
        Assert.IsFalse(redactor.Validate(assignment).CanSend);
        var redactedAssignment = redactor.Redact(assignment);
        Assert.IsTrue(redactedAssignment.CanSend);
        Assert.AreEqual("passwd=" + SensitiveTextRedactor.Replacement, redactedAssignment.Text);
        Assert.IsTrue(redactor.Validate(redactedAssignment.Text).CanSend);
        Assert.AreEqual(redactedAssignment.Text, redactor.Redact(redactedAssignment.Text).Text);

        const string ordinary =
            "Date: Mon, 07 Dec 2026 12:34:56 GMT\n" +
            "https://example.test/items?date=2026-12-07\n" +
            "postgres, postgresql, mysql, mongodb, mongodb+srv, redis and rediss are database names.";
        var unchanged = redactor.Redact(ordinary);

        Assert.IsTrue(unchanged.CanSend);
        Assert.AreEqual(ordinary, unchanged.Text);
        Assert.IsTrue(redactor.Validate(ordinary).CanSend);
    }

    [TestMethod]
    public void SensitiveTextRedactor_RedactAndValidateAreIdempotentWithWhitespace()
    {
        var redactor = new SensitiveTextRedactor();
        var secretValue = string.Concat("cookie-", "value");
        var input = $"Cookie:\t  session={secretValue}\napi_key = \t {secretValue}";

        var first = redactor.Redact(input);
        var second = redactor.Redact(first.Text);

        Assert.IsTrue(first.CanSend);
        Assert.IsTrue(redactor.Validate(first.Text).CanSend);
        Assert.AreEqual(first.Text, second.Text);
        Assert.IsTrue(second.CanSend);
        Assert.IsFalse(second.Text.Contains(secretValue, StringComparison.Ordinal));
    }

    [TestMethod]
    public void SensitiveTextRedactor_RemovesQuotedJsonAssignmentsAndAllowsRedactedText()
    {
        var redactor = new SensitiveTextRedactor();
        var passwordValue = string.Concat("synthetic-", "password-value");
        var accessToken = string.Concat("synthetic-", "access-token");
        var clientSecret = string.Concat("synthetic-", "\\\"quoted\\\"", "-secret");
        var input =
            "{\"password\":\"" + passwordValue + "\"," +
            "\"access_token\":\"" + accessToken + "\"," +
            "\"client_secret\":\"" + clientSecret + "\"}";
        const string expected =
            "{\"password\":\"[已隐藏]\",\"access_token\":\"[已隐藏]\",\"client_secret\":\"[已隐藏]\"}";

        var original = redactor.Validate(input);
        var first = redactor.Redact(input);
        var second = redactor.Redact(first.Text);

        Assert.IsFalse(original.CanSend);
        Assert.IsTrue(first.CanSend);
        Assert.AreEqual(expected, first.Text);
        Assert.IsFalse(first.Text.Contains(passwordValue, StringComparison.Ordinal));
        Assert.IsFalse(first.Text.Contains(accessToken, StringComparison.Ordinal));
        Assert.IsFalse(first.Text.Contains(clientSecret, StringComparison.Ordinal));
        Assert.IsTrue(redactor.Validate(first.Text).CanSend);
        Assert.AreEqual(first.Text, second.Text);
        Assert.IsTrue(second.CanSend);

        const string disguisedMask =
            "{\"access_token\":\"[已隐藏]synthetic-tail\"}";
        var disguisedResult = redactor.Redact(disguisedMask);
        Assert.IsFalse(redactor.Validate(disguisedMask).CanSend);
        Assert.IsFalse(disguisedResult.Text.Contains("synthetic-tail", StringComparison.Ordinal));
        Assert.IsTrue(redactor.Validate(disguisedResult.Text).CanSend);
    }

    [TestMethod]
    public void SensitiveTextRedactor_RequiresCompleteCookieMasks()
    {
        var redactor = new SensitiveTextRedactor();
        var cookieTail = string.Concat("synthetic-", "cookie-tail");
        var setCookieTail = string.Concat("synthetic-", "set-cookie-tail");
        var input =
            "Cookie: [已隐藏]" + cookieTail + "\r\n" +
            "Set-Cookie: [REDACTED]" + setCookieTail + "; Path=/\r\n" +
            "Cookie:\t  [已隐藏]  \r\n" +
            "Set-Cookie: [REDACTED]\r\n";
        const string expected =
            "Cookie: [已隐藏]\r\n" +
            "Set-Cookie: [已隐藏]\r\n" +
            "Cookie:\t  [已隐藏]  \r\n" +
            "Set-Cookie: [REDACTED]\r\n";

        var original = redactor.Validate(input);
        var first = redactor.Redact(input);
        var second = redactor.Redact(first.Text);

        Assert.IsFalse(original.CanSend);
        Assert.IsTrue(first.CanSend);
        Assert.AreEqual(expected, first.Text);
        Assert.IsFalse(first.Text.Contains(cookieTail, StringComparison.Ordinal));
        Assert.IsFalse(first.Text.Contains(setCookieTail, StringComparison.Ordinal));
        Assert.IsTrue(redactor.Validate(first.Text).CanSend);
        Assert.AreEqual(first.Text, second.Text);
        Assert.IsTrue(second.CanSend);
    }

    [TestMethod]
    public void SensitiveTextRedactor_BlocksResidualSecretNextToMaskedFields()
    {
        var redactor = new SensitiveTextRedactor();
        var token = string.Concat("still-", "secret");

        var result = redactor.Validate(
            $"Cookie: [已隐藏]\npassword=[已隐藏]\nAuthorization: Bearer {token}");

        Assert.IsFalse(result.CanSend);
        Assert.IsNotNull(result.BlockReason);
    }

    [TestMethod]
    public void SensitiveTextRedactor_RejectsIncompletePrivateKey()
    {
        var redactor = new SensitiveTextRedactor();

        var privateKeyHeader = string.Concat("-----BEGIN OPENSSH PRIVATE ", "KEY-----");
        var result = redactor.Redact(privateKeyHeader);

        Assert.IsFalse(result.CanSend);
        Assert.AreEqual(string.Empty, result.Text);
        Assert.IsNotNull(result.BlockReason);
    }

    [TestMethod]
    public void SensitiveTextRedactor_RemovesAnsiButRejectsUnrecognizedEscape()
    {
        var redactor = new SensitiveTextRedactor();

        var clean = redactor.Redact("before\u001b[31mred\u001b[0m after");
        var blocked = redactor.Redact("before\u001bunexpected");

        Assert.AreEqual("beforered after", clean.Text);
        Assert.IsTrue(clean.CanSend);
        Assert.IsFalse(blocked.CanSend);
    }

    [TestMethod]
    public void SensitiveTextRedactor_ValidatorBlocksUnredactedSecretsAndBinary()
    {
        var redactor = new SensitiveTextRedactor();

        Assert.IsFalse(redactor.Validate("Authorization: Bearer secret-token").CanSend);
        Assert.IsFalse(redactor.Validate("prefix\0suffix").CanSend);
        Assert.IsTrue(redactor.Validate("Run `grep password file` and explain it.").CanSend);
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    public void SensitiveTextRedactor_RedactsKnownTokenPrefixes(
        int sampleIndex)
    {
        var redactor = new SensitiveTextRedactor();
        var token = KnownTokenSamples[sampleIndex];

        Assert.IsFalse(redactor.Validate(token).CanSend);
        var redacted = redactor.Redact(token);
        Assert.IsTrue(redacted.CanSend);
        Assert.IsTrue(
            string.Equals(
                redacted.Text,
                SensitiveTextRedactor.Replacement,
                StringComparison.Ordinal),
            "Redaction did not replace the complete token.");
        Assert.IsTrue(redactor.Validate(redacted.Text).CanSend);
        Assert.IsTrue(
            string.Equals(
                redacted.Text,
                redactor.Redact(redacted.Text).Text,
                StringComparison.Ordinal),
            "Redaction was not idempotent.");
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    public void SensitiveTextRedactor_DoesNotRedactShortTokenLikeIdentifiers(
        int sampleIndex)
    {
        var redactor = new SensitiveTextRedactor();
        var identifier = ShortTokenIdentifiers[sampleIndex];

        var result = redactor.Redact(identifier);
        Assert.IsTrue(result.CanSend);
        Assert.IsTrue(
            string.Equals(identifier, result.Text, StringComparison.Ordinal),
            "A short token-like identifier was changed.");
        Assert.IsTrue(redactor.Validate(identifier).CanSend);
    }

    [TestMethod]
    public void RedactForLog_NeverReturnsTheSecret()
    {
        var redactor = new SensitiveTextRedactor();
        var exception = new InvalidOperationException("password=hunter2");

        var text = redactor.RedactForLog(exception);

        Assert.IsFalse(text.Contains("hunter2", StringComparison.Ordinal));
    }

    private static readonly string[] KnownTokenSamples =
    [
        "AIzaSyntheticAiPlatformToken00001-",
        "github_pat_synthetic_token_0001-",
        "glpat-synthetic_token_0001-",
        "gsk_synthetic_token_0001-",
        "xai_synthetic_token_0001-",
        "hf_synthetic_token_0001-",
        "ASIASYNTHETICTOKEN00",
    ];

    private static readonly string[] ShortTokenIdentifiers =
    [
        "AIzaShort",
        "github_pat_short",
        "glpat-short",
        "gsk_short",
        "xai_short",
        "hf_short",
        "ASIASHORT",
    ];
}
