using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace HammerMcp.Core.Images;

/// <summary>Bounded cropped BGRA response from the local HWND-only WGC helper; no full-window or desktop pixels.</summary>
public sealed record GpuCaptureFrame(int Width, int Height, byte[] Bgra, long FrameTime100ns)
{
    public const int MaxPixels = 16_777_216;

    public static async Task<GpuCaptureFrame> ReadAsync(Stream source, ulong expectedWindow, ulong expectedPane,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[48];
        await source.ReadExactlyAsync(header, cancellationToken);
        if (!header.AsSpan(0, 8).SequenceEqual("HGPU0001"u8)) throw Invalid();
        int width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        int height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        int stride = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
        ulong window = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24));
        ulong pane = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32));
        long time = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(40));
        if (width is < 16 or > 16384 || height is < 40 or > 16384 || (long)width * height > MaxPixels ||
            stride != width * 4 || length != (long)stride * height || window != expectedWindow || pane != expectedPane || time < 0)
            throw Invalid();
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        await source.ReadExactlyAsync(bytes, cancellationToken);
        var extra = new byte[1];
        if (await source.ReadAsync(extra, cancellationToken) != 0) throw Invalid();
        return new(width, height, bytes, time);
    }

    public bool IsBlank()
    {
        if ((long)Width * Height * 4 != Bgra.Length || Width < 16 || Height < 40 || (long)Width * Height > MaxPixels)
            throw Invalid();
        var content = new ViewportFrameContent(Width, Height);
        var pixels = MemoryMarshal.Cast<byte, uint>(Bgra);
        for (int row = 0; row < Height; row++) content.AddRow(pixels.Slice(row * Width, Width));
        return content.IsBlank();
    }

    private static InvalidDataException Invalid() => new("Invalid, oversized or mismatched GPU viewport frame.");
}
