using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Core.Security;
using NestDeck.Services.Hosts;
using NestDeck.Services.Tests.Fakes;

namespace NestDeck.Services.Tests.Hosts;

[TestClass]
public sealed class HostLibraryServiceTests
{
    [TestMethod]
    public async Task Dispose_ReleasesOwnedDefaultStore()
    {
        var directory = Path.Combine(Path.GetTempPath(), "NestDeck.Services.Tests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(directory, "remote.db");
        var service = HostLibraryService.CreateDefault(databasePath);
        try
        {
            _ = await service.ListAsync();

            service.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => service.ListAsync());
            service.Dispose();
        }
        finally
        {
            service.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task CreateAsync_AssignsIdentityDefaultPortAndNoConnectionHistory()
    {
        var store = new FakeHostStore();
        var service = new HostLibraryService(store);
        var suppliedId = Guid.NewGuid();
        var draft = CreateHost() with
        {
            Id = suppliedId,
            Port = 0,
            Revision = 7,
            Protocol = ConnectionProtocol.Ssh,
            LastConnectedUtc = DateTimeOffset.UtcNow
        };

        var created = await service.CreateAsync(draft);

        Assert.AreNotEqual(suppliedId, created.Id);
        Assert.AreEqual(22, created.Port);
        Assert.AreEqual(1, created.Revision);
        Assert.IsNull(created.LastConnectedUtc);
    }

    [TestMethod]
    public async Task CreateAsync_UsesRdpDefaultAndRejectsInvalidProtocol()
    {
        var service = new HostLibraryService(new FakeHostStore());
        var rdp = await service.CreateAsync(CreateHost() with
        {
            Port = 0,
            Protocol = ConnectionProtocol.Rdp
        });
        Assert.AreEqual(3389, rdp.Port);

        await Assert.ThrowsAsync<HostValidationException>(() =>
            service.CreateAsync(CreateHost() with
            {
                Port = 0,
                Protocol = (ConnectionProtocol)999
            }));
    }

    [TestMethod]
    public async Task CreateAsync_DoesNotReplaceExplicitInvalidPort()
    {
        var service = new HostLibraryService(new FakeHostStore());

        var exception = await Assert.ThrowsAsync<HostValidationException>(() =>
            service.CreateAsync(CreateHost() with { Port = 70000 }));

        CollectionAssert.Contains(
            exception.Errors.Select(error => error.Field).ToArray(),
            "port");
    }

    [TestMethod]
    public async Task ListAsync_FiltersGroupsSearchesAndKeepsPinnedFirst()
    {
        var store = new FakeHostStore();
        var service = new HostLibraryService(store);
        var pinnedOlder = CreateStoredHost(
            "Pinned",
            "pinned.example.com",
            "Prod/DB",
            ["database"],
            isPinned: true,
            lastConnected: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var unpinnedNewer = CreateStoredHost(
            "Primary",
            "primary.example.com",
            "Prod/App",
            ["web"],
            isPinned: false,
            lastConnected: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        var differentGroup = CreateStoredHost(
            "Other",
            "other.example.com",
            "Lab",
            ["database"],
            isPinned: false,
            lastConnected: new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        store.Seed(pinnedOlder, unpinnedNewer, differentGroup);

        var groupResult = await service.ListAsync(new HostLibraryQuery
        {
            GroupPath = "Prod",
            SortBy = HostSortField.LastConnected,
            Descending = true
        });
        CollectionAssert.AreEqual(
            new[] { pinnedOlder.Id, unpinnedNewer.Id },
            groupResult.Select(host => host.Id).ToArray());

        var searchResult = await service.ListAsync(new HostLibraryQuery { SearchText = "database" });
        CollectionAssert.AreEqual(
            new[] { pinnedOlder.Id, differentGroup.Id },
            searchResult.Select(host => host.Id).ToArray());
    }

    [TestMethod]
    public async Task ListAsync_CombinesScopeProtocolExactTagAndEndpointTerms()
    {
        var store = new FakeHostStore();
        using var service = new HostLibraryService(store);
        var host = CreateStoredHost("Primary", "2001:db8::1", "Ops/DB", ["Prod"], true, DateTimeOffset.UtcNow)
            with { Port = 2222 };
        store.Seed(host,
            host with { Id = Guid.NewGuid(), Tags = ["Production"] },
            host with { Id = Guid.NewGuid(), LastConnectedUtc = null },
            host with { Id = Guid.NewGuid(), Protocol = ConnectionProtocol.Rdp },
            host with { Id = Guid.NewGuid(), IsPinned = false });

        var query = new HostLibraryQuery
        {
            SearchText = "DB operator@[2001:db8::1]:2222",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = "ops",
            Tag = "prod",
            PinnedOnly = true,
            RecentlyConnectedOnly = true
        };
        Assert.AreEqual(host.Id, (await service.ListAsync(query)).Single().Id);
        Assert.AreEqual(0, (await service.ListAsync(query with { SearchText = "other" })).Count);
    }

    [TestMethod]
    public async Task UpdateAsync_PreservesConnectionHistoryAndRevisionConflictIsExplicit()
    {
        var existing = CreateStoredHost(
            "Original",
            "original.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);

        var updated = await service.UpdateAsync(existing with
        {
            Name = "Changed",
            LastConnectedUtc = DateTimeOffset.UtcNow
        });

        Assert.AreEqual(existing.LastConnectedUtc, updated.LastConnectedUtc);
        Assert.AreEqual(existing.Revision + 1, updated.Revision);

        await Assert.ThrowsAsync<HostRevisionConflictException>(() =>
            service.UpdateAsync(existing with { Name = "Stale" }));
    }

    [TestMethod]
    public async Task DuplicateAsync_CreatesNewHostAndClearsConnectionState()
    {
        var source = CreateStoredHost(
            "Source",
            "source.example.com",
            "Prod",
            ["database"],
            isPinned: true,
            lastConnected: new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)) with
        {
            Protocol = ConnectionProtocol.Rdp,
            Port = 3389,
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "credential-ref",
            PrivateKeyReference = "key-ref",
            RdpOptions = new RdpOptions
            {
                Domain = "EXAMPLE",
                GatewayMode = RdpGatewayMode.Required,
                GatewayHost = "gw.example.com",
                GatewayPort = 443,
                GatewayUsername = "GatewayAdmin",
                GatewayCredentialReference = "gateway-ref"
            }
        };
        var store = new FakeHostStore();
        store.Seed(source);
        var service = new HostLibraryService(store);

        var duplicate = await service.DuplicateAsync(source.Id, "Copy");

        Assert.AreNotEqual(source.Id, duplicate.Id);
        Assert.AreEqual("Copy", duplicate.Name);
        Assert.AreEqual(1, duplicate.Revision);
        Assert.IsFalse(duplicate.IsPinned);
        Assert.IsNull(duplicate.LastConnectedUtc);
        Assert.AreEqual(CredentialStrategy.AskEveryTime, duplicate.CredentialStrategy);
        Assert.IsNull(duplicate.CredentialReference);
        Assert.IsNull(duplicate.PrivateKeyReference);
        Assert.IsNull(duplicate.RdpOptions.GatewayCredentialReference);
        Assert.AreEqual(source.GroupPath, duplicate.GroupPath);
        CollectionAssert.AreEqual(source.Tags.ToArray(), duplicate.Tags.ToArray());
    }

    [TestMethod]
    public async Task DuplicateAsync_ClearsPrivateKeyPassphraseReference()
    {
        var source = CreateStoredHost(
            "Source",
            "source.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null) with
        {
            PrivateKeyReference = "key-path",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = "old-passphrase"
            }
        };
        var store = new FakeHostStore();
        store.Seed(source);
        var service = new HostLibraryService(store);

        var duplicate = await service.DuplicateAsync(source.Id, "Copy");

        Assert.IsNull(duplicate.PrivateKeyReference);
        Assert.IsNull(duplicate.SshOptions.PrivateKeyPassphraseReference);
    }

    [TestMethod]
    public async Task UpdateAsync_ChangedEndpointOrAuthenticationClearsPrivateKeyPassphraseReference()
    {
        var existing = CreateStoredHost(
            "Original",
            "original.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null) with
        {
            PrivateKeyReference = "key-path",
            SshOptions = new SshOptions
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPassphraseReference = "old-passphrase"
            }
        };
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);

        var moved = await service.UpdateAsync(existing with { Address = "new.example.com" });

        Assert.IsNull(moved.PrivateKeyReference);
        Assert.IsNull(moved.SshOptions.PrivateKeyPassphraseReference);

        var authStore = new FakeHostStore();
        authStore.Seed(existing);
        var authService = new HostLibraryService(authStore);

        var password = await authService.UpdateAsync(existing with
        {
            SshOptions = existing.SshOptions with
            {
                AuthenticationMethod = SshAuthenticationMethod.Password
            }
        });

        Assert.IsNull(password.PrivateKeyReference);
        Assert.IsNull(password.SshOptions.PrivateKeyPassphraseReference);
    }

    [TestMethod]
    public async Task UpdateAsync_ChangedEndpointAcceptsOnlyNewlyBoundReferences()
    {
        var existing = CreateStoredHost(
            "Original",
            "original.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null) with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "old-ref",
            PrivateKeyReference = "stale-key"
        };
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);

        var updated = await service.UpdateAsync(existing with
        {
            Address = "new.example.com",
            CredentialReference = "new-ref"
        });

        Assert.AreEqual("new.example.com", updated.Address);
        Assert.AreEqual("new-ref", updated.CredentialReference);
        Assert.IsNull(updated.PrivateKeyReference);
    }

    [TestMethod]
    public async Task UpdateAsync_InvalidAddressReportsFieldValidation()
    {
        var existing = CreateStoredHost(
            "Original",
            "original.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);

        var exception = await Assert.ThrowsAsync<HostValidationException>(() =>
            service.UpdateAsync(existing with { Address = "bad host" }));

        CollectionAssert.Contains(
            exception.Errors.Select(error => error.Field).ToArray(),
            "address");
    }

    [TestMethod]
    public async Task GroupOperations_ListHierarchyAndMoveHost()
    {
        var database = CreateStoredHost(
            "Database",
            "db.example.com",
            "Prod/DB",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var app = CreateStoredHost(
            "App",
            "app.example.com",
            "Prod/App",
            ["web"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(database, app);
        var service = new HostLibraryService(store);

        CollectionAssert.AreEqual(
            new[] { "Prod", "Prod/App", "Prod/DB" },
            (await service.ListGroupsAsync()).ToArray());

        var moved = await service.MoveToGroupAsync(database.Id, database.Revision, "Prod/DB/Archive");
        Assert.AreEqual("Prod/DB/Archive", moved.GroupPath);

        await Assert.ThrowsAsync<HostRevisionConflictException>(() =>
            service.SetPinnedAsync(app.Id, app.Revision + 1, true));
    }

    [TestMethod]
    public async Task GroupOperations_CreateEmptyMoveSelectedAndDeleteSubtree()
    {
        var database = CreateStoredHost(
            "Database",
            "db.example.com",
            "Prod/DB",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var app = CreateStoredHost(
            "App",
            "app.example.com",
            "Prod/App",
            ["web"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(database, app);
        var service = new HostLibraryService(store);

        await service.CreateGroupAsync("Ops/Empty");
        CollectionAssert.Contains((await service.ListGroupsAsync()).ToArray(), "Ops/Empty");

        var moved = await service.MoveHostsToGroupAsync(
            [
                new HostRevision(database.Id, database.Revision),
                new HostRevision(app.Id, app.Revision)
            ],
            "Ops/Empty");
        Assert.IsTrue(moved.All(host => host.GroupPath == "Ops/Empty"));
        Assert.IsTrue(moved.All(host =>
            host.Revision == (host.Id == database.Id ? database.Revision : app.Revision) + 1));

        await service.DeleteGroupAsync("Ops");
        Assert.AreEqual(string.Empty, (await service.GetAsync(database.Id))?.GroupPath);
        Assert.AreEqual(string.Empty, (await service.GetAsync(app.Id))?.GroupPath);
        CollectionAssert.DoesNotContain((await service.ListGroupsAsync()).ToArray(), "Ops/Empty");
    }

    [TestMethod]
    public async Task RenameGroup_TrimsNameAndRejectsInvalidLeafs()
    {
        var host = CreateStoredHost(
            "Database",
            "db.example.com",
            "Prod/DB",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(host);
        var service = new HostLibraryService(store);

        await service.RenameGroupAsync(" prod/db ", " Team ");

        Assert.AreEqual("Prod/Team", (await service.GetAsync(host.Id))!.GroupPath);
        CollectionAssert.Contains((await service.ListGroupsAsync()).ToArray(), "Prod/Team");
        await Assert.ThrowsAsync<HostValidationException>(() =>
            service.RenameGroupAsync("Prod", "bad/name"));
        await Assert.ThrowsAsync<HostValidationException>(() =>
            service.RenameGroupAsync("Prod", "   "));
    }

    [TestMethod]
    public async Task FindEquivalentAsync_FindsSameEndpointIgnoringAddressCase()
    {
        var existing = CreateStoredHost(
            "Existing",
            "prod.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);

        var matches = await service.FindEquivalentAsync(existing with
        {
            Id = Guid.NewGuid(),
            Name = "Candidate",
            Address = "PROD.EXAMPLE.COM",
            Revision = 0
        });

        Assert.AreEqual(1, matches.Count);
        Assert.AreEqual(existing.Id, matches[0].Id);
    }

    [TestMethod]
    public async Task RecordSuccessfulConnectionAsync_UpdatesCurrentHost()
    {
        var existing = CreateStoredHost(
            "Existing",
            "prod.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);
        var connectedAt = new DateTimeOffset(2026, 12, 6, 9, 30, 0, TimeSpan.FromHours(8));

        var updated = await service.RecordSuccessfulConnectionAsync(existing, connectedAt);

        Assert.IsNotNull(updated);
        Assert.AreEqual(connectedAt.ToUniversalTime(), updated!.LastConnectedUtc);
        Assert.AreEqual(existing.Revision + 1, updated.Revision);
        Assert.AreEqual(updated, await store.GetAsync(existing.Id));
    }

    [TestMethod]
    public async Task RecordSuccessfulConnectionAsync_MissingHostDoesNotCreateRecord()
    {
        var service = new HostLibraryService(new FakeHostStore());

        var updated = await service.RecordSuccessfulConnectionAsync(
            CreateStoredHost(
                "Missing",
                "missing.example.com",
                "Prod",
                [],
                isPinned: false,
                lastConnected: null),
            DateTimeOffset.UtcNow);

        Assert.IsNull(updated);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task RecordSuccessfulConnectionAsync_ChangedTargetKeepsCurrentHostUntouched()
    {
        var existing = CreateStoredHost(
            "Existing",
            "prod.example.com",
            "Prod",
            ["database"],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = new HostLibraryService(store);

        var updated = await service.RecordSuccessfulConnectionAsync(
            existing with { Address = "staging.example.com" },
            DateTimeOffset.UtcNow);

        Assert.IsNull(updated);
        Assert.AreEqual(existing, await store.GetAsync(existing.Id));
    }

    [TestMethod]
    public async Task AddSshTunnelAsyncAppendsToLatestRevisionAndPreservesCredentials()
    {
        var host = CreateHost();
        var connected = host with
        {
            Revision = 1,
            SshOptions = new SshOptions
            {
                Proxy = new SshProxyOptions(SshProxyKind.Socks5, "proxy.test", 1080, "operator"),
                ProxyCredentialReference = HostSecretReferences.CreateSshProxy(host.Id, Guid.NewGuid()).Value
            }
        };
        var existing = new SshTunnel(SshTunnelKind.Dynamic, "127.0.0.1", 1081);
        var current = connected with
        {
            Revision = 3,
            Name = "Renamed",
            LastConnectedUtc = DateTimeOffset.UtcNow,
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = HostSecretReferences.CreateSshLogin(host.Id, Guid.NewGuid()).Value,
            SshOptions = connected.SshOptions with
            {
                ProxyCredentialReference = HostSecretReferences.CreateSshProxy(host.Id, Guid.NewGuid()).Value,
                OpenSftpOnConnected = true,
                Tunnels = [existing]
            }
        };
        var store = new FakeHostStore
        {
            CleanupResult = new SecretCleanupResult(1, [new SecretCleanupFailure(SecretStoreError.Delete)])
        };
        store.Seed(current);
        var secrets = new RecordingSecretStore();
        using var service = new HostLibraryService(store, secrets);
        var tunnel = new SshTunnel(
            SshTunnelKind.Local, "127.0.0.1", 8080, "app.test", 80, AutoStart: true, Name: "  App  ");

        var saved = await service.AddSshTunnelAsync(connected, tunnel);

        Assert.AreEqual(current.Revision + 1, saved.Revision);
        Assert.AreEqual(current.Name, saved.Name);
        Assert.AreEqual(current.LastConnectedUtc, saved.LastConnectedUtc);
        Assert.AreEqual(current.CredentialStrategy, saved.CredentialStrategy);
        Assert.AreEqual(current.CredentialReference, saved.CredentialReference);
        Assert.AreEqual(current.SshOptions with { Tunnels = saved.SshOptions.Tunnels }, saved.SshOptions);
        CollectionAssert.AreEqual(new[] { existing, tunnel with { Name = "App" } }, saved.SshOptions.Tunnels.ToArray());
        Assert.AreEqual(saved, await service.GetAsync(host.Id));
        Assert.IsEmpty(secrets.Saved);
        Assert.AreEqual(0, store.CleanupCalls);
    }

    [TestMethod]
    public async Task AddSshTunnelAsyncRejectsDuplicateListenerAddedByAnotherSession()
    {
        using var service = new HostLibraryService(new FakeHostStore(), new NoopSecretStore());
        var connected = await service.CreateAsync(CreateHost());
        var saved = await service.AddSshTunnelAsync(connected,
            new SshTunnel(SshTunnelKind.Local, "127.0.0.1", 8080, "app.test", 80));

        var error = await Assert.ThrowsExactlyAsync<HostValidationException>(() => service.AddSshTunnelAsync(
            connected, new SshTunnel(SshTunnelKind.Dynamic, "127.0.0.1", 8080, Name: "Other")));

        Assert.AreEqual(new HostValidationError("sshTunnel", "duplicate"), error.Errors.Single());
        Assert.AreEqual(saved, await service.GetAsync(connected.Id));
    }

    [TestMethod]
    public async Task AddSshTunnelAsyncRejectsChangedTargetOrRouteAndNonSshHosts()
    {
        using var service = new HostLibraryService(new FakeHostStore(), new NoopSecretStore());
        var ssh = await service.CreateAsync(CreateHost());
        var rdp = await service.CreateAsync(CreateHost() with { Protocol = ConnectionProtocol.Rdp });
        var tunnel = new SshTunnel(SshTunnelKind.Dynamic, "127.0.0.1", 1080);
        var snapshots = new[]
        {
            ssh with { Address = "other.test" },
            ssh with { SshOptions = new SshOptions { JumpHostId = Guid.NewGuid() } },
            ssh with { SshOptions = new SshOptions { Proxy = new(SshProxyKind.Socks5, "proxy.test", 1080) } },
            rdp
        };

        foreach (var snapshot in snapshots)
        {
            var error = await Assert.ThrowsExactlyAsync<HostValidationException>(() =>
                service.AddSshTunnelAsync(snapshot, tunnel));
            Assert.AreEqual(new HostValidationError("sshTunnel", "host-changed"), error.Errors.Single());
        }

        Assert.AreEqual(ssh, await service.GetAsync(ssh.Id));
        Assert.AreEqual(rdp, await service.GetAsync(rdp.Id));
    }

    [TestMethod]
    public async Task AddSshTunnelAsyncRejectsDeletedHost()
    {
        using var service = new HostLibraryService(new FakeHostStore(), new NoopSecretStore());
        var connected = await service.CreateAsync(CreateHost());
        await service.DeleteAsync(connected.Id, connected.Revision);

        var error = await Assert.ThrowsExactlyAsync<HostNotFoundException>(() => service.AddSshTunnelAsync(
            connected, new SshTunnel(SshTunnelKind.Dynamic, "127.0.0.1", 1080)));

        Assert.AreEqual(connected.Id, error.HostId);
        Assert.IsEmpty(await service.ListAsync());
    }

    [TestMethod]
    public async Task CreateAsync_DoesNotRunSecretCleanup()
    {
        var store = new FakeHostStore();
        var service = new HostLibraryService(store, new NoopSecretStore());

        _ = await service.CreateAsync(CreateHost());

        Assert.AreEqual(0, store.CleanupCalls);
    }

    [TestMethod]
    public async Task UpdateAsync_CleanupPending_ReportsCommittedHost()
    {
        var existing = CreateStoredHost(
            "Existing",
            "prod.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore
        {
            CleanupResult = new SecretCleanupResult(
                1,
                [new SecretCleanupFailure(SecretStoreError.Delete)])
        };
        store.Seed(existing);
        var service = new HostLibraryService(store, new NoopSecretStore());

        var exception = await Assert.ThrowsExactlyAsync<HostSecretCleanupPendingException>(
            () => service.UpdateAsync(existing with { Name = "Committed" }));

        Assert.IsTrue(exception.CommitSucceeded);
        Assert.AreEqual(existing.Id, exception.HostId);
        Assert.IsNotNull(exception.CommittedHost);
        Assert.AreEqual("Committed", exception.CommittedHost!.Name);
        Assert.AreEqual(1, exception.Cleanup.PendingCount);
        Assert.AreEqual("Committed", (await store.GetAsync(existing.Id))!.Name);
    }

    [TestMethod]
    public async Task DeleteAsync_CleanupPending_ReportsDeletedHost()
    {
        var existing = CreateStoredHost(
            "Existing",
            "prod.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null);
        var store = new FakeHostStore
        {
            CleanupResult = new SecretCleanupResult(
                1,
                [new SecretCleanupFailure(SecretStoreError.Locked)])
        };
        store.Seed(existing);
        var service = new HostLibraryService(store, new NoopSecretStore());

        var exception = await Assert.ThrowsExactlyAsync<HostSecretCleanupPendingException>(
            () => service.DeleteAsync(existing.Id, existing.Revision));

        Assert.IsTrue(exception.CommitSucceeded);
        Assert.AreEqual(existing.Id, exception.HostId);
        Assert.IsNull(exception.CommittedHost);
        Assert.IsNull(await store.GetAsync(existing.Id));
    }

    [TestMethod]
    public async Task RecoverSecretCleanupsAsync_ReturnsPendingFailure()
    {
        var store = new FakeHostStore
        {
            CleanupResult = new SecretCleanupResult(
                2,
                [
                    new SecretCleanupFailure(SecretStoreError.Delete),
                    new SecretCleanupFailure(SecretStoreError.Unavailable)
                ])
        };
        var service = new HostLibraryService(store, new NoopSecretStore());

        var result = await service.RecoverSecretCleanupsAsync();

        Assert.IsTrue(result.HasFailures);
        Assert.AreEqual(2, result.PendingCount);
        Assert.AreEqual(1, store.CleanupCalls);
    }

    [TestMethod]
    public async Task CreateAsync_WithSecret_BindsCanonicalReferenceForBothProtocols()
    {
        foreach (var protocol in new[] { ConnectionProtocol.Ssh, ConnectionProtocol.Rdp })
        {
            var store = new FakeHostStore();
            var secrets = new RecordingSecretStore();
            using var service = new HostLibraryService(store, secrets);
            var suppliedId = Guid.NewGuid();
            var draft = CreateHost() with
            {
                Id = suppliedId,
                Port = 0,
                Protocol = protocol,
                CredentialStrategy = CredentialStrategy.StoredReference,
                CredentialReference = "stale-reference"
            };
            using var material = SecretMaterial.FromString("test-value");

            var created = await service.CreateAsync(draft, material);

            Assert.AreNotEqual(suppliedId, created.Id);
            Assert.AreEqual(protocol == ConnectionProtocol.Ssh ? 22 : 3389, created.Port);
            Assert.AreEqual(CredentialStrategy.StoredReference, created.CredentialStrategy);
            Assert.AreEqual(1, secrets.Saved.Count);
            var reference = secrets.Saved.Single();
            var valid = protocol == ConnectionProtocol.Ssh
                ? HostSecretReferences.TryGetSshLogin(created.Id, reference.Value, out _)
                : HostSecretReferences.TryGetRdpLogin(created.Id, reference.Value, out _);
            Assert.IsTrue(valid);
            Assert.AreEqual(reference.Value, created.CredentialReference);
        }
    }

    [TestMethod]
    public async Task CreateAsync_WithEmptySecret_RejectsBeforeStore()
    {
        var store = new FakeHostStore();
        var secrets = new RecordingSecretStore();
        using var service = new HostLibraryService(store, secrets);
        using var material = SecretMaterial.FromString(string.Empty);

        var exception = await Assert.ThrowsExactlyAsync<HostValidationException>(
            () => service.CreateAsync(
                CreateHost() with
                {
                    CredentialStrategy = CredentialStrategy.StoredReference
                },
                material));

        Assert.AreEqual("loginPassword", exception.Errors.Single().Field);
        Assert.AreEqual("empty", exception.Errors.Single().Code);
        Assert.AreEqual(0, store.LoginSecretAttempts.Count);
        Assert.AreEqual(0, secrets.Saved.Count);
    }

    [TestMethod]
    public async Task CreateAsync_WithSecret_RequiresStoredStrategyAndKeyPath()
    {
        var store = new FakeHostStore();
        var secrets = new RecordingSecretStore();
        using var service = new HostLibraryService(store, secrets);
        using var material = SecretMaterial.FromString("test-value");

        var strategyException = await Assert.ThrowsExactlyAsync<HostValidationException>(
            () => service.CreateAsync(
                CreateHost() with { CredentialStrategy = CredentialStrategy.AskEveryTime },
                material));
        Assert.AreEqual("credentialStrategy", strategyException.Errors.Single().Field);

        var modeException = await Assert.ThrowsExactlyAsync<HostValidationException>(
            () => service.CreateAsync(
                CreateHost() with
                {
                    CredentialStrategy = CredentialStrategy.StoredReference,
                    SshOptions = new SshOptions
                    {
                        AuthenticationMethod = SshAuthenticationMethod.PrivateKey
                    }
                },
                material));
        Assert.AreEqual("privateKeyReference", modeException.Errors.Single().Field);
        Assert.AreEqual(0, store.LoginSecretAttempts.Count);
    }

    [TestMethod]
    public async Task UpdateAsync_WithSecret_RebindsRdpLoginWhenDomainChanges()
    {
        var oldReference = HostSecretReferences.CreateRdpLogin(Guid.NewGuid(), Guid.NewGuid());
        var existing = CreateStoredHost(
            "Rdp",
            "rdp.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null) with
        {
            Port = 3389,
            Protocol = ConnectionProtocol.Rdp,
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = oldReference.Value,
            RdpOptions = new RdpOptions { Domain = "OLD" }
        };
        oldReference = HostSecretReferences.CreateRdpLogin(existing.Id, Guid.NewGuid());
        existing = existing with { CredentialReference = oldReference.Value };
        var store = new FakeHostStore();
        store.Seed(existing);
        var secrets = new RecordingSecretStore();
        using var service = new HostLibraryService(store, secrets);
        using var material = SecretMaterial.FromString("test-value");

        var updated = await service.UpdateAsync(
            existing with
            {
                RdpOptions = existing.RdpOptions with { Domain = "NEW" }
            },
            material);

        Assert.AreEqual(existing.Revision + 1, updated.Revision);
        Assert.AreNotEqual(oldReference.Value, updated.CredentialReference);
        Assert.IsTrue(HostSecretReferences.TryGetRdpLogin(
            updated.Id,
            updated.CredentialReference,
            out _));
        Assert.AreEqual(1, secrets.Saved.Count);
        Assert.AreEqual(1, store.CleanupCalls);
    }

    [TestMethod]
    public async Task UpdateAsync_WithSecret_RetriesLostReservationWithNewReference()
    {
        var existing = CreateStoredHost(
            "Existing",
            "existing.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null) with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = HostSecretReferences.CreateSshLogin(Guid.NewGuid(), Guid.NewGuid()).Value
        };
        existing = existing with
        {
            CredentialReference = HostSecretReferences.CreateSshLogin(existing.Id, Guid.NewGuid()).Value
        };
        var store = new FakeHostStore { LoginSecretReservationLosses = 2 };
        store.Seed(existing);
        var secrets = new RecordingSecretStore();
        using var service = new HostLibraryService(store, secrets);
        using var material = SecretMaterial.FromString("test-value");

        var updated = await service.UpdateAsync(existing, material);

        Assert.AreEqual(3, store.LoginSecretAttempts.Count);
        Assert.AreEqual(3, store.LoginSecretAttempts.Distinct().Count());
        Assert.AreEqual(1, store.LoginSecretWriteCalls);
        Assert.AreEqual(1, secrets.Saved.Count);
        Assert.AreEqual(store.LoginSecretAttempts[^1].Value, updated.CredentialReference);
    }

    [TestMethod]
    public async Task UpdateAsync_WithSecret_BackendFailureIsSanitizedAndCleanupUsesNoCancellation()
    {
        var existing = CreateStoredHost(
            "Existing",
            "existing.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null) with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = HostSecretReferences.CreateSshLogin(Guid.NewGuid(), Guid.NewGuid()).Value
        };
        existing = existing with
        {
            CredentialReference = HostSecretReferences.CreateSshLogin(existing.Id, Guid.NewGuid()).Value
        };
        var store = new FakeHostStore();
        store.Seed(existing);
        var secrets = new RecordingSecretStore
        {
            SaveFailure = new SecretStoreException(
                SecretStoreError.Locked,
                "backend-marker must not reach the UI")
        };
        using var service = new HostLibraryService(store, secrets);
        using var material = SecretMaterial.FromString("test-value");

        var exception = await Assert.ThrowsExactlyAsync<SecretStoreException>(
            () => service.UpdateAsync(existing, material));

        Assert.AreEqual(SecretStoreError.Locked, exception.Error);
        Assert.IsNull(exception.InnerException);
        Assert.IsFalse(exception.Message.Contains("backend-marker", StringComparison.Ordinal));
        Assert.IsFalse(exception.Message.Contains("ssh/", StringComparison.Ordinal));
        Assert.AreEqual(1, store.CleanupCalls);
        Assert.AreEqual(CancellationToken.None, store.LastCleanupCancellationToken);
        Assert.AreEqual(existing, await store.GetAsync(existing.Id));
    }

    [TestMethod]
    public async Task UpdateAsync_SwitchingToPromptClearsLoginReference()
    {
        var existing = CreateStoredHost(
            "Existing",
            "existing.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null) with
        {
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = HostSecretReferences.CreateSshLogin(Guid.NewGuid(), Guid.NewGuid()).Value
        };
        existing = existing with
        {
            CredentialReference = HostSecretReferences.CreateSshLogin(existing.Id, Guid.NewGuid()).Value
        };
        var store = new FakeHostStore();
        store.Seed(existing);
        using var service = new HostLibraryService(store, new NoopSecretStore());

        var updated = await service.UpdateAsync(existing with
        {
            CredentialStrategy = CredentialStrategy.AskEveryTime
        });

        Assert.IsNull(updated.CredentialReference);
        Assert.AreEqual(1, store.CleanupCalls);
    }

    [TestMethod]
    public async Task UpdateAsync_LegacyPromptReferenceSurvivesUnrelatedEdit()
    {
        var existing = CreateStoredHost(
            "Existing",
            "existing.example.com",
            "Prod",
            [],
            isPinned: false,
            lastConnected: null) with
        {
            CredentialStrategy = CredentialStrategy.AskEveryTime,
            CredentialReference = "legacy/login"
        };
        var store = new FakeHostStore();
        store.Seed(existing);
        using var service = new HostLibraryService(store, new NoopSecretStore());

        var updated = await service.UpdateAsync(existing with { Name = "Renamed" });

        Assert.AreEqual("legacy/login", updated.CredentialReference);
    }

    private static HostProfile CreateHost()
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Host",
            Address = "host.example.com",
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = "Prod",
            Tags = ["database"],
            Notes = string.Empty,
            Revision = 0
        };
    }

    private static HostProfile CreateStoredHost(
        string name,
        string address,
        string groupPath,
        IReadOnlyList<string> tags,
        bool isPinned,
        DateTimeOffset? lastConnected)
    {
        return new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
            Port = 22,
            Username = "operator",
            Protocol = ConnectionProtocol.Ssh,
            GroupPath = groupPath,
            Tags = tags,
            Notes = string.Empty,
            IsPinned = isPinned,
            LastConnectedUtc = lastConnected,
            Revision = 1
        };
    }

    private sealed class RecordingSecretStore : ISecretStore
    {
        public List<SecretReference> Saved { get; } = [];

        public Exception? SaveFailure { get; set; }

        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(false);
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SaveFailure is not null)
            {
                throw SaveFailure;
            }

            Saved.Add(reference);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopSecretStore : ISecretStore
    {
        public ValueTask<SecretMaterial?> ResolveAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<SecretMaterial?>(null);
        }

        public ValueTask<bool> ExistsAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(false);
        }

        public ValueTask SaveAsync(
            SecretReference reference,
            SecretMaterial value,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public ValueTask DeleteAsync(
            SecretReference reference,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }
}
