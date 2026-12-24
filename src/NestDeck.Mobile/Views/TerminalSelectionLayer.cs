using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TKCode.Terminal.Avalonia;

namespace NestDeck.Mobile.Views;

internal sealed class TerminalSelectionLayer : ITerminalRenderLayer
{
    public TerminalLayerPlacement Placement => TerminalLayerPlacement.BelowText;

    public void Render(DrawingContext drawingContext, TerminalRenderContext context)
    {
        if (context.Frame.Selection.Length == 0 ||
            Application.Current?.TryFindResource("TerminalSelection", out var resource) != true ||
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
