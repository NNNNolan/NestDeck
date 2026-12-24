using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NestDeck.Core.Connections;

namespace NestDeck.Rdp;

/// <summary>
/// Identifies which RDP endpoint presented a certificate.
/// </summary>
public enum RdpCertificatePurpose
{
    Desktop = 1,
    Gateway = 2
}

/// <summary>
/// A user decision for one RDP certificate request.
/// </summary>
public enum RdpCertificateDecision
{
    /// <summary>Reject the connection.</summary>
    Reject = 0,

    /// <summary>Accept this certificate for the current connection only.</summary>
    AcceptOnce = 2,

    /// <summary>Remember this certificate for the endpoint and accept the connection.</summary>
    AcceptAndRemember = 3
}

/// <summary>
/// Asynchronously decides whether one RDP certificate is accepted.
/// Persistent decisions must be saved by the application before accepting the native connection.
/// </summary>
public delegate Task<RdpCertificateDecision> RdpCertificateVerifier(
    RdpCertificateRequest request,
    CancellationToken cancellationToken);

/// <summary>
/// Describes a certificate request without exposing its request id or raw PEM.
/// </summary>
public sealed class RdpCertificateRequest
{
    internal RdpCertificateRequest(
        RdpCertificateKind sourceKind,
        RdpCertificateFlags flags,
        RdpCertificatePurpose purpose,
        string host,
        int port,
        RdpCertificateEvidence evidence,
        string? previousFingerprint = null)
    {
        SourceKind = sourceKind;
        Flags = flags;
        Purpose = purpose;
        Host = host;
        Port = port;
        Evidence = evidence;
        PreviousFingerprint = previousFingerprint;
    }

    public RdpCertificateKind SourceKind { get; }

    public RdpCertificateFlags Flags { get; }

    public RdpCertificatePurpose Purpose { get; }

    public string Host { get; }

    public int Port { get; }

    public RdpCertificateEvidence Evidence { get; }

    public string? PreviousFingerprint { get; }
}

/// <summary>
/// Locally computed certificate facts. Text fields are untrusted display values.
/// </summary>
public sealed class RdpCertificateEvidence
{
    internal RdpCertificateEvidence(
        bool chainTrusted,
        bool hostnameMatches,
        string fingerprint,
        string subject,
        string issuer,
        string name,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter)
    {
        ChainTrusted = chainTrusted;
        HostnameMatches = hostnameMatches;
        Fingerprint = fingerprint;
        Subject = subject;
        Issuer = issuer;
        Name = name;
        NotBefore = notBefore;
        NotAfter = notAfter;
    }

    /// <summary>
    /// Gets whether the presented chain builds against the local system store.
    /// Revocation checks and AIA certificate downloads are disabled. Root certificate
    /// updates remain part of the Windows trust policy and are not controlled here.
    /// </summary>
    public bool ChainTrusted { get; }

    public bool HostnameMatches { get; }

    public string Fingerprint { get; }

    public string Subject { get; }

    public string Issuer { get; }

    public string Name { get; }

    public DateTimeOffset NotBefore { get; }

    public DateTimeOffset NotAfter { get; }
}

internal readonly record struct RdpCertificateRequestHeader(
    RdpCertificateKind SourceKind,
    RdpCertificateFlags Flags,
    RdpCertificatePurpose Purpose,
    string Host,
    int Port);

internal static class RdpCertificateInspection
{
    internal const int MaxChainCertificates = 16;
    internal const int MaxDisplayCharacters = 1024;

