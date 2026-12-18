using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Remote.UI.Styles;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Remote.UI.Views.Sessions;

public partial class SshMonitorView : UserControl
{
    public SshMonitorView()
    {
        InitializeComponent();
        Resources[CardTokens.Key(CardTokenKind.ContentPadding)] = new Thickness(0, 12);
        Resources[ProgressTokens.Key(ProgressTokenKind.TrackHeight)] = 4d;
        SizeChanged += (_, args) => MonitorContent.Margin = new Thickness(args.NewSize.Width < 220 ? 10 : 13, 0);
        Loaded += (_, _) =>
        {
            Palette.ThemeChanged += OnThemeChanged;
            OnThemeChanged(null, EventArgs.Empty);
        };
        Unloaded += (_, _) => Palette.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs args)
    {
        var palette = Application.Current!.Resources;
        Resources[ArcDesignTokens.Key(ArcDesignTokenKind.Series2)] = palette["Accent"];
        Resources[ArcDesignTokens.Key(ArcDesignTokenKind.ControlTrack)] = palette["SurfaceSubtle"];
        foreach (var disk in this.GetVisualDescendants().OfType<Progress>().Where(bar => !bar.Classes.Contains("resource")))
        {
            SetDiskColor(disk);
        }
    }

    private void OnDiskLoaded(object? sender, RoutedEventArgs args) => SetDiskColor((Progress)sender!);

    private static void SetDiskColor(Progress disk)
    {
        var brush = Application.Current!.Resources[disk.Value >= 80 ? "Amber" : "Accent"];
        disk.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.Accent)] = brush;
        disk.Resources[ArcDesignTokens.Key(ArcDesignTokenKind.Success)] = brush;
    }
}
