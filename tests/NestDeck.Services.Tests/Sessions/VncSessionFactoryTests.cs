using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Hosts;
using NestDeck.Services.Sessions;
using NestDeck.Services.Tests.Fakes;
using NestDeck.Vnc;
using NestDeck.Protocols.Vnc;

namespace NestDeck.Services.Tests.Sessions;

[TestClass]
public sealed class VncSessionFactoryTests
{
    [TestMethod]
    public async Task Loopback_Rfb38_ExchangesFramesInputAndClipboardUntilServerCloses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var host = CreateLoopbackHost(listener);
        using var fixture = new FactoryFixture(host);
        var factory = new VncSessionFactory(fixture.Hosts);
        var interaction = new RecordingInteraction();
        var connecting = factory.ConnectAsync(host, interaction, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var stream = server.GetStream();

        async Task<byte[]> ReadAsync(int count)
        {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes, ct);
            return bytes;
        }

        async Task ExpectAsync(params byte[] expected) =>
            CollectionAssert.AreEqual(expected, await ReadAsync(expected.Length));

        var version = "RFB 003.008\n"u8.ToArray();
        await stream.WriteAsync(version, ct);
        await ExpectAsync(version);
        await stream.WriteAsync(new byte[] { 1, 1 }, ct); // Security type None
        await ExpectAsync(1);
        await stream.WriteAsync(new byte[4], ct);
        await ExpectAsync(0); // Exclusive session
        byte[] pixelFormat = [32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0];
        byte[] serverInit = [0, 2, 0, 1, .. pixelFormat, 0, 0, 0, 3, .. "Lab"u8];
        await stream.WriteAsync(serverInit, ct);
        await using var session = await connecting;
        Assert.AreEqual(new VncSessionInfo("3.8", "None", "Lab", false), session.Info);
        Assert.AreEqual(0, interaction.CredentialRequests.Count);
        await ExpectAsync([0, 0, 0, 0, .. pixelFormat]);
        var header = await ReadAsync(4);
        Assert.AreEqual((byte)2, header[0]); // SetEncodings
        var encodings = await ReadAsync(4 * BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)));
        Assert.AreEqual(0, BinaryPrimitives.ReadInt32BigEndian(encodings.AsSpan(4))); // Raw after CopyRect
        await ExpectAsync(3, 0, 0, 0, 0, 0, 0, 2, 0, 1);

        using var frames = new SemaphoreSlim(0);
        session.FrameAvailable += () => frames.Release();
        var pixels = new byte[8];
        byte[] first = [0, 0, 0, 1, 0, 0, 0, 0, 0, 2, 0, 1, 0, 0, 0, 0, 1, 2, 3, 0, 4, 5, 6, 0];
        await stream.WriteAsync(first, ct);
        await frames.WaitAsync(ct);
        var frame = session.CopyFrame(pixels, 8, 2, 1, full: true);
        Assert.AreEqual(new VncRegion(0, 0, 2, 1), frame.Changed);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }, pixels);
        await ExpectAsync(3, 1, 0, 0, 0, 0, 0, 2, 0, 1);

        byte[] second = [0, 0, 0, 1, 0, 1, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 7, 8, 9, 0];
        await stream.WriteAsync(second, ct);
        await frames.WaitAsync(ct);
        frame = session.CopyFrame(pixels, 8, 2, 1);
        Assert.AreEqual(new VncRegion(1, 0, 1, 1), frame.Changed);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 255, 7, 8, 9, 255 }, pixels);
        await ExpectAsync(3, 1, 0, 0, 0, 0, 0, 2, 0, 1);

        await session.KeyAsync('a', 0x1e, true, ct);
        await session.KeyAsync('a', 0x1e, false, ct);
        await session.PointerAsync(VncButtons.Left, 1, 0, ct);
        await ExpectAsync(4, 1, 0, 0, 0, 0, 0, 97, 4, 0, 0, 0, 0, 0, 0, 97);
        await ExpectAsync(5, 1, 0, 1, 0, 0);

        var clipboard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ClipboardReceived += text => clipboard.TrySetResult(text);
        await session.SendClipboardAsync("hi", ct);
        await ExpectAsync(6, 0, 0, 0, 0, 0, 0, 2, 104, 105);
        await stream.WriteAsync(new byte[] { 3, 0, 0, 0, 0, 0, 0, 2, 111, 107 }, ct);
        Assert.AreEqual("ok", await clipboard.Task.WaitAsync(ct));

        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += error => closed.TrySetResult(error);
        server.Client.Shutdown(SocketShutdown.Send);
        Assert.IsNull(await closed.Task.WaitAsync(ct));
        Assert.IsFalse(session.IsConnected);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Loopback_SilentHandshake_SeparatesCancellationFromTimeoutAndClosesSocket(bool cancel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var host = CreateLoopbackHost(listener);
        using var fixture = new FactoryFixture(host);
        var factory = new VncSessionFactory(fixture.Hosts,
            cancel ? VncConnector.Instance : new VncConnector(TimeSpan.FromSeconds(1)));
        var connecting = factory.ConnectAsync(host, new RecordingInteraction(), attempt.Token).AsTask();
        using var server = await listener.AcceptTcpClientAsync(timeout.Token);
        if (cancel)
        {
            await attempt.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => connecting);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<HostConnectionException>(() => connecting);
            Assert.AreEqual(HostConnectionError.Timeout, error.Error);
        }

        Assert.AreEqual(0, await server.GetStream().ReadAsync(new byte[1], timeout.Token));
    }

    private static HostProfile CreateLoopbackHost(TcpListener listener) =>
        CreateHost(new VncOptions
        {
            Encoding = NestDeck.Core.Hosts.VncEncodingPreference.Raw,
            Shared = false
        }) with
        {
            Address = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)listener.LocalEndpoint).Port
        };

    [TestMethod]
    [DataRow(VncSecurityMode.Auto, VncSecurity.Auto)]
    [DataRow(VncSecurityMode.VeNCrypt, VncSecurity.VeNCrypt)]
    public async Task NegotiatedSecurity_WithoutAuthentication_DoesNotPromptForCredential(
        VncSecurityMode mode,
        VncSecurity expectedSecurity)
    {
        var host = CreateHost(new VncOptions { Security = mode });
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction(
            (_, _) => throw new AssertFailedException(
                "An unauthenticated VNC server must not prompt for a password."));
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        var connected = await fixture.Factory.ConnectAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(0, interaction.CredentialRequests.Count);
        Assert.AreEqual(1, fixture.Connector.Attempts.Count);
        Assert.AreEqual(string.Empty, fixture.Connector.Attempts[0].Password);
        Assert.AreEqual(expectedSecurity, fixture.Connector.Attempts[0].Security);
    }

    [TestMethod]
    public async Task AutoSecurity_PinnedCertificate_RequiresTlsBeforeFirstAttempt()
    {
        var pin = RandomNumberGenerator.GetBytes(32);
        var host = CreateHost(new VncOptions { CertificateSha256 = Convert.ToHexString(pin) });
        using var fixture = new FactoryFixture(host);
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(new FakeVncSession()));

        await fixture.Factory.ConnectAsync(host, new RecordingInteraction(), CancellationToken.None);

        var attempt = fixture.Connector.Attempts.Single();
        Assert.AreEqual(VncSecurity.VeNCrypt, attempt.Security);
        CollectionAssert.AreEqual(pin, attempt.CertificatePin);
    }

    [TestMethod]
    [DataRow(VncSecurityMode.Auto, "")]
    [DataRow(VncSecurityMode.VeNCrypt, "operator")]
    [DataRow(VncSecurityMode.AppleRemoteDesktop, "")]
    public async Task UsernameAuthentication_OnlyRequestsMissingValues(
        VncSecurityMode mode,
        string username)
    {
        var host = CreateHost(new VncOptions { Security = mode }) with { Username = username };
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction((request, _) =>
            ValueTask.FromResult<VncCredentials?>(new VncCredentials(
                request.UsernameRequired ? "operator" : null,
                SecretMaterial.FromString("desktop-secret"))));
        if (mode != VncSecurityMode.AppleRemoteDesktop)
        {
            fixture.Connector.Enqueue(_ => Task.FromException<IVncSession>(
                new VncAuthenticationException(null, credentialsMissing: true, usernameRequired: true)));
        }

        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(new FakeVncSession()));
        await fixture.Factory.ConnectAsync(host, interaction, CancellationToken.None);

        var request = interaction.CredentialRequests.Single();
        Assert.AreEqual(username.Length == 0, request.UsernameRequired);
        Assert.IsTrue(request.PasswordRequired);
        Assert.AreEqual("operator", fixture.Connector.Attempts[^1].Username);
        Assert.AreEqual("desktop-secret", fixture.Connector.Attempts[^1].Password);
        Assert.AreEqual(username, host.Username);
    }

    [TestMethod]
    public async Task AutoSecurity_UsernameMissing_RetainsStoredPassword()
    {
        var id = Guid.NewGuid();
        var host = CreateHost(
            strategy: CredentialStrategy.StoredReference,
            reference: HostSecretReferences.CreateVncLogin(id, Guid.NewGuid()).Value) with { Id = id };
        var store = new RecordingSecretStore
        {
            Handler = (_, _) => ValueTask.FromResult<SecretMaterial?>(SecretMaterial.FromString("stored-secret"))
        };
        using var fixture = new FactoryFixture(host, store);
        var interaction = new RecordingInteraction((_, _) =>
            ValueTask.FromResult<VncCredentials?>(new VncCredentials("operator", null)));
        fixture.Connector.Enqueue(_ => Task.FromException<IVncSession>(
            new VncAuthenticationException(null, credentialsMissing: true, usernameRequired: true)));
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(new FakeVncSession()));

        await fixture.Factory.ConnectAsync(host, interaction, CancellationToken.None);

        var request = interaction.CredentialRequests.Single();
        Assert.IsTrue(request.UsernameRequired);
        Assert.IsFalse(request.PasswordRequired);
        Assert.AreEqual(1, store.ResolveCalls);
        Assert.AreEqual("operator", fixture.Connector.Attempts[1].Username);
        Assert.AreEqual("stored-secret", fixture.Connector.Attempts[1].Password);
    }

    [TestMethod]
    public async Task NoneSecurity_DoesNotPromptForCredential()
    {
        var host = CreateHost(new VncOptions { Security = VncSecurityMode.None });
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction(
            (_, _) => throw new AssertFailedException(
                "Security=None must not prompt for a password."));
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        var connected = await fixture.Factory.ConnectAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(0, interaction.CredentialRequests.Count);
        Assert.AreEqual(1, fixture.Connector.Attempts.Count);
        Assert.AreEqual(string.Empty, fixture.Connector.Attempts[0].Password);
        Assert.AreEqual(VncSecurity.None, fixture.Connector.Attempts[0].Security);
    }

    [TestMethod]
    public async Task AutoSecurity_CredentialsMissing_PromptsAndRetriesWithSecret()
    {
        var host = CreateHost(new VncOptions { Security = VncSecurityMode.Auto });
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction((_, _) => PasswordResponse("desktop-secret"));
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncAuthenticationException(null, credentialsMissing: true)));
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        var connected = await fixture.Factory.ConnectAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(1, interaction.CredentialRequests.Count);
        Assert.IsNull(interaction.CredentialRequests[0].StoreError);
        Assert.IsFalse(interaction.CredentialRequests[0].ReferenceMissing);
        Assert.AreEqual(2, fixture.Connector.Attempts.Count);
        Assert.AreEqual(string.Empty, fixture.Connector.Attempts[0].Password);
        Assert.AreEqual("desktop-secret", fixture.Connector.Attempts[1].Password);
    }

    [TestMethod]
    public async Task AutoSecurity_CredentialRetryFailure_DoesNotPromptRepeatedly()
    {
        var host = CreateHost(new VncOptions { Security = VncSecurityMode.Auto });
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction((_, _) => PasswordResponse("desktop-secret"));
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncAuthenticationException(null, credentialsMissing: true)));
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncAuthenticationException(null, credentialsMissing: true)));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                interaction,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Authentication, exception.Error);
        Assert.AreEqual(1, interaction.CredentialRequests.Count);
        Assert.AreEqual(2, fixture.Connector.Attempts.Count);
        Assert.AreEqual("desktop-secret", fixture.Connector.Attempts[1].Password);
    }

    [TestMethod]
    public async Task AutoSecurity_StoredCredential_IsUsedWithoutPrompt()
    {
        var hostId = Guid.NewGuid();
        var host = CreateHost(
            new VncOptions { Security = VncSecurityMode.Auto },
            CredentialStrategy.StoredReference,
            HostSecretReferences.CreateVncLogin(
                hostId,
                Guid.NewGuid()).Value);
        host = host with
        {
            Id = hostId
        };
        var secretStore = new RecordingSecretStore
        {
            Handler = (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString("stored-secret"))
        };
        using var fixture = new FactoryFixture(host, secretStore);
        var interaction = new RecordingInteraction(
            (_, _) => throw new AssertFailedException(
                "A resolved stored credential must not prompt."));
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        await fixture.Factory.ConnectAsync(host, interaction, CancellationToken.None);

        Assert.AreEqual(1, secretStore.ResolveCalls);
        Assert.AreEqual(0, interaction.CredentialRequests.Count);
        Assert.AreEqual("stored-secret", fixture.Connector.Attempts[0].Password);
    }

    [TestMethod]
    public async Task AutoSecurity_StoredCredentialMissing_DefersPromptUntilServerRequestsIt()
    {
        var host = CreateHost(
            new VncOptions { Security = VncSecurityMode.Auto },
            CredentialStrategy.StoredReference,
            reference: "vnc/not-a-reference");
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction((_, _) => PasswordResponse("typed-secret"));
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncAuthenticationException(null, credentialsMissing: true)));
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        await fixture.Factory.ConnectAsync(host, interaction, CancellationToken.None);

        Assert.AreEqual(1, interaction.CredentialRequests.Count);
        Assert.IsTrue(interaction.CredentialRequests[0].ReferenceMissing);
        Assert.AreEqual("typed-secret", fixture.Connector.Attempts[1].Password);
    }

    [TestMethod]
    public async Task ExplicitSecurity_AcquiresCredentialBeforeConnecting()
    {
        var host = CreateHost(new VncOptions
        {
            Security = VncSecurityMode.VncAuthentication
        });
        using var fixture = new FactoryFixture(host);
        var interaction = new RecordingInteraction((_, _) => PasswordResponse("explicit-secret"));
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(new FakeVncSession()));

        await fixture.Factory.ConnectAsync(host, interaction, CancellationToken.None);

        Assert.AreEqual(1, interaction.CredentialRequests.Count);
        Assert.AreEqual(1, fixture.Connector.Attempts.Count);
        Assert.AreEqual("explicit-secret", fixture.Connector.Attempts[0].Password);
        Assert.AreEqual(
            VncSecurity.VncAuthentication,
            fixture.Connector.Attempts[0].Security);
    }

    [TestMethod]
    public async Task CertificateAcceptance_UsesPinAndPersistsRememberedFingerprint()
    {
        var host = CreateHost();
        using var fixture = new FactoryFixture(host);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=vnc.example.test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var pem = Encoding.ASCII.GetBytes(certificate.ExportCertificatePem());
        var interaction = new RecordingInteraction(
            certificateDecision: VncCertificateDecision.AcceptAndRemember);
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        var connected = await fixture.Factory.ConnectAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(1, interaction.CertificateRequests.Count);
        Assert.AreEqual(fingerprint, interaction.CertificateRequests[0].Certificate.Sha256);
        CollectionAssert.AreEqual(
            Convert.FromHexString(fingerprint),
            fixture.Connector.Attempts[1].CertificatePin);
        var saved = await fixture.Hosts.GetAsync(host.Id);
        Assert.AreEqual(fingerprint, saved?.VncOptions?.CertificateSha256);
    }

    [TestMethod]
    public async Task AutoSecurity_CertificateThenCredentialChallenges_RetryWithBoth()
    {
        var host = CreateHost(new VncOptions { Security = VncSecurityMode.Auto });
        using var fixture = new FactoryFixture(host);
        var (key, certificate, pem, fingerprint) = CreateCertificate();
        using var keyScope = key;
        using var certificateScope = certificate;
        var interaction = new RecordingInteraction(
            (_, _) => PasswordResponse("desktop-secret"),
            VncCertificateDecision.AcceptAndRemember);
        var session = new FakeVncSession();
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncAuthenticationException(null, credentialsMissing: true)));
        fixture.Connector.Enqueue(_ => Task.FromResult<IVncSession>(session));

        var connected = await fixture.Factory.ConnectAsync(
            host,
            interaction,
            CancellationToken.None);

        Assert.AreSame(session, connected);
        Assert.AreEqual(1, interaction.CertificateRequests.Count);
        Assert.AreEqual(1, interaction.CredentialRequests.Count);
        Assert.AreEqual(3, fixture.Connector.Attempts.Count);
        Assert.AreEqual(string.Empty, fixture.Connector.Attempts[0].Password);
        Assert.IsNull(fixture.Connector.Attempts[0].CertificatePin);
        Assert.AreEqual(VncSecurity.VeNCrypt, fixture.Connector.Attempts[1].Security);
        Assert.AreEqual(VncSecurity.VeNCrypt, fixture.Connector.Attempts[2].Security);
        Assert.AreEqual(string.Empty, fixture.Connector.Attempts[1].Password);
        Assert.AreEqual(
            fingerprint,
            Convert.ToHexString(fixture.Connector.Attempts[1].CertificatePin!));
        Assert.AreEqual("desktop-secret", fixture.Connector.Attempts[2].Password);
        Assert.AreEqual(
            fingerprint,
            Convert.ToHexString(fixture.Connector.Attempts[2].CertificatePin!));
    }

    [TestMethod]
    public async Task CertificateRetryLimit_StopsRepeatedRejections()
    {
        var host = CreateHost();
        using var fixture = new FactoryFixture(host);
        var (key, certificate, pem, _) = CreateCertificate();
        using var keyScope = key;
        using var certificateScope = certificate;
        var interaction = new RecordingInteraction(
            certificateDecision: VncCertificateDecision.AcceptAndRemember);
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                interaction,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Protocol, exception.Error);
        Assert.AreEqual(1, interaction.CertificateRequests.Count);
        Assert.AreEqual(2, fixture.Connector.Attempts.Count);
    }

    [TestMethod]
    public async Task CertificateRejection_DoesNotConnectAgain()
    {
        var host = CreateHost();
        using var fixture = new FactoryFixture(host);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=vnc.example.test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        var pem = Encoding.ASCII.GetBytes(certificate.ExportCertificatePem());
        var interaction = new RecordingInteraction(
            certificateDecision: VncCertificateDecision.Reject);
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                interaction,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.HostKeyRejected, exception.Error);
        Assert.AreEqual(1, fixture.Connector.Attempts.Count);
    }

    [TestMethod]
    public async Task CredentialCancellationAfterResponse_DisposesSecretWithoutConnecting()
    {
        var host = CreateHost(new VncOptions
        {
            Security = VncSecurityMode.VncAuthentication
        });
        using var fixture = new FactoryFixture(host);
        using var attempt = new CancellationTokenSource();
        SecretMaterial? suppliedSecret = null;
        var interaction = new RecordingInteraction((_, _) =>
        {
            suppliedSecret = SecretMaterial.FromString("typed-secret");
            attempt.Cancel();
            return ValueTask.FromResult<VncCredentials?>(
                new VncCredentials(null, suppliedSecret));
        });

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                interaction,
                attempt.Token));

        Assert.IsNotNull(suppliedSecret);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = suppliedSecret.IsEmpty);
        Assert.AreEqual(0, fixture.Connector.Attempts.Count);
    }

    [TestMethod]
    public async Task CertificateCancellationDuringPrompt_DoesNotPersistPinOrReconnect()
    {
        var host = CreateHost();
        using var fixture = new FactoryFixture(host);
        var (key, certificate, pem, _) = CreateCertificate();
        using var keyScope = key;
        using var certificateScope = certificate;
        using var attempt = new CancellationTokenSource();
        var interaction = new RecordingInteraction(
            certificateHandler: (_, _) =>
            {
                attempt.Cancel();
                return ValueTask.FromResult(
                    VncCertificateDecision.AcceptAndRemember);
            });
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                interaction,
                attempt.Token));

        Assert.AreEqual(1, interaction.CertificateRequests.Count);
        Assert.AreEqual(1, fixture.Connector.Attempts.Count);
        var saved = await fixture.Hosts.GetAsync(host.Id);
        Assert.IsNull(saved?.VncOptions?.CertificateSha256);
    }

    [TestMethod]
    public async Task CertificateDecision_UnknownValue_ReturnsProtocolError()
    {
        var host = CreateHost();
        using var fixture = new FactoryFixture(host);
        var (key, certificate, pem, _) = CreateCertificate();
        using var keyScope = key;
        using var certificateScope = certificate;
        var interaction = new RecordingInteraction(
            certificateDecision: (VncCertificateDecision)999);
        fixture.Connector.Enqueue(_ =>
            Task.FromException<IVncSession>(
                new VncCertificateRejectedException(pem, pinMismatch: false)));

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                interaction,
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Protocol, exception.Error);
        Assert.AreEqual(1, interaction.CertificateRequests.Count);
        Assert.AreEqual(1, fixture.Connector.Attempts.Count);
    }

    [TestMethod]
    [DataRow("00112233")]
    [DataRow("GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG")]
    public async Task CertificatePin_InvalidLengthOrHex_RejectsBeforeConnecting(
        string pin)
    {
        var host = CreateHost(new VncOptions { CertificateSha256 = pin });
        using var fixture = new FactoryFixture(host);

        var exception = await Assert.ThrowsExactlyAsync<HostConnectionException>(
            async () => await fixture.Factory.ConnectAsync(
                host,
                new RecordingInteraction(),
                CancellationToken.None));

        Assert.AreEqual(HostConnectionError.Configuration, exception.Error);
        Assert.AreEqual(0, fixture.Connector.Attempts.Count);
    }

    private static HostProfile CreateHost(
        VncOptions? options = null,
        CredentialStrategy strategy = CredentialStrategy.AskEveryTime,
        string? reference = null)
    {
        var id = Guid.NewGuid();
        return new HostProfile
        {
            Id = id,
            Name = "Console lab",
            Address = "vnc.example.test",
            Port = 5900,
            Protocol = ConnectionProtocol.Vnc,
            CredentialStrategy = strategy,
            CredentialReference = reference,
            VncOptions = options ?? new VncOptions(),
            Revision = 1
        };
    }

    private static (
        RSA Key,
        X509Certificate2 Certificate,
        byte[] Pem,
        string Fingerprint) CreateCertificate()
    {
        var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=vnc.example.test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        return (
            key,
            certificate,
            Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()),
            Convert.ToHexString(SHA256.HashData(certificate.RawData)));
    }

    private sealed class FactoryFixture : IDisposable
    {
        public FactoryFixture(
            HostProfile host,
            RecordingSecretStore? secretStore = null)
        {
            Store = new FakeHostStore();
            Store.Seed(host);
            Hosts = new HostLibraryService(Store, secretStore ?? new RecordingSecretStore());
            Connector = new FakeVncConnector();
            Factory = new VncSessionFactory(Hosts, Connector);
        }

        public FakeHostStore Store { get; }

        public HostLibraryService Hosts { get; }

        public FakeVncConnector Connector { get; }

        public VncSessionFactory Factory { get; }

        public void Dispose() => Hosts.Dispose();
    }

    private static ValueTask<VncCredentials?> PasswordResponse(string password) =>
        ValueTask.FromResult<VncCredentials?>(new VncCredentials(null, SecretMaterial.FromString(password)));

    private sealed class RecordingInteraction : IVncConnectionInteraction
    {
        private readonly Func<VncCredentialRequest, CancellationToken, ValueTask<VncCredentials?>>
            _credential;
        private readonly Func<
            VncCertificateRequest,
            CancellationToken,
            ValueTask<VncCertificateDecision>> _certificate;

        public RecordingInteraction(
            Func<VncCredentialRequest, CancellationToken, ValueTask<VncCredentials?>>? credential = null,
            VncCertificateDecision certificateDecision = VncCertificateDecision.Reject,
            Func<
                VncCertificateRequest,
                CancellationToken,
                ValueTask<VncCertificateDecision>>? certificateHandler = null)
        {
            _credential = credential ?? ((_, _) => ValueTask.FromResult<VncCredentials?>(null));
            _certificate = certificateHandler ??
                ((_, _) => ValueTask.FromResult(certificateDecision));
        }

        public List<VncCredentialRequest> CredentialRequests { get; } = [];

        public List<VncCertificateRequest> CertificateRequests { get; } = [];

        public ValueTask<VncCredentials?> RequestCredentialAsync(
            VncCredentialRequest request,
            CancellationToken cancellationToken)
        {
            CredentialRequests.Add(request);
            return _credential(request, cancellationToken);
        }

        public ValueTask<VncCertificateDecision> VerifyCertificateAsync(
            VncCertificateRequest request,
            CancellationToken cancellationToken)
        {
            CertificateRequests.Add(request);
            return _certificate(request, cancellationToken);
        }
    }

    private sealed class FakeVncConnector : IVncConnector
    {
        private readonly Queue<Func<VncClientOptions, Task<IVncSession>>> _steps = [];

        public List<VncClientOptions> Attempts { get; } = [];

        public void Enqueue(Func<VncClientOptions, Task<IVncSession>> step) =>
            _steps.Enqueue(step);

        public Task<IVncSession> ConnectAsync(
            VncClientOptions options,
            CancellationToken cancellationToken)
        {
            Attempts.Add(options);
            return _steps.Dequeue()(options);
        }
    }

    private sealed class FakeVncSession : IVncSession
    {
        public event Action? FrameAvailable
        {
            add { }
            remove { }
        }

        public event Action<Exception?>? Disconnected
        {
            add { }
            remove { }
        }

        public event Action<VncPointer>? PointerChanged
        {
            add { }
            remove { }
        }

        public event Action<string>? ClipboardReceived
        {
            add { }
            remove { }
        }

        public event Action? InfoChanged
        {
            add { }
            remove { }
        }

        public event Action<Exception>? AudioFailed
        {
            add { }
            remove { }
        }

        public bool IsConnected => true;

        public VncSessionInfo Info { get; } = new("3.8", "None", "Lab", false);

        public string LastEncoding => "Raw";

        public bool CanResize => false;

        public bool SupportsScanCodes => true;

        public bool AudioActive => false;

        public IVncFileTransfer? FileTransfer => null;

        public VncFrameCopy CopyFrame(
            Span<byte> destination,
            int stride,
            int width,
            int height,
            bool full = false) => new(width, height, default, false);

        public Task KeyAsync(
            uint keysym,
            uint scanCode,
            bool down,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task PointerAsync(
            VncButtons buttons,
            int x,
            int y,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task SendClipboardAsync(
            string text,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task RequestResizeAsync(
            int width,
            int height,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task SetDisplayUpdatesAsync(
            bool visible,
            CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
