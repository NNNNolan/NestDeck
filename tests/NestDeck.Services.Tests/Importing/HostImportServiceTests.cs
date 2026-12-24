using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;
using NestDeck.Data.Hosts;
using NestDeck.Importers;
using NestDeck.Services.Importing;
using NestDeck.Services.Tests.Fakes;

namespace NestDeck.Services.Tests.Importing;

[TestClass]
public sealed class HostImportServiceTests
{
    [TestMethod]
    [DataRow("default")]
    [DataRow("explicit")]
    [DataRow("changed")]
    [DataRow("failure")]
    [DataRow("database")]
    [DataRow("stale")]
    public async Task OneRemoteCredentials_OnlyWritesSelectedNewRowsAfterConfirmation(string outcome)
    {
        var sshPassword = Guid.NewGuid().ToString("N");
        var rdpPassword = Guid.NewGuid().ToString("N");
        var gatewayPassword = Guid.NewGuid().ToString("N");
        var content = $$"""
            [
              {"Protocol":"SSH","ClassVersion":"Putty.SSH.V1","Address":"ssh.example.test","UserName":"me","Password":"{{sshPassword}}"},
              {"Protocol":"RDP","ClassVersion":"RDP.V1","Address":"rdp.example.test","UserName":"me","Password":"{{rdpPassword}}","GatewayMode":1,
               "GatewayHostName":"gateway.example.test","GatewayUserName":"gateway","GatewayPassword":"{{gatewayPassword}}"},
              {"Protocol":"SSH","ClassVersion":"Putty.SSH.V1","Address":"unselected.example.test","UserName":"me","Password":"{{sshPassword}}"},
              {"Protocol":"SSH","ClassVersion":"Putty.SSH.V1","Address":"prompt.example.test","UserName":"me","AskPasswordWhenConnect":true,"Password":"{{sshPassword}}"}
            ]
            """;
        using var source = TempFile.Create(".json", content);
        using var directory = TempDirectory.Create();
        using var store = new SqliteHostStore(Path.Combine(directory.Path, "remote.db"));
        var secrets = new ImportedCredentialStore { FailWrite = outcome == "failure" };
        var service = new HostImportService(new ImportEngine(), store, secrets);
        var request = new ImportRequest([source.Path]);

        try
        {
            var plan = await service.PreviewAsync(request);
            Assert.AreEqual(ImportFormat.OneRemoteJson, plan.Rows[0].Candidate.SourceFormat);
            Assert.IsTrue(plan.CanMigrateCredentials);
            Assert.IsFalse(plan.Rows[3].CanMigrateCredentials);
            Assert.AreEqual(0, secrets.SaveCount);
            Assert.IsFalse(plan.Rows.Any(row => row.Candidate.ToString().Contains(sshPassword, StringComparison.Ordinal)));
            Assert.IsFalse(plan.Diagnostics.Any(diagnostic => diagnostic.Message.Contains(rdpPassword, StringComparison.Ordinal) ||
                diagnostic.Message.Contains(gatewayPassword, StringComparison.Ordinal)));
            ImportSelection[] selected = [new(plan.Rows[0].Index), new(plan.Rows[1].Index)];

            if (outcome is "changed" or "failure" or "database")
            {
                if (outcome == "changed")
                {
                    await File.AppendAllTextAsync(source.Path, "\n");
                    content += "\n";
                }
                else if (outcome == "database")
                {
                    using var database = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = store.DatabasePath
                    }.ToString());
                    await database.OpenAsync();
                    using var command = database.CreateCommand();
                    command.CommandText = """
                        CREATE TRIGGER RejectImportedHost BEFORE INSERT ON HostProfiles
                        BEGIN
                            SELECT RAISE(ABORT, 'Injected import commit failure');
                        END;
                        """;
                    await command.ExecuteNonQueryAsync();
                }

                var error = await Assert.ThrowsExactlyAsync<ImportFormatException>(() =>
                    service.CommitWithCredentialsAsync(plan, selected));
                Assert.AreEqual(outcome == "changed" ? "credential-source-changed" : "credential-migration-failed", error.Code);
                Assert.AreEqual(outcome switch { "changed" => 0, "failure" => 2, _ => 3 }, secrets.SaveCount);
                Assert.IsEmpty(secrets.Passwords);
                Assert.HasCount(0, await store.ListAsync());
            }
            else if (outcome == "stale")
            {
                var initial = await service.CommitAsync(plan, [selected[0]]);
                Assert.AreEqual(1, initial.Added);
                var stale = await service.CommitWithCredentialsAsync(plan, selected);
                Assert.IsNotNull(stale.RefreshedPlan);
                Assert.AreEqual(0, secrets.SaveCount);
                Assert.HasCount(1, await store.ListAsync());
            }
            else
            {
                var result = outcome == "default"
                    ? await service.CommitAsync(plan, selected)
                    : await service.CommitWithCredentialsAsync(plan, selected);
                Assert.AreEqual(2, result.Added);
                var hosts = await store.ListAsync();
                Assert.HasCount(2, hosts);
                if (outcome == "default")
                {
                    Assert.AreEqual(0, secrets.SaveCount);
                    Assert.IsTrue(hosts.All(host => host.CredentialStrategy == CredentialStrategy.AskEveryTime));
                }
                else
                {
                    var ssh = hosts.Single(host => host.Protocol == ConnectionProtocol.Ssh);
                    var rdp = hosts.Single(host => host.Protocol == ConnectionProtocol.Rdp);
                    Assert.IsTrue(HostSecretReferences.TryGetSshLogin(ssh.Id, ssh.CredentialReference, out var sshRef));
                    Assert.IsTrue(HostSecretReferences.TryGetRdpLogin(rdp.Id, rdp.CredentialReference, out var rdpRef));
                    Assert.IsTrue(HostSecretReferences.TryGetRdpGateway(rdp.Id, rdp.RdpOptions?.GatewayCredentialReference, out var gatewayRef));
                    Assert.IsTrue(secrets.Passwords[sshRef] == sshPassword);
                    Assert.IsTrue(secrets.Passwords[rdpRef] == rdpPassword);
                    Assert.IsTrue(secrets.Passwords[gatewayRef] == gatewayPassword);

                    var repeat = await service.PreviewAsync(request);
                    Assert.IsFalse(repeat.Rows[0].CanMigrateCredentials);
                    Assert.IsFalse(repeat.Rows[1].CanMigrateCredentials);
                    var skipped = await service.CommitWithCredentialsAsync(repeat, selected);
                    Assert.AreEqual(0, skipped.Added);
                    Assert.AreEqual(3, secrets.SaveCount);
                }
            }

