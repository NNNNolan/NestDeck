using Avalonia;
using Avalonia.iOS;
using Foundation;
using NestDeck.Mobile;
using NestDeck.Mobile.Ios;
using NestDeck.Mobile.Platform;

namespace NestDeck.Mobile.Ios;

[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        MobileHost.Configure(new IosMobilePlatform());
        return App.ConfigureArc(base.CustomizeAppBuilder(builder));
    }
}
