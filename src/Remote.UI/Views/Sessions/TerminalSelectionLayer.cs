using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TKCode.Terminal.Avalonia;

namespace Remote.UI.Views.Sessions;

internal sealed class TerminalSelectionLayer : ITerminalRenderLayer
{
    public TerminalLayerPlacement Placement => TerminalLayerPlacement.BelowText;

    public void Render(DrawingContext drawingContext, TerminalRenderContext context)
    {
        var application = Application.Current;
        if (context.Frame.Selection.Length == 0 ||
            application is null ||
            !application.TryFindResource("TerminalSelection", out var resource) ||
            resource is not IBrush brush)
        {
            return;
        }

        foreach (var span in context.Frame.Selection)
        {
            drawingContext.FillRectangle(brush, context.SpanBounds(span));
        }
    }
}
