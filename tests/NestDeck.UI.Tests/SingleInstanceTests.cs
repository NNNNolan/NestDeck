using NestDeck.Platform;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SingleInstanceTests
{
    [TestMethod]
    public async Task DuplicateLaunchActivatesExistingInstanceAndExitReleasesOwnership()
    {
        var endpoint = $"NestDeck-test-{Guid.NewGuid():N}";
        var timeout = TimeSpan.FromSeconds(10);
        var primaryOwnsMutex = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startListener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopPrimary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = 0;
        var primary = Task.Run(() => SingleInstance.Run(endpoint, instance =>
        {
            primaryOwnsMutex.SetResult();
            startListener.Task.WaitAsync(timeout).GetAwaiter().GetResult();
            instance.StartListening(_ =>
            {
                Interlocked.Increment(ref restored);
                return Task.FromResult(true);
            });
            stopPrimary.Task.WaitAsync(timeout).GetAwaiter().GetResult();
            return 0;
        }));

        try
        {
            await primaryOwnsMutex.Task.WaitAsync(timeout);
            var duplicate = Task.Run(() => SingleInstance.Run(endpoint, _ => -1));
            startListener.SetResult();

            Assert.AreEqual(0, await duplicate.WaitAsync(timeout));
            Assert.AreEqual(1, Volatile.Read(ref restored));
            Assert.AreEqual(0, await Task.Run(() => SingleInstance.Run(endpoint, _ => -1)).WaitAsync(timeout));
            Assert.AreEqual(2, Volatile.Read(ref restored));
            Assert.AreEqual(0, await Task.Run(() => SingleInstance.Run(endpoint, _ => -1, activateExisting: false)).WaitAsync(timeout));
            Assert.AreEqual(2, Volatile.Read(ref restored), "Automatic startup must not show an existing window.");
        }
        finally
        {
            startListener.TrySetResult();
            stopPrimary.TrySetResult();
            await primary.WaitAsync(timeout);
        }

        Assert.AreEqual(35, SingleInstance.Run(endpoint, _ => 35));
    }
}
