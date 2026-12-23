using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Remote.Mobile;
using Remote.Mobile.Droid;
using Remote.Mobile.Platform;

namespace Remote.Mobile.Droid;

[Application(Label = "Remote")]
public sealed class RemoteAndroidApplication : AvaloniaAndroidApplication<App>
{
    private bool _avaloniaInitialized;

    protected RemoteAndroidApplication(
        nint javaReference,
        JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        // Defer Avalonia and XAML initialization out of handleBindApplication (15s PROC_START_TIMEOUT)
        // until MainActivity.OnCreate runs, preventing bg ANR kills under CoreCLR debugger profiling.
        AndroidMobilePlatform.Initialize(this);
        MobileHost.Configure(AndroidMobilePlatform.Current);
    }

    internal void EnsureAvaloniaInitialized()
    {
        if (_avaloniaInitialized)
        {
            return;
        }

        _avaloniaInitialized = true;
        base.OnCreate();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        AndroidMobilePlatform.Initialize(this);
        MobileHost.Configure(AndroidMobilePlatform.Current);
        return App.ConfigureArc(base.CustomizeAppBuilder(builder));
    }
}
