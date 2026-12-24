using NestDeck.Protocols.Rdp.Graphics;

namespace NestDeck.Protocols.Rdp;

internal sealed partial class RdpConnection
{
    private readonly Lock _surfaceGate = new();
    private bool _graphicsActive;

    internal Lock GraphicsSurfaceGate => _surfaceGate;

    internal void ApplyGraphicsFrame(RdpGfxFrame frame)
    {
        frame.Validate();
        lock (_surfaceGate)
        {
            _graphicsActive = true;
            Framebuffer surface = Framebuffer;
            if (!ReferenceEquals(surface.Bgra, frame.Pixels))
            {
                // The graphics channel holds this gate while decoding into the borrowed buffer.
                surface = new Framebuffer(frame.Width, frame.Height, frame.Pixels, _surfaceGate);
                Framebuffer = surface;
                _orderSurface.Current = surface;
                _width = frame.Width;
                _height = frame.Height;
            }
            else { surface.MarkGraphicsFrame(frame); }
        }
    }

    internal void PublishGraphicsFrame() => FrameUpdated?.Invoke();
}