    private const int MaxCertificateBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static RdpCertificateRequestHeader ValidateEndpoint(
        RdpCertificatePurpose purpose,
        string host,
        int port,
        RdpConnectionPlan plan)
    {
        if (!Enum.IsDefined(purpose))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose), purpose, "The certificate purpose is not supported.");
        }

        if (string.IsNullOrWhiteSpace(host) || port == 0)
        {
            throw InvalidRequest("The RDP certificate endpoint is missing.");
        }

        NetworkEndpoint actual;
        NetworkEndpoint expected;
        try
        {
            actual = NetworkEndpoint.Create(host, port);
            if (purpose == RdpCertificatePurpose.Gateway)
            {
                if (plan.Gateway is null)
                {
                    throw InvalidRequest(
                        "A gateway certificate cannot be used for a direct RDP connection.");
                }

                expected = NetworkEndpoint.Create(plan.Gateway.Host, plan.Gateway.Port);
            }
            else
            {
                expected = NetworkEndpoint.Create(plan.Host, plan.Port);
            }
        }
        catch (ArgumentException exception)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Callback,
                "The RDP certificate endpoint is invalid.",
                innerException: exception);
        }

        if (!string.Equals(actual.Host, expected.Host, StringComparison.OrdinalIgnoreCase) ||
            actual.Port != expected.Port)
        {
            throw InvalidRequest("The RDP certificate endpoint does not match its purpose.");
        }

        return new RdpCertificateRequestHeader(
            RdpCertificateKind.Unknown,
            RdpCertificateFlags.Pem,
            purpose,
            actual.Host,
            actual.Port);
    }

    internal static byte[] GetLeafSha256Pin(ReadOnlySpan<byte> pem)
    {
        var text = DecodeAndValidatePem(pem, out _);
        var certificates = new X509Certificate2Collection();
        try
        {
            try
            {
                certificates.ImportFromPem(text);
            }
            catch (CryptographicException exception)
            {
                throw InvalidRequest(
                    "The RDP certificate PEM payload is invalid.",
                    exception);
            }

            if (certificates.Count == 0)
            {
                throw InvalidRequest("The RDP certificate chain is empty.");
            }

            return SHA256.HashData(certificates[0].RawData);
        }
        finally
        {
            foreach (X509Certificate2 certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    internal static RdpCertificateEvidence Inspect(
        ReadOnlySpan<byte> pem,
        string host)
    {
        var text = DecodeAndValidatePem(pem, out var expectedCount);
        var certificates = new X509Certificate2Collection();
        try
        {
            try
            {
                certificates.ImportFromPem(text);
            }
            catch (CryptographicException exception)
            {
                throw InvalidRequest(
                    "The RDP certificate PEM payload is invalid.",
                    exception);
            }

            if (certificates.Count == 0 ||
                certificates.Count != expectedCount ||
                certificates.Count > MaxChainCertificates)
            {
                throw InvalidRequest("The RDP certificate chain length is invalid.");
            }

            var leaf = certificates[0];
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.System;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            for (var index = 1; index < certificates.Count; index++)
            {
                chain.ChainPolicy.ExtraStore.Add(certificates[index]);
            }

            bool chainTrusted;
            try
            {
                chainTrusted = chain.Build(leaf) &&
                    chain.ChainStatus.All(
                        static value => value.Status == X509ChainStatusFlags.NoError);
            }
            catch (CryptographicException)
            {
                chainTrusted = false;
            }

            bool hostnameMatches;
            try
            {
                hostnameMatches = leaf.MatchesHostname(
                    host,
                    allowWildcards: true,
                    allowCommonName: false);
            }
            catch (CryptographicException)
            {
                hostnameMatches = false;
            }
            catch (ArgumentException)
            {
                hostnameMatches = false;
            }

            var name = leaf.GetNameInfo(X509NameType.SimpleName, forIssuer: false);

            return new RdpCertificateEvidence(
                chainTrusted,
                hostnameMatches,
                FormatSha256Fingerprint(leaf),
                NormalizeUntrustedText(leaf.Subject),
                NormalizeUntrustedText(leaf.Issuer),
                NormalizeUntrustedText(name),
                new DateTimeOffset(leaf.NotBefore.ToUniversalTime()),
                new DateTimeOffset(leaf.NotAfter.ToUniversalTime()));
        }
        finally
        {
            foreach (X509Certificate2 certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    internal static string NormalizeUntrustedText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var builder = new StringBuilder(Math.Min(value.Length, MaxDisplayCharacters));
        foreach (var rune in value.EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > MaxDisplayCharacters)
            {
                break;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is
                System.Globalization.UnicodeCategory.Control or
                System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or
                System.Globalization.UnicodeCategory.ParagraphSeparator)
            {
                builder.Append(' ');
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    internal static string FormatSha256Fingerprint(X509Certificate2 certificate)
    {
        var hash = SHA256.HashData(certificate.RawData);
        var hex = Convert.ToHexString(hash);
        var builder = new StringBuilder((hex.Length / 2 * 3) - 1);
        for (var index = 0; index < hex.Length; index += 2)
        {
            if (index > 0)
            {
                builder.Append(':');
            }

            builder.Append(hex, index, 2);
        }

        return builder.ToString();
    }

    private static string DecodeAndValidatePem(
        ReadOnlySpan<byte> pem,
        out int certificateCount)
    {
        if (pem.IsEmpty || pem.Length > MaxCertificateBytes)
        {
            throw InvalidRequest("The RDP certificate PEM payload is invalid.");
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(pem);
        }
        catch (DecoderFallbackException exception)
        {
            throw InvalidRequest(
                "The RDP certificate PEM payload is not valid UTF-8.",
                exception);
        }

        var offset = 0;
        var count = 0;
        while (offset < text.Length)
        {
            if (char.IsWhiteSpace(text[offset]))
            {
                offset++;
                continue;
            }

            var remaining = text.AsSpan(offset);
            if (!PemEncoding.TryFind(remaining, out var fields))
            {
                throw InvalidRequest("The RDP certificate PEM payload is invalid.");
            }

            var (start, length) = fields.Location.GetOffsetAndLength(remaining.Length);
            if (start != 0 ||
                !remaining[fields.Label].SequenceEqual("CERTIFICATE".AsSpan()))
            {
                throw InvalidRequest("The RDP certificate PEM payload is invalid.");
            }

            count++;
            if (count > MaxChainCertificates)
            {
                throw InvalidRequest("The RDP certificate chain length is invalid.");
            }

            offset += start + length;
        }

        if (count == 0)
        {
            throw InvalidRequest("The RDP certificate PEM payload is invalid.");
        }

        certificateCount = count;
        return text;
    }

    private static RdpBridgeException InvalidRequest(
        string message,
        Exception? innerException = null)
    {
        return new RdpBridgeException(
            RdpBridgeFailureKind.Callback,
            message,
            innerException: innerException);
    }
}