            Assert.IsTrue(content == await File.ReadAllTextAsync(source.Path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed class ImportedCredentialStore : ISecretStore
    {
        public bool FailWrite { get; init; }
        public int SaveCount { get; private set; }
        public Dictionary<SecretReference, string> Passwords { get; } = [];

        public ValueTask<bool> ExistsAsync(SecretReference reference, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Passwords.ContainsKey(reference));

        public ValueTask<SecretMaterial?> ResolveAsync(SecretReference reference, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Passwords.TryGetValue(reference, out var value) ? SecretMaterial.FromString(value) : null);

        public ValueTask SaveAsync(SecretReference reference, SecretMaterial value, CancellationToken cancellationToken)
        {
            Passwords.Add(reference, value.CopyAsString());
            if (++SaveCount == 2 && FailWrite)
            {
                throw new SecretStoreException(SecretStoreError.Write, "Injected credential storage failure.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(SecretReference reference, CancellationToken cancellationToken)
        {
            Passwords.Remove(reference);
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    public async Task MixedMottyPreviewIsReadOnlyAndSecondCommitDoesNotDuplicate()
    {
        const string secret = "source-secret-sentinel-4f72";
        var content = """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                {
                  "id": "linux-1",
                  "label": "Linux",
                  "address": "linux.example.com",
                  "user": "alice",
                  "port": 22,
                  "group": "Prod",
                  "tags": ["base"],
                  "credential": "__SECRET__"
                },
                {
                  "id": "linux-1",
                  "label": "Linux duplicate",
                  "address": "linux.example.com",
                  "user": "alice",
                  "port": 22,
                  "group": "Prod",
                  "tags": ["base"]
                },
                {
                  "id": "route-1",
                  "label": "Route",
                  "address": "route.example.com",
                  "user": "bob",
                  "port": 22,
                  "proxy": { "kind": "socks5", "address": "proxy.example.com:1080" }
                },
                {
                  "id": "rdp-1",
                  "label": "Office",
                  "address": "rdp.example.com",
                  "user": "CORP\\carol",
                  "port": 3389,
                  "protocol": "rdp",
                  "group": "Office",
                  "tags": ["windows"]
                },
                {
                  "label": "Anonymous",
                  "address": "anon.example.com",
                  "user": "dave",
                  "port": 22,
                  "secrets": ["__SECRET__"]
                },
                {
                  "label": "Anonymous duplicate",
                  "address": "anon.example.com",
                  "user": "dave",
                  "port": 22
                }
              ]
            }
            """.Replace("__SECRET__", secret, StringComparison.Ordinal);
        using var file = TempFile.Create(".json", content);
        var store = new FakeHostStore();
        var service = CreateService(store);
        var request = new ImportRequest([file.Path], ImportFormat.Motty);

        var plan = await service.PreviewAsync(request);

        Assert.IsTrue(plan.IsComplete);
        Assert.AreEqual(6, plan.Rows.Count);
        Assert.AreEqual(3, plan.Rows.Count(row => row.IsSelectable));
        Assert.AreEqual(1, plan.Rows.Count(row => row.State == ImportPlanState.Blocked));
        Assert.AreEqual(2, plan.Rows.Count(row => row.State == ImportPlanState.Conflict));
        var anonymous = plan.Rows.Single(row =>
            row.Candidate.Host.Name == "Anonymous");
        Assert.IsNull(anonymous.Candidate.StableSourceKey);
        Assert.AreEqual("hosts[4]", anonymous.Candidate.Location.RecordId);
        Assert.IsTrue(plan.Diagnostics.Any(item => item.Code == "motty-route-unsupported"));
        Assert.IsTrue(plan.Diagnostics.Any(item => item.Code == "motty-route-unverified"));
        Assert.IsFalse(plan.Diagnostics.Any(item =>
            item.Message.Contains(secret, StringComparison.Ordinal)));

        var before = await store.GetImportCatalogAsync();
        Assert.AreEqual(0, before.Hosts.Count);
        Assert.AreEqual(0, before.SourceBindings.Count);
        Assert.AreEqual(content, await File.ReadAllTextAsync(file.Path));

        var first = await service.CommitAsync(
            plan,
            plan.Rows
                .Where(row => row.State == ImportPlanState.New)
                .Select(row => new ImportSelection(row.Index))
                .ToArray());

        Assert.AreEqual(3, first.Added);
        Assert.AreEqual(0, first.Updated);
        Assert.AreEqual(3, first.Skipped);
        Assert.AreEqual(0, first.Failed);
        Assert.AreEqual(3, first.Blocked);
        Assert.IsNull(first.RefreshedPlan);

        var afterFirst = await store.GetImportCatalogAsync();
        Assert.AreEqual(3, afterFirst.Hosts.Count);
        Assert.AreEqual(2, afterFirst.SourceBindings.Count);

        var secondPlan = await service.PreviewAsync(request);
        var second = await service.CommitAsync(
            secondPlan,
            secondPlan.Rows
                .Where(row => row.IsSelectable)
                .Select(row => new ImportSelection(row.Index))
                .ToArray());

        Assert.AreEqual(0, second.Added);
        Assert.AreEqual(0, second.Updated);
        Assert.AreEqual(0, second.Failed);
        Assert.AreEqual(secondPlan.Rows.Count, second.Skipped);
        Assert.IsNull(second.RefreshedPlan);

        var afterSecond = await store.GetImportCatalogAsync();
        Assert.AreEqual(3, afterSecond.Hosts.Count);
        Assert.AreEqual(2, afterSecond.SourceBindings.Count);
        Assert.AreEqual(content, await File.ReadAllTextAsync(file.Path));
    }

    [TestMethod]
    public async Task MottyStableIdIsCaseSensitiveAndCannotMoveToAnotherEndpoint()
    {
        var initialContent = """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "id": "NodeA", "label": "Upper", "address": "same.example.com", "user": "alice", "port": 22 },
                { "id": "nodea", "label": "Lower", "address": "same.example.com", "user": "alice", "port": 22 }
              ]
            }
            """;
        using var initial = TempFile.Create(".json", initialContent);
        var store = new FakeHostStore();
        var service = CreateService(store);

        var initialPlan = await service.PreviewAsync(
            new ImportRequest([initial.Path], ImportFormat.Motty));
        Assert.AreEqual(2, initialPlan.Rows.Count(row => row.State == ImportPlanState.New));
        Assert.IsTrue(initialPlan.Rows.Any(row =>
            row.Candidate.StableSourceKey ==
            new ImportSourceKey(ImportFormat.Motty, "NodeA")));

        var added = await service.CommitAsync(
            initialPlan,
            initialPlan.Rows.Select(row => new ImportSelection(row.Index)).ToArray());
        Assert.AreEqual(2, added.Added);
        var originalCatalog = await store.GetImportCatalogAsync();
        Assert.AreEqual(2, originalCatalog.Hosts.Count);
        Assert.AreEqual(2, originalCatalog.SourceBindings.Count);

        var sameId = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "id": "NodeA", "label": "Upper", "address": "same.example.com", "user": "alice", "port": 22, "tags": ["changed"] }
              ]
            }
            """);
        using (sameId)
        {
            var samePlan = await service.PreviewAsync(
                new ImportRequest([sameId.Path], ImportFormat.Motty));
            var row = samePlan.Rows.Single();
            Assert.AreEqual(ImportPlanState.Existing, row.State);
            Assert.AreEqual(ImportUpdateFields.Tags, row.AvailableUpdates);
        }

        using var moved = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "id": "NodeA", "label": "Moved", "address": "other.example.com", "user": "alice", "port": 22 }
              ]
            }
            """);
        var movedPlan = await service.PreviewAsync(
            new ImportRequest([moved.Path], ImportFormat.Motty));
        var movedRow = movedPlan.Rows.Single();
        Assert.AreEqual(ImportPlanState.Conflict, movedRow.State);
        Assert.AreEqual("source-binding-endpoint-conflict", movedRow.ReasonCode);
        Assert.AreEqual(
            new ImportSourceKey(ImportFormat.Motty, "NodeA"),
            movedRow.Candidate.StableSourceKey);

        var movedResult = await service.CommitAsync(
            movedPlan,
            [new ImportSelection(movedRow.Index)]);
        Assert.AreEqual(0, movedResult.Added);
        Assert.AreEqual(0, movedResult.Updated);
        Assert.AreEqual(1, movedResult.Blocked);
        var afterMoved = await store.GetImportCatalogAsync();
        Assert.AreEqual(2, afterMoved.Hosts.Count);
        CollectionAssert.AreEquivalent(
            new[] { "Upper", "Lower" },
            afterMoved.Hosts.Select(host => host.Name).ToArray());
        Assert.IsTrue(afterMoved.Hosts.All(host =>
            host.Address == "same.example.com"));
        Assert.IsFalse(afterMoved.Hosts.Any(host =>
            host.Name == "Moved" || host.Address == "other.example.com"));
        Assert.IsTrue(originalCatalog.Hosts
            .Select(host => (host.Id, host.Revision))
            .ToHashSet()
            .SetEquals(afterMoved.Hosts.Select(host => (host.Id, host.Revision))));
        CollectionAssert.AreEquivalent(
            originalCatalog.SourceBindings.ToArray(),
            afterMoved.SourceBindings.ToArray());
        CollectionAssert.AreEquivalent(
            new[]
            {
                new ImportSourceKey(ImportFormat.Motty, "NodeA"),
                new ImportSourceKey(ImportFormat.Motty, "nodea")
            },
            afterMoved.SourceBindings
                .Select(binding => binding.Source)
                .ToArray());

        using var missing = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "label": "No id", "address": "same.example.com", "user": "alice", "port": 22 }
              ]
            }
            """);
        var missingPlan = await service.PreviewAsync(
            new ImportRequest([missing.Path], ImportFormat.Motty));
        var missingRow = missingPlan.Rows.Single();
        Assert.AreEqual("hosts[0]", missingRow.Candidate.Location.RecordId);
        Assert.IsNull(missingRow.Candidate.StableSourceKey);
        Assert.AreEqual(ImportPlanState.Conflict, missingRow.State);
        Assert.AreEqual("multiple-existing-matches", missingRow.ReasonCode);
        Assert.IsTrue(missingPlan.Diagnostics.Any(item => item.Code == "motty-stable-id-missing"));
    }

    [TestMethod]
    public async Task StableAndAnonymousRowsAtOneEndpointOnlyKeepStableRecordsSeparate()
    {
        using var file = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "id": "stable-a", "label": "A", "address": "shared.example.com", "user": "alice", "port": 22 },
                { "id": "stable-b", "label": "B", "address": "shared.example.com", "user": "alice", "port": 22 },
                { "label": "Anonymous", "address": "shared.example.com", "user": "alice", "port": 22 }
              ]
            }
            """);
        var store = new FakeHostStore();
        var service = CreateService(store);
        var request = new ImportRequest([file.Path], ImportFormat.Motty);

