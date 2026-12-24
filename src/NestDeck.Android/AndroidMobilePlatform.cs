using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Views;
using Android.Views.InputMethods;
using AndroidX.Core.View;
using Avalonia.Android;
using Avalonia.Threading;
using NestDeck.Core.Security;
using NestDeck.Mobile.Platform;

namespace NestDeck.Mobile.Droid;

public sealed class AndroidMobilePlatform : IMobilePlatform
{
    private readonly Context _context;
    private Activity? _activity;

    private AndroidMobilePlatform(Context context)
    {
        _context = context;
    }

    public static AndroidMobilePlatform Current { get; private set; } = null!;

    public string AppDataDirectory
    {
        get
        {
            var directory = _context.FilesDir?.AbsolutePath;
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new InvalidOperationException("无法访问 Android 应用数据目录");
            }

            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public string DatabasePath => Path.Combine(AppDataDirectory, "remote.db");

    internal static void Initialize(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Current ??= new AndroidMobilePlatform(context.ApplicationContext ?? context);
    }

    internal static void Attach(Activity activity)
    {
        if (Current is not null)
        {
            Current._activity = activity;
        }
    }

    internal static void Detach(Activity activity)
    {
        if (Current is not null && ReferenceEquals(Current._activity, activity))
        {
            Current._activity = null;
        }
    }

    public ISecretStore CreateSecretStore()
    {
        return new AndroidSecretStore(_context);
    }

    public MobileViewport GetDisplayPixels()
    {
        var metrics = _activity?.Resources?.DisplayMetrics
                      ?? _context.Resources?.DisplayMetrics;
        if (metrics is null || metrics.WidthPixels <= 0 || metrics.HeightPixels <= 0)
        {
            throw new InvalidOperationException("无法读取 Android 屏幕尺寸");
        }

        return new MobileViewport(metrics.WidthPixels, metrics.HeightPixels);
    }

    public async ValueTask SetOrientationAsync(
        MobileOrientation orientation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var activity = _activity
                ?? throw new InvalidOperationException("当前没有可用于切换方向的窗口");
            activity.RequestedOrientation = orientation switch
            {
                MobileOrientation.Portrait => ScreenOrientation.Portrait,
                MobileOrientation.Landscape => ScreenOrientation.Landscape,
                _ => ScreenOrientation.Unspecified,
            };
            if (orientation != MobileOrientation.Landscape &&
                activity.Window is { DecorView: { } decorView } window)
            {
                if (WindowCompat.GetInsetsController(window, decorView) is { } controller)
                {
                    controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorDefault;
                    controller.Show(WindowInsetsCompat.Type.SystemBars());
                }

                ViewCompat.RequestApplyInsets(decorView);
            }
        });
    }

    public async ValueTask SetKeepAwakeAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var window = _activity?.Window;
            if (window is null)
            {
                if (enabled)
                {
                    throw new InvalidOperationException("当前没有可用于保持常亮的窗口");
                }

                return;
            }

            if (enabled)
            {
                window.AddFlags(WindowManagerFlags.KeepScreenOn);
            }
            else
            {
                window.ClearFlags(WindowManagerFlags.KeepScreenOn);
            }
        });
    }

    public async ValueTask<string?> GetClipboardTextAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var clipboard = _context.GetSystemService(Context.ClipboardService)
                as ClipboardManager;
            var clip = clipboard?.PrimaryClip;
            if (clip is null || clip.ItemCount == 0)
            {
                return null;
            }

            var raw = clip.GetItemAt(0)?
                .CoerceToText(_context)?
                .ToString();
            return raw is null ? null : MobileInputSanitizer.StripNulls(raw);
        });
    }

    public async ValueTask SetClipboardTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var clipboard = _context.GetSystemService(Context.ClipboardService)
                as ClipboardManager
                ?? throw new InvalidOperationException("无法访问 Android 剪贴板");
            clipboard.PrimaryClip = ClipData.NewPlainText("NestDeck", text);
        });
    }

    public void PerformHaptic()
    {
        var decorView = _activity?.Window?.DecorView;
        decorView?.PerformHapticFeedback(FeedbackConstants.KeyboardTap);
    }

    public void ShowSoftInput()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var activity = _activity;
            var window = activity?.Window;
            if (activity is null || window is null)
            {
                return;
            }

            var target = FindInputTarget(window.DecorView) ?? activity.CurrentFocus;
            if (target is null)
            {
                return;
            }

            target.Focusable = true;
            target.FocusableInTouchMode = true;
            if (!target.IsFocused)
            {
                target.RequestFocus();
            }

            ShowImeForView(activity, window, target);
            target.Post(() =>
            {
                if (!target.IsAttachedToWindow)
                {
                    return;
                }

                if (!target.IsFocused)
                {
                    target.RequestFocus();
                }

                ShowImeForView(activity, window, target);
            });
        }, DispatcherPriority.Input);
    }

    private static void ShowImeForView(Activity activity, Window window, View target)
    {
        WindowCompat.GetInsetsController(window, target)?.Show(WindowInsetsCompat.Type.Ime());
        if (activity.GetSystemService(Context.InputMethodService) is InputMethodManager imm)
        {
            imm.ShowSoftInput(target, ShowFlags.Implicit);
        }
    }

    public void HideSoftInput()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var activity = _activity;
            var window = activity?.Window;
            if (activity is null || window is null)
            {
                return;
            }

            var target = activity.CurrentFocus ?? window.DecorView;
            if (target is not null)
            {
                WindowCompat.GetInsetsController(window, target)?.Hide(WindowInsetsCompat.Type.Ime());
                if (target.WindowToken is { } token &&
                    activity.GetSystemService(Context.InputMethodService) is InputMethodManager imm)
                {
                    imm.HideSoftInputFromWindow(token, HideSoftInputFlags.None);
                }
            }
        }, DispatcherPriority.Input);
    }

    private static View? FindInputTarget(View? root)
    {
        if (root is null)
        {
            return null;
        }

        if (root is AvaloniaView)
        {
            return root;
        }

        if (root is ViewGroup group)
        {
            for (var index = 0; index < group.ChildCount; index++)
            {
                if (FindInputTarget(group.GetChildAt(index)) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }
}
