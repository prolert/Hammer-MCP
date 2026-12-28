using System.Buffers.Binary;
using HammerMcp.Core.Images;

namespace HammerMcp.Tests;

public sealed class GpuCaptureFrameTests
{
    [Fact]
    public async Task CroppedBgraRowsPreserveDarkGeometryAndRejectBlankSurfaces()
    {
        var image = Packet(100, 100, varied: true);
        var frame = await GpuCaptureFrame.ReadAsync(new MemoryStream(image), 123, 456, TestContext.Current.CancellationToken);
        Assert.False(frame.IsBlank());
        Assert.Equal(100, frame.Width);
        Assert.Equal(40000, frame.Bgra.Length);
        var blank = await GpuCaptureFrame.ReadAsync(new MemoryStream(Packet(100, 100)), 123, 456, TestContext.Current.CancellationToken);
        Assert.True(blank.IsBlank());
    }

    [Fact]
    public async Task WrongWindowOrPaneCannotReturnAnotherCaptureAsThisViewport()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(Packet(100, 100)), 999, 456, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidDataException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(Packet(100, 100)), 123, 999, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvalidHeaderAndTruncatedPayloadAreRejectedBeforeImageUse()
    {
        var image = Packet(100, 100);
        await Assert.ThrowsAsync<EndOfStreamException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(image[..^1]), 123, 456, TestContext.Current.CancellationToken));
        image[0] = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(image), 123, 456, TestContext.Current.CancellationToken));
        image = Packet(100, 100);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(8), int.MaxValue);
        await Assert.ThrowsAsync<InvalidDataException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(image), 123, 456, TestContext.Current.CancellationToken));
        image = Packet(100, 100);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(16), 399);
        await Assert.ThrowsAsync<InvalidDataException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(image), 123, 456, TestContext.Current.CancellationToken));
        image = [.. Packet(100, 100), 0];
        await Assert.ThrowsAsync<InvalidDataException>(() => GpuCaptureFrame.ReadAsync(new MemoryStream(image), 123, 456, TestContext.Current.CancellationToken));
    }

    private static byte[] Packet(int width, int height, bool varied = false)
    {
        var packet = new byte[48 + width * height * 4];
        "HGPU0001"u8.CopyTo(packet);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), width);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(12), height);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16), width * 4);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(20), width * height * 4);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(24), 123);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(32), 456);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(40), 1000);
        if (varied) packet[48 + (50 * width + 50) * 4] = 1;
        return packet;
    }
}
