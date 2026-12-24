using Avalonia.Threading;
using Foundation;
using ObjCRuntime;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;
using UIKit;

namespace NestDeck.Mobile.Ios;

public sealed class IosMobilePlatform : IMobilePlatform
{
    public string AppDataDirectory
    {
        get
        {
            var directory = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Library");
            }

            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public string DatabasePath => Path.Combine(AppDataDirectory, "remote.db");

    public ISecretStore CreateSecretStore()
    {
        return new IosSecretStore();
    }

    public MobileViewport GetDisplayPixels()
    {
        if (!NSThread.IsMain)
        {
            MobileViewport viewport = default;
            UIApplication.SharedApplication.InvokeOnMainThread(() => viewport = ReadDisplayPixels());
            return viewport;
        }

        return ReadDisplayPixels();
    }

    private static MobileViewport ReadDisplayPixels()
    {
        var scene = FindScene();
        var window = FindKeyWindow(scene);
        var screen = scene?.Screen
            ?? (!OperatingSystem.IsIOSVersionAtLeast(26) ? UIScreen.MainScreen : null)
            ?? throw new InvalidOperationException("无法读取 iOS 屏幕信息");
        var bounds = window is not null && window.Bounds.Width > 0 && window.Bounds.Height > 0
            ? window.Bounds
            : screen.Bounds;
        var width = bounds.Width;
        var height = bounds.Height;
        var landscape = scene?.EffectiveGeometry.InterfaceOrientation is
            UIInterfaceOrientation.LandscapeLeft or
            UIInterfaceOrientation.LandscapeRight;
        if (landscape && width < height)
        {
            (width, height) = (height, width);
        }
        else if (!landscape && width > height)
        {
            (width, height) = (height, width);
        }

        var scale = screen.NativeScale > 0 ? screen.NativeScale : screen.Scale;
        if (!double.IsFinite(scale) || scale <= 0)
        {
            throw new InvalidOperationException("无法读取 iOS 屏幕缩放");
        }

        return new MobileViewport(
            (int)Math.Round(width * scale),
            (int)Math.Round(height * scale));
    }

    public async ValueTask SetOrientationAsync(
        MobileOrientation orientation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scene = FindScene()
                ?? throw new InvalidOperationException("当前没有可用的 iOS 窗口场景");
            var mask = orientation switch
            {
                MobileOrientation.Portrait => UIInterfaceOrientationMask.Portrait,
                MobileOrientation.Landscape => UIInterfaceOrientationMask.Landscape,
                _ => UIInterfaceOrientationMask.AllButUpsideDown,
            };

            // RequestGeometryUpdate reports only errors. Observe the initial and subsequent scene orientations.
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var observer = scene.AddObserver(
                "effectiveGeometry",
                NSKeyValueObservingOptions.Initial | NSKeyValueObservingOptions.New,
                _ =>
                {
                    var current = scene.EffectiveGeometry.InterfaceOrientation;
                    var currentMask = (UIInterfaceOrientationMask)(1UL << (int)current);
                    if ((mask & currentMask) != 0)
                    {
                        completion.TrySetResult();
                    }
                });
            if (completion.Task.IsCompleted)
            {
                return;
            }

            FindKeyWindow(scene)?.RootViewController?.SetNeedsUpdateOfSupportedInterfaceOrientations();
            using var request = new UIWindowSceneGeometryPreferencesIOS(mask);
            scene.RequestGeometryUpdate(request, error => completion.TrySetException(
                new InvalidOperationException($"无法切换 iOS 屏幕方向 {error.LocalizedDescription}")));
            try
            {
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException("切换 iOS 屏幕方向超时", exception);
            }
        });
    }

    public ValueTask SetKeepAwakeAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RunOnMainThreadAsync(
            () =>
            {
                UIApplication.SharedApplication.IdleTimerDisabled = enabled;
            });
    }

    public ValueTask<string?> GetClipboardTextAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RunOnMainThreadAsync(() =>
        {
            var raw = UIPasteboard.General.String;
            return raw is null ? null : MobileInputSanitizer.StripNulls(raw);
        });
    }

    public ValueTask SetClipboardTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        return RunOnMainThreadAsync(
            () =>
            {
                UIPasteboard.General.String = text;
            });
    }

    public void PerformHaptic()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (OperatingSystem.IsIOSVersionAtLeast(17, 5) &&
                FindKeyWindow() is { } window)
            {
                using var viewFeedback = UIImpactFeedbackGenerator.GetFeedbackGenerator(
                    UIImpactFeedbackStyle.Light,
                    window);
                viewFeedback.ImpactOccurred();
                return;
            }

            if (!OperatingSystem.IsIOSVersionAtLeast(17, 5))
            {
                using var feedback = new UIImpactFeedbackGenerator(
                    UIImpactFeedbackStyle.Light);
                feedback.ImpactOccurred();
            }
        });
    }

    public void ShowSoftInput()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            var window = FindKeyWindow();
            if (window is not null && !window.IsKeyWindow)
            {
                window.MakeKeyWindow();
            }
        });
    }

    public void HideSoftInput()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            FindKeyWindow()?.EndEditing(true);
            UIApplication.SharedApplication.SendAction(
                new Selector("resignFirstResponder"),
                null,
                null,
                null);
        });
    }

    private static UIWindowScene? FindScene()
    {
        var scenes = UIApplication.SharedApplication.ConnectedScenes
            .OfType<UIWindowScene>()
            .ToArray();
        return scenes.FirstOrDefault(scene => scene.ActivationState == UISceneActivationState.ForegroundActive)
            ?? scenes.FirstOrDefault(scene => scene.ActivationState == UISceneActivationState.ForegroundInactive)
            ?? scenes.FirstOrDefault();
    }

    private static UIWindow? FindKeyWindow(UIWindowScene? scene = null)
    {
        scene ??= FindScene();
        if (scene is null)
        {
            return null;
        }

        return scene.Windows.FirstOrDefault(window => window.IsKeyWindow)
            ?? scene.Windows.FirstOrDefault();
    }

    private static ValueTask RunOnMainThreadAsync(Action action)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return new ValueTask(completion.Task);
    }

    private static ValueTask<T> RunOnMainThreadAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                completion.TrySetResult(action());
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return new ValueTask<T>(completion.Task);
    }
}
