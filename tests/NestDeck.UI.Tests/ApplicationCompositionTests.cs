using System.Globalization;
using Avalonia.Automation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Connections;
using NestDeck.Core.Hosts;
using NestDeck.Core.Importing;
using NestDeck.Core.Security;
using NestDeck.Data.Connections;
using NestDeck.Data.Hosts;
using NestDeck.Services.Hosts;
using NestDeck.Resources;
using NestDeck.ViewModels.EventLogs;
using NestDeck.ViewModels.Settings;
using NestDeck.ViewModels.Workspace;
using NestDeck.Views.Workspace;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class ApplicationCompositionTests
{
    [TestMethod]
    public async Task Composition_AppliesSavedLanguageBeforeWorkspaceWindow()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        var databasePath = Path.GetFullPath(
            Path.Combine(testDirectory, "remote.db"));
        var appearancePath = Path.Combine(
            testDirectory,
            "appearance.json");
        Directory.CreateDirectory(testDirectory);
        File.WriteAllText(
            appearancePath,
            """
            {
              "version": 1,
              "theme": "light",
              "transparency": null,
              "uiLanguage": "zh-Hans"
            }
            """);
        var originalCulture = Strings.Culture;

        try
        {
            await UiTestRunner.RunAsync(async () =>
            {
                Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
                var secretStore = new UiMemorySecretStore();
                var services = new ServiceCollection();
                services.AddNestDeckApplication(databasePath);
                services.RemoveAll<ISecretStore>();
                services.AddSingleton<ISecretStore>(secretStore);

                await using var provider = services.BuildServiceProvider(
                    new ServiceProviderOptions
                    {
                        ValidateOnBuild = true,
                        ValidateScopes = true
                    });

                var appearance =
                    provider.GetRequiredService<AppearanceSettingsViewModel>();
                Assert.AreEqual("en", Strings.Culture.Name);

                appearance.ApplyStartupLanguage();
                appearance.ApplySaved();
                Assert.AreEqual("zh-Hans", Strings.Culture.Name);

                var window =
                    provider.GetRequiredService<WorkspaceWindow>();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var expected = Strings.Get(
                    "NavHosts",
                    CultureInfo.GetCultureInfo("zh-Hans"));
                await WaitUntilAsync(
                    () => window.GetVisualDescendants()
                        .OfType<Avalonia.Controls.Control>()
                        .Any(control =>
                            control.IsEffectivelyVisible &&
                            AutomationProperties.GetName(control) == expected),
                    "The workspace did not load with the saved language.");

                window.Close();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => !window.IsVisible,
                    "The composed window did not close.");
            });
        }
        finally
        {
            Strings.UseCulture(originalCulture);
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task Composition_UsesTemporaryDatabaseSharedServicesAndShutdownLifecycle()
    {
        var testDirectory = Path.Combine(
            Path.GetTempPath(),
            "NestDeck.UI.Tests",
            Guid.NewGuid().ToString("N"));
        var databasePath = Path.GetFullPath(Path.Combine(testDirectory, "remote.db"));
        Directory.CreateDirectory(testDirectory);

        try
        {
            await UiTestRunner.RunAsync(async () =>
            {
                var secretStore = new UiMemorySecretStore();
                var services = new ServiceCollection();
                services.AddNestDeckApplication(databasePath);
                services.RemoveAll<ISecretStore>();
                services.AddSingleton<ISecretStore>(_ => secretStore);

                await using var provider = services.BuildServiceProvider(
                    new ServiceProviderOptions
                    {
                        ValidateOnBuild = true,
                        ValidateScopes = true
                    });

                var hostStore = provider.GetRequiredService<IHostStore>();
                Assert.IsInstanceOfType(hostStore, typeof(SqliteHostStore));
                Assert.AreEqual(
                    databasePath,
                    ((SqliteHostStore)hostStore).DatabasePath);

                var trustRepository =
                    provider.GetRequiredService<IHostKeyTrustRepository>();
                Assert.IsInstanceOfType(
                    trustRepository,
                    typeof(SqliteHostKeyTrustRepository));
                Assert.AreEqual(
                    databasePath,
                    ((SqliteHostKeyTrustRepository)trustRepository).DatabasePath);

                Assert.AreSame(
                    hostStore,
                    provider.GetRequiredService<IHostStore>());
                Assert.AreSame(
                    secretStore,
                    provider.GetRequiredService<ISecretStore>());
                Assert.AreSame(
                    provider.GetRequiredService<WorkspaceViewModel>(),
                    provider.GetRequiredService<WorkspaceViewModel>());
                Assert.AreSame(
                    provider.GetRequiredService<EventLogViewModel>(),
                    provider.GetRequiredService<WorkspaceViewModel>().EventLog);
                Assert.AreSame(
                    provider.GetRequiredService<WorkspaceWindow>(),
                    provider.GetRequiredService<WorkspaceWindow>());
                Assert.AreSame(
                    provider.GetRequiredService<ApplicationUpdateViewModel>(),
                    provider.GetRequiredService<AppearanceSettingsViewModel>().Updates);

                var hostLibrary =
                    provider.GetRequiredService<HostLibraryService>();
                using var login = SecretMaterial.FromString(
                    Guid.NewGuid().ToString("N"));
                var host = await hostLibrary.CreateAsync(
                    new HostProfile
                    {
                        Name = "Composition host",
                        Address = "192.0.2.40",
                        Port = 22,
                        Username = "operator",
                        Protocol = ConnectionProtocol.Ssh,
                        CredentialStrategy = CredentialStrategy.StoredReference,
                        SshOptions = new SshOptions
                        {
                            AuthenticationMethod =
                                SshAuthenticationMethod.Password
                        }
                    },
                    login);

                Assert.AreEqual(1, secretStore.SaveCount);
                Assert.AreEqual(
                    1,
                    (await hostStore.ListAsync()).Count);

                var viewModel =
                    provider.GetRequiredService<WorkspaceViewModel>();
                var window =
                    provider.GetRequiredService<WorkspaceWindow>();
                var importer = viewModel.HostLibrary.Importer;
                Assert.IsNotNull(importer);
                Assert.IsTrue(viewModel.HostLibrary.HasImport);
                Assert.AreSame(viewModel, window.DataContext);

                window.Show();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Any(
                        card => card.Profile.Id == host.Id),
                    "The composed host library did not load.");

                var csvPath = Path.Combine(testDirectory, "composition-import.csv");
                File.WriteAllText(
                    csvPath,
                    "Name,Address,Port,Protocol,User,Group\r\n" +
                    "Composed import,192.0.2.41,22,ssh,operator,Imported\r\n");
                await importer.PreviewAsync([csvPath], ImportFormat.Csv);
                Assert.AreEqual(1, importer.PendingAddCount);
                await importer.CommitCommand.ExecuteAsync(null);
                await WaitUntilAsync(
                    () => viewModel.HostLibrary.Hosts.Any(
                        card => card.Name == "Composed import"),
                    "The composed host library did not refresh after import.");
                Assert.IsTrue(
                    (await hostStore.ListAsync()).Any(
                        item => item.Name == "Composed import"),
                    "The import did not write through the composed temporary database.");

                window.Close();
                Dispatcher.UIThread.RunJobs();
                await WaitUntilAsync(
                    () => !window.IsVisible,
                    "The composed window did not close.");
                await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
                    () => viewModel.ConnectHostAsync(host));
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testDirectory))
            {
                Directory.Delete(testDirectory, recursive: true);
            }
        }
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                Assert.Fail(failureMessage);
            }

            await Task.Delay(25);
        }
    }

    private static Task RunUiAsync(Func<Task> action)
    {
        return UiTestRunner.RunAsync(action);
    }
}
