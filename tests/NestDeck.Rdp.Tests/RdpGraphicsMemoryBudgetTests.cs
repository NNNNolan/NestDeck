using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Protocols.Rdp;
using NestDeck.Protocols.Rdp.Graphics;
using NestDeck.Protocols.Rdp.Pdu;
using NestDeck.Protocols.Rdp.Wire;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpGraphicsMemoryBudgetTests
{
    [TestMethod]
    public void Framebuffer_RejectsInvalidAndOverBudgetDimensionsBeforeAllocation()
    {
        Assert.ThrowsExactly<RdpProtocolException>(() => new Framebuffer(0, 720));
        Assert.ThrowsExactly<RdpProtocolException>(
            () => new Framebuffer(8193, 8192));
        Assert.ThrowsExactly<RdpProtocolException>(
            () => new Framebuffer(8193, 8192, new byte[1], new Lock()));
    }

    [TestMethod]
    public void Framebuffer_AcceptsDimensionsWithinManagedArrayLimit()
    {
        const int width = 5800;
        const int height = 5800;
        var framebuffer = new Framebuffer(width, height);

        Assert.AreEqual(width, framebuffer.Width);
        Assert.AreEqual(height, framebuffer.Height);
        Assert.AreEqual((long)width * height * 4, framebuffer.Bgra.LongLength);
    }

    [TestMethod]
    public void BitmapRectangle_RejectsDimensionsBeyondProtocolSideLimit()
    {
        var framebuffer = new Framebuffer(1920, 1080);
        var source = new byte[] { 0 };

        Assert.ThrowsExactly<RdpProtocolException>(
            () => framebuffer.ApplyRect(
                0, 0, 0, 0, 8193, 1, 32, compressed: true, source));
    }

    [TestMethod]
    public void GraphicsPipeline_RejectsOverBudgetOutputAndSurfaceDimensions()
    {
        Assert.ThrowsExactly<RdpProtocolException>(
            () => new ManagedRdpGfx(8193, 8192));

        using (var graphics = CreateConfirmedGraphics())
        {
            graphics.Feed(CreateSurface(1280, 720));
            Assert.ThrowsExactly<RdpProtocolException>(
                () => graphics.Feed(CreateSurface(0, 720)));
        }

        using (var graphics = CreateConfirmedGraphics())
        {
            Assert.ThrowsExactly<RdpProtocolException>(
                () => graphics.Feed(CreateSurface(8193, 8192)));
        }

        using (var graphics = CreateConfirmedGraphics())
        {
            Assert.ThrowsExactly<RdpProtocolException>(
                () => graphics.Feed(CreateReset(8193, 8192)));
        }
    }

    [TestMethod]
    public void GraphicsPipeline_AcceptsNormalInitialOutput()
    {
        const int width = 5800;
        const int height = 5800;
        using var graphics = new ManagedRdpGfx(width, height);
        Assert.AreEqual(width, graphics.OutputWidth);
        Assert.AreEqual(height, graphics.OutputHeight);
        Assert.AreEqual((long)width * height * 4, graphics.Output.LongLength);
    }

    [TestMethod]
    public void GraphicsPipeline_AcceptsMultipleSurfacesWithinCompatibilityBudget()
    {
        using var graphics = CreateConfirmedGraphics();

        graphics.Feed(CreateSurface(1, 4096, 4096));
        graphics.Feed(CreateSurface(2, 4096, 4096));
        graphics.Feed(CreateSurface(3, 2048, 2048));
        Assert.AreEqual(144L * 1024 * 1024, graphics.RetainedSurfaceBytes);
    }

    [TestMethod]
    public void GraphicsPipeline_AcceptsSurfaceBeyondUhdAreaWithinSurfaceBudget()
    {
        using var graphics = CreateConfirmedGraphics();

        graphics.Feed(CreateSurface(1, 8192, 4096));

        Assert.AreEqual(8192L * 4096 * 4, graphics.RetainedSurfaceBytes);
    }

    [TestMethod]
    public void GraphicsPipeline_ResetPreservesServerOwnedSurfaces()
    {
        using var graphics = CreateConfirmedGraphics();

        graphics.Feed(CreateSurface(1, 1280, 720));
        Assert.AreEqual(1280L * 720 * 4, graphics.RetainedSurfaceBytes);

        graphics.Feed(CreateReset(1280, 720));

        Assert.AreEqual(1280L * 720 * 4, graphics.RetainedSurfaceBytes);
        Assert.IsTrue(graphics.TryGetFrame(out _));
        graphics.Feed(MapOutput(1));
        Assert.AreEqual(1280L * 720 * 4, graphics.RetainedSurfaceBytes);
        graphics.Feed(StartFrame(1));
        graphics.Feed(SolidFill(1, 0xFF336699));
        graphics.Feed(EndFrame(1));
        Assert.IsTrue(graphics.TryGetFrame(out var frame));
        Assert.AreEqual(0x99, frame.Pixels[0]);
        Assert.AreEqual(0x66, frame.Pixels[1]);
        Assert.AreEqual(0x33, frame.Pixels[2]);
    }

    private static ManagedRdpGfx CreateConfirmedGraphics()
    {
        var graphics = new ManagedRdpGfx(1280, 720);
        graphics.Open();
        ConfirmCapabilities(graphics);
        return graphics;
    }

    [TestMethod]
    public void DemandActive_AcceptsNormalDesktopAndRetainsMinimumDimension()
    {
        Assert.AreEqual(200, ReadDemandActive(200, 200).Width);
        Assert.AreEqual(200, ReadDemandActive(200, 200).Height);
        Assert.AreEqual(1920, ReadDemandActive(1920, 1080).Width);
        Assert.AreEqual(1080, ReadDemandActive(1920, 1080).Height);
        Assert.AreEqual(0, ReadDemandActive(199, 200).Width);
        Assert.AreEqual(0, ReadDemandActive(8193, 4320).Width);
    }

    private static void ConfirmCapabilities(ManagedRdpGfx graphics) =>
        graphics.Feed([
            0xe0, 4, 19, 0, 0, 0, 20, 0, 0, 0, 4, 0, 8, 0, 4, 0, 0, 0, 2, 0, 0, 0
        ]);

    private static byte[] CreateSurface(int width, int height)
        => CreateSurface(1, width, height);

    private static byte[] CreateSurface(ushort id, int width, int height)
    {
        var pdu = new byte[2 + 8 + 7];
        pdu[0] = 0xe0;
        pdu[1] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), 9);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6), 15);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10), id);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12), checked((ushort)width));
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(14), checked((ushort)height));
        pdu[16] = 0x20;
        return pdu;
    }

    private static byte[] CreateReset(int width, int height)
    {
        var pdu = new byte[2 + 8 + 332];
        pdu[0] = 0xe0;
        pdu[1] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), 14);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6), 340);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(10), checked((uint)width));
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(14), checked((uint)height));
        return pdu;
    }

    private static byte[] MapOutput(ushort surfaceId)
    {
        var pdu = new byte[2 + 8 + 12];
        pdu[0] = 0xe0;
        pdu[1] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), 15);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10), surfaceId);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(14), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(18), 0);
        return pdu;
    }

    private static byte[] StartFrame(uint frameId)
    {
        var pdu = new byte[2 + 8 + 8];
        pdu[0] = 0xe0;
        pdu[1] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), 11);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(10), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(14), frameId);
        return pdu;
    }

    private static byte[] SolidFill(ushort surfaceId, uint color)
    {
        var pdu = new byte[2 + 8 + 16];
        pdu[0] = 0xe0;
        pdu[1] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10), surfaceId);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(12), color);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(18), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(20), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(24), 1);
        return pdu;
    }

    private static byte[] EndFrame(uint frameId)
    {
        var pdu = new byte[2 + 8 + 4];
        pdu[0] = 0xe0;
        pdu[1] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(10), frameId);
        return pdu;
    }

    private static Capabilities.DemandActive ReadDemandActive(int width, int height)
    {
        var body = new byte[8 + 4 + 16];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(24), checked((ushort)width));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(26), checked((ushort)height));
        var reader = new ByteReader(body);
        return Capabilities.ReadDemandActive(ref reader);
    }
}
