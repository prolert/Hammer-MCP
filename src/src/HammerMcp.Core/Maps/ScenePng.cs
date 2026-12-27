using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace HammerMcp.Core.Maps;

internal static class ScenePng
{
    public static byte[] Encode(int width, int height, uint[] rgb)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 2;
        Chunk(output, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var color = rgb[y * width + x];
                    row[1 + x * 3] = (byte)(color >> 16); row[2 + x * 3] = (byte)(color >> 8); row[3 + x * 3] = (byte)color;
                }
                zlib.Write(row);
            }
        }
        Chunk(output, "IDAT", compressed.ToArray());
        Chunk(output, "IEND", []);
        return output.ToArray();
    }
    private static void Chunk(Stream output, string name, byte[] bytes)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length); output.Write(size);
        var type = Encoding.ASCII.GetBytes(name); output.Write(type); output.Write(bytes);
        uint crc = 0xffffffff;
        foreach (var b in type.Concat(bytes))
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(size, ~crc); output.Write(size);
    }
}