        var plan = await service.PreviewAsync(request);

        Assert.AreEqual(2, plan.Rows.Count(row => row.State == ImportPlanState.New));
        var anonymous = plan.Rows.Single(row =>
            row.Candidate.SourceFormat == ImportFormat.Motty &&
            row.Candidate.StableSourceKey is null);
        Assert.AreEqual(ImportPlanState.Conflict, anonymous.State);
        Assert.AreEqual("batch-endpoint-conflict", anonymous.ReasonCode);

        var added = await service.CommitAsync(
            plan,
            plan.Rows
                .Where(row => row.State == ImportPlanState.New)
                .Select(row => new ImportSelection(row.Index))
                .ToArray());
        Assert.AreEqual(2, added.Added);
        Assert.AreEqual(2, (await store.GetImportCatalogAsync()).Hosts.Count);
    }

    [TestMethod]
    public async Task UpdateTagsOnlyPreservesCredentialReferencesAndUnselectedFields()
    {
        using var file = TempFile.Create(
            ".csv",
            """
            name,address,port,user,protocol,group,tags
            Imported,prod.example.com,22,alice,ssh,Imported/Group,"new,extra"
            """);
        var connectedAt = new DateTimeOffset(2026, 12, 6, 8, 30, 0, TimeSpan.FromHours(8));
        var existing = HostProfileRules.NormalizeOrThrow(CreateStoredHost(
            "Original",
            "prod.example.com",
            22,
            "alice",
            ConnectionProtocol.Ssh,
            "Prod",
            ["old"]) with
        {
            Notes = "keep-note",
            IsPinned = true,
            LastConnectedUtc = connectedAt,
            CredentialStrategy = CredentialStrategy.StoredReference,
            CredentialReference = "credential-ref",
            SshOptions = new SshOptions
            {
                DefaultEntry = SshDefaultEntry.Terminal,
                OpenSftpOnConnected = false
            }
        });
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Csv));
        var row = plan.Rows.Single();
        Assert.AreEqual(ImportPlanState.Existing, row.State);
        Assert.AreEqual(existing.Id, row.ExistingHostId);
        Assert.AreEqual(
            ImportUpdateFields.Name | ImportUpdateFields.Group | ImportUpdateFields.Tags,
            row.AvailableUpdates);

        var result = await service.CommitAsync(
            plan,
            [new ImportSelection(row.Index, ImportUpdateFields.Tags)]);

        Assert.AreEqual(0, result.Added);
        Assert.AreEqual(1, result.Updated);
        Assert.AreEqual(0, result.Failed);
        var updated = await store.GetAsync(existing.Id);
        Assert.IsNotNull(updated);
        Assert.AreEqual("Original", updated.Name);
        Assert.AreEqual("Prod", updated.GroupPath);
        Assert.AreEqual("keep-note", updated.Notes);
        Assert.IsTrue(updated.IsPinned);
        Assert.AreEqual(connectedAt.ToUniversalTime(), updated.LastConnectedUtc);
        Assert.AreEqual(CredentialStrategy.StoredReference, updated.CredentialStrategy);
        Assert.AreEqual("credential-ref", updated.CredentialReference);
        Assert.AreEqual(SshDefaultEntry.Terminal, updated.SshOptions.DefaultEntry);
        Assert.AreEqual(false, updated.SshOptions.OpenSftpOnConnected);
        Assert.AreEqual(existing.Revision + 1, updated.Revision);
        CollectionAssert.AreEqual(
            new[] { "new", "extra" },
            updated.Tags.ToArray());
    }

    [TestMethod]
    public async Task PreviewAndCommitTargetGroupContractPreservesOrClears()
    {
        using var file = TempFile.Create(
            ".csv",
            """
            name,address,port,user,protocol,group
            Imported A,a.example.com,22,alice,ssh,Imported/A
            Imported B,b.example.com,22,alice,ssh,Imported/B
            """);
        var first = CreateStoredHost(
            "Original A",
            "a.example.com",
            groupPath: "Prod");
        var second = CreateStoredHost(
            "Original B",
            "b.example.com",
            groupPath: "Prod");
        var store = new FakeHostStore();
        store.Seed(first);
        store.Seed(second);
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Csv));
        var firstRow = plan.Rows.Single(row => row.ExistingHostId == first.Id);
        Assert.AreEqual(ImportPlanState.Existing, firstRow.State);
        Assert.AreNotEqual(
            ImportUpdateFields.None,
            firstRow.AvailableUpdates & ImportUpdateFields.Group);

        var preserved = await service.CommitAsync(
            plan,
            [new ImportSelection(firstRow.Index, ImportUpdateFields.Group)]);
        Assert.AreEqual(1, preserved.Updated);
        Assert.AreEqual("Imported/A", (await store.GetAsync(first.Id))!.GroupPath);

        plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Csv));
        var secondRow = plan.Rows.Single(row => row.ExistingHostId == second.Id);
        Assert.AreEqual(ImportPlanState.Existing, secondRow.State);
        Assert.AreNotEqual(
            ImportUpdateFields.None,
            secondRow.AvailableUpdates & ImportUpdateFields.Group);

        var cleared = await service.CommitAsync(
            plan,
            [new ImportSelection(secondRow.Index, ImportUpdateFields.Group)],
            targetGroup: string.Empty);
        Assert.AreEqual(1, cleared.Updated);
        Assert.AreEqual(string.Empty, (await store.GetAsync(second.Id))!.GroupPath);
        Assert.AreEqual("Imported/A", (await store.GetAsync(first.Id))!.GroupPath);
    }

    [TestMethod]
    public async Task NewHostsKeepPrivateKeyPathButDropSecretReferences()
    {
        const string loginSecret = "{{SECRET_pm38d1wa}}";
        const string gatewaySecret = "{{SECRET_lq92ef17}}";
        var content = """
            [
              {
                "Id": "sftp-new",
                "Protocol": "SFTP",
                "ClassVersion": "SFTP.V1",
                "DisplayName": "Files",
                "Address": "files.example.com",
                "Port": "22",
                "UserName": "alice",
                "Password": "__LOGIN_SECRET__",
                "UsePrivateKeyForConnect": true,
                "PrivateKey": "C:\\keys\\alice.pem",
                "StartupPath": "/srv/app"
              },
              {
                "Id": "rdp-gateway",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Gateway",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "GatewayMode": 1,
                "GatewayHostName": "gateway.example.com",
                "GatewayPort": 443,
                "GatewayUserName": "gateway-user",
                "GatewayPassword": "__GATEWAY_SECRET__"
              }
            ]
            """
            .Replace("__LOGIN_SECRET__", loginSecret, StringComparison.Ordinal)
            .Replace("__GATEWAY_SECRET__", gatewaySecret, StringComparison.Ordinal);
        using var file = TempFile.Create(".json", content);
        var store = new FakeHostStore();
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.OneRemoteJson));

        Assert.AreEqual(2, plan.Rows.Count(row => row.State == ImportPlanState.New));
        Assert.IsFalse(plan.Diagnostics.Any(item =>
            item.Message.Contains(loginSecret, StringComparison.Ordinal)));
        Assert.IsFalse(plan.Diagnostics.Any(item =>
            item.Message.Contains(gatewaySecret, StringComparison.Ordinal)));

        var result = await service.CommitAsync(
            plan,
            plan.Rows
                .Where(row => row.State == ImportPlanState.New)
                .Select(row => new ImportSelection(row.Index))
                .ToArray());

        Assert.AreEqual(2, result.Added);
        Assert.AreEqual(0, result.Failed);
        var catalog = await store.GetImportCatalogAsync();
        var files = catalog.Hosts.Single(host => host.Protocol == ConnectionProtocol.Ssh);
        Assert.AreEqual("C:\\keys\\alice.pem", files.PrivateKeyReference);
        Assert.IsNull(files.CredentialReference);
        Assert.IsNull(files.SshOptions.PrivateKeyPassphraseReference);

        var gateway = catalog.Hosts.Single(host => host.Protocol == ConnectionProtocol.Rdp);
        Assert.IsNull(gateway.CredentialReference);
        Assert.IsNull(gateway.RdpOptions.GatewayCredentialReference);
        Assert.AreEqual("gateway.example.com", gateway.RdpOptions.GatewayHost);
        Assert.AreEqual("gateway-user", gateway.RdpOptions.GatewayUsername);
    }

    [TestMethod]
    public async Task SameEndpointTerminalSftpAndRdpDomainsRemainDistinct()
    {
        using var file = TempFile.Create(
            ".json",
            """
            [
              {
                "Id": "display-only",
                "Protocol": "SSH",
                "ClassVersion": "Putty.SSH.V1",
                "DisplayName": "Terminal",
                "Address": "same.example.com",
                "Port": "22",
                "UserName": "alice"
              },
              {
                "Id": "display-only",
                "Protocol": "SFTP",
                "ClassVersion": "SFTP.V1",
                "DisplayName": "Files",
                "Address": "same.example.com",
                "Port": "22",
                "UserName": "alice",
                "UsePrivateKeyForConnect": true,
                "PrivateKey": "C:\\keys\\alice.pem"
              },
              {
                "Id": "display-only",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Corp",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "Domain": "CORP"
              },
              {
                "Id": "display-only",
                "Protocol": "RDP",
                "ClassVersion": "RDP.V1",
                "DisplayName": "Lab",
                "Address": "rdp.example.com",
                "Port": "3389",
                "UserName": "alice",
                "Domain": "LAB"
              }
            ]
            """);
        var terminal = CreateStoredHost(
            "Terminal",
            "same.example.com",
            22,
            "alice",
            ConnectionProtocol.Ssh);
        var files = CreateStoredHost(
            "Files",
            "same.example.com",
            22,
            "alice",
            ConnectionProtocol.Ssh,
            sshDefaultEntry: SshDefaultEntry.Sftp);
        var corp = CreateStoredHost(
            "Corp",
            "rdp.example.com",
            3389,
            "alice",
            ConnectionProtocol.Rdp,
            rdpDomain: "CORP");
        var lab = CreateStoredHost(
            "Lab",
            "rdp.example.com",
            3389,
            "alice",
            ConnectionProtocol.Rdp,
            rdpDomain: "LAB");
        var store = new FakeHostStore();
        store.Seed(terminal, files, corp, lab);
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.OneRemoteJson));

        Assert.AreEqual(4, plan.Rows.Count);
        Assert.AreEqual(4, plan.Rows.Count(row => row.State == ImportPlanState.Existing));
        Assert.AreEqual(0, plan.Rows.Count(row =>
            row.State is ImportPlanState.Conflict or ImportPlanState.Blocked));
        Assert.AreEqual(
            4,
            plan.Rows.Select(row => row.ExistingHostId).Distinct().Count());
        Assert.IsTrue(plan.Rows.All(row => row.AvailableUpdates == ImportUpdateFields.None));
    }

    [TestMethod]
    public async Task StalePlanReturnsRefreshedPlanWithoutPartialWrites()
    {
        using var file = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "id": "new-1", "label": "New", "address": "new.example.com", "user": "alice", "port": 22 }
              ]
            }
            """);
        var store = new FakeHostStore();
        var service = CreateService(store);
        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Motty));
        Assert.AreEqual(ImportPlanState.New, plan.Rows.Single().State);

        var unrelated = CreateStoredHost("Other", "other.example.com");
        store.Seed(unrelated);

        var result = await service.CommitAsync(
            plan,
            [new ImportSelection(plan.Rows.Single().Index)]);

        Assert.AreEqual(0, result.Added);
        Assert.AreEqual(0, result.Updated);
        Assert.AreEqual(1, result.Skipped);
        Assert.AreEqual(0, result.Failed);
        Assert.IsNotNull(result.RefreshedPlan);
        Assert.AreEqual(ImportPlanState.New, result.RefreshedPlan.Rows.Single().State);
        Assert.IsTrue(result.RefreshedPlan.Diagnostics.Any(item => item.Code == "import-plan-stale"));

        var current = await store.GetImportCatalogAsync();
        Assert.AreEqual(1, current.Hosts.Count);
        Assert.AreEqual(unrelated.Id, current.Hosts.Single().Id);
        Assert.AreEqual(0, current.SourceBindings.Count);
    }

    [TestMethod]
    public async Task AutoMixedFilesKeepPerCandidateSourceFormatForStableBindings()
    {
        using var directory = TempDirectory.Create();
        directory.Write(
            "motty.json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                { "id": "mixed-stable", "label": "Motty", "address": "motty.example.com", "user": "alice", "port": 22 }
              ]
            }
            """);
        directory.Write(
            "generic.csv",
            """
            name,address,port,user,protocol
            Csv,csv.example.com,22,bob,ssh
            """);
        var store = new FakeHostStore();
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([directory.Path], ImportFormat.Auto));

        Assert.AreEqual(2, plan.Rows.Count);
        Assert.IsTrue(plan.Rows.Any(row => row.Candidate.SourceFormat == ImportFormat.Motty));
        Assert.IsTrue(plan.Rows.Any(row => row.Candidate.SourceFormat == ImportFormat.Csv));

        var result = await service.CommitAsync(
            plan,
            plan.Rows
                .Where(row => row.State == ImportPlanState.New)
                .Select(row => new ImportSelection(row.Index))
                .ToArray());

        Assert.AreEqual(2, result.Added);
        var catalog = await store.GetImportCatalogAsync();
        Assert.AreEqual(2, catalog.Hosts.Count);
        Assert.AreEqual(1, catalog.SourceBindings.Count);
        Assert.AreEqual(
            new ImportSourceKey(ImportFormat.Motty, "mixed-stable"),
            catalog.SourceBindings.Single().Source);
    }

    [TestMethod]
    public async Task MultipleAnonymousUpdatesOfOneHostAreNotSelectedTwice()
    {
        using var file = TempFile.Create(
            ".csv",
            """
            name,address,port,user,protocol,group,tags
            First,shared.example.com,22,alice,ssh,Prod,first
            Second,shared.example.com,22,alice,ssh,Prod,second
            """);
        var existing = CreateStoredHost(
            "Original",
            "shared.example.com",
            22,
            "alice",
            ConnectionProtocol.Ssh,
            "Prod",
            ["old"]);
        var store = new FakeHostStore();
        store.Seed(existing);
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Csv));

        Assert.AreEqual(1, plan.Rows.Count(row => row.State == ImportPlanState.Existing));
        var duplicate = plan.Rows.Single(row => row.State == ImportPlanState.Conflict);
        Assert.AreEqual("batch-endpoint-conflict", duplicate.ReasonCode);

        var result = await service.CommitAsync(
            plan,
            plan.Rows
                .Where(row => row.IsSelectable)
                .Select(row => new ImportSelection(row.Index, ImportUpdateFields.Tags))
                .ToArray());

        Assert.AreEqual(0, result.Added);
        Assert.AreEqual(1, result.Updated);
        Assert.AreEqual(1, result.Blocked);
        var current = await store.GetImportCatalogAsync();
        Assert.AreEqual(1, current.Hosts.Count);
        CollectionAssert.AreEqual(new[] { "first" }, current.Hosts.Single().Tags.ToArray());
    }

    [TestMethod]
    public async Task InvalidMottyRecordIdIsBlockedInsteadOfTreatedAsAnonymous()
    {
        using var file = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                {
                  "id": "bad\nid",
                  "label": "Invalid",
                  "address": "invalid.example.com",
                  "user": "alice",
                  "port": 22
                }
              ]
            }
            """);
        var store = new FakeHostStore();
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Motty));

        var row = plan.Rows.Single();
        Assert.AreEqual(ImportPlanState.Blocked, row.State);
        Assert.AreEqual("motty-record-id-invalid", row.ReasonCode);
        Assert.AreEqual("hosts[0]", row.Candidate.Location.RecordId);
        Assert.IsNull(row.Candidate.StableSourceKey);
        Assert.IsFalse(row.Candidate.Location.ToString().Contains('\n'));
        Assert.IsFalse(plan.Diagnostics.Any(item =>
            item.Location.ToString().Contains('\n')));
        Assert.IsTrue(plan.Diagnostics.Any(item =>
            item.Code == "motty-record-id-invalid"));
    }

    [TestMethod]
    public async Task WhitespaceMottyRecordIdIsBlockedAndKeepsRowIdentity()
    {
        using var file = TempFile.Create(
            ".json",
            """
            {
              "format": "motty-host-catalog",
              "version": 4,
              "hosts": [
                {
                  "id": "   ",
                  "label": "Blank",
                  "address": "blank.example.com",
                  "user": "alice",
                  "port": 22
                }
              ]
            }
            """);
        var store = new FakeHostStore();
        var service = CreateService(store);

        var plan = await service.PreviewAsync(
            new ImportRequest([file.Path], ImportFormat.Motty));

        var row = plan.Rows.Single();
        Assert.AreEqual(ImportPlanState.Blocked, row.State);
        Assert.AreEqual("motty-record-id-invalid", row.ReasonCode);
        Assert.IsNull(row.Candidate.StableSourceKey);
        Assert.AreEqual("hosts[0]", row.Candidate.Location.RecordId);
        Assert.IsTrue(plan.Diagnostics.Any(item =>
            item.Code == "motty-stable-id-invalid"));
        Assert.IsFalse(plan.Diagnostics.Any(item =>
            item.Code == "motty-stable-id-missing"));
    }

    private static HostImportService CreateService(FakeHostStore store)
    {
        return new HostImportService(new ImportEngine(), store);
    }

    private static HostProfile CreateStoredHost(
        string name,
        string address,
        int port = 22,
        string username = "alice",
        ConnectionProtocol protocol = ConnectionProtocol.Ssh,
        string groupPath = "",
        IReadOnlyList<string>? tags = null,
        string rdpDomain = "",
        SshDefaultEntry sshDefaultEntry = SshDefaultEntry.Terminal)
    {
        var host = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            Address = address,
            Port = port,
            Username = username,
            Protocol = protocol,
            GroupPath = groupPath,
            Tags = tags ?? Array.Empty<string>(),
            Revision = 1,
            SshOptions = protocol == ConnectionProtocol.Ssh
                ? new SshOptions
                {
                    DefaultEntry = sshDefaultEntry,
                    OpenSftpOnConnected = sshDefaultEntry == SshDefaultEntry.Sftp
                }
                : new SshOptions(),
            RdpOptions = protocol == ConnectionProtocol.Rdp
                ? new RdpOptions { Domain = rdpDomain }
                : new RdpOptions()
        };
        return HostProfileRules.NormalizeOrThrow(host);
    }

    private sealed class TempFile : IDisposable
    {
        private TempFile(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempFile Create(string extension, string content)
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"remote-import-{Guid.NewGuid():N}{extension}");
            File.WriteAllText(path, content);
            return new TempFile(path);
        }

        public void Dispose()
        {
            File.Delete(Path);
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"remote-import-{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public void Write(string name, string content)
        {
            File.WriteAllText(System.IO.Path.Combine(Path, name), content);
        }

        public void Dispose()
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
