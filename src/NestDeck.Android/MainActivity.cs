using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using AndroidX.Core.View;
using Avalonia.Android;

namespace NestDeck.Mobile.Droid;

[Activity(
    Label = "NestDeck",
    Theme = "@style/NestDeckTheme",
    MainLauncher = true,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize,
    ConfigurationChanges =
        ConfigChanges.Orientation |
        ConfigChanges.ScreenSize |
        ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        AndroidMobilePlatform.Initialize(this);
        AndroidMobilePlatform.Attach(this);
        if (Application is NestDeckAndroidApplication application)
        {
            application.EnsureAvaloniaInitialized();
        }

        base.OnCreate(savedInstanceState);
        ConfigureEdgeToEdge(requestInsets: true);
    }

    protected override void OnResume()
    {
        base.OnResume();
        AndroidMobilePlatform.Attach(this);
        ConfigureEdgeToEdge(requestInsets: false);
    }

    protected override void OnDestroy()
    {
        AndroidMobilePlatform.Detach(this);
        base.OnDestroy();
    }

    private void ConfigureEdgeToEdge(bool requestInsets)
    {
        if (Window is not { } window)
        {
            return;
        }

        WindowCompat.SetDecorFitsSystemWindows(window, false);
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.SetStatusBarColor(Color.Transparent);
            window.SetNavigationBarColor(Color.Transparent);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            window.NavigationBarContrastEnforced = false;
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                window.StatusBarContrastEnforced = false;
            }
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(28) && window.Attributes is { } attributes)
        {
            var targetMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always
                : LayoutInDisplayCutoutMode.ShortEdges;
            if (attributes.LayoutInDisplayCutoutMode != targetMode)
            {
                attributes.LayoutInDisplayCutoutMode = targetMode;
                window.Attributes = attributes;
            }
        }

        if (requestInsets && window.DecorView is { } decorView)
        {
            ViewCompat.RequestApplyInsets(decorView);
        }
    }
}
