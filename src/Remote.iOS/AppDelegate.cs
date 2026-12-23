using Avalonia;
using Avalonia.iOS;
using Foundation;
using Remote.Mobile;
using Remote.Mobile.Ios;
using Remote.Mobile.Platform;

namespace Remote.Mobile.Ios;

[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        MobileHost.Configure(new IosMobilePlatform());
        return App.ConfigureArc(base.CustomizeAppBuilder(builder));
    }
}
