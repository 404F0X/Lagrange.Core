using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Lagrange.Core.Internal.Context;

/// <summary>Control response payload, retaining nonzero MSF bodies for CorrectTime.</summary>
internal static class Windows52230LinkReply
{
    private static uint Word(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset > data.Length - 4) throw new InvalidDataException("NATIVE_LINK_REPLY_TRUNCATED");
        uint value = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
        offset += 4;
        return value;
    }

    private static ReadOnlySpan<byte> String(ReadOnlySpan<byte> data, ref int offset)
    {
        uint length = Word(data, ref offset);
        if (length < 4 || length - 4 > data.Length - offset)
            throw new InvalidDataException("NATIVE_LINK_REPLY_LENGTH");
        var result = data.Slice(offset, checked((int)length - 4));
        offset += result.Length;
        return result;
    }

    public static ReadOnlyMemory<byte> Payload(ReadOnlySpan<byte> service, string command)
    {
        int offset = 0;
        var head = String(service, ref offset);
        int cursor = 8; // sequence and MSF status, independently of body acceptance
        String(head, ref cursor);
        if (!String(head, ref cursor).SequenceEqual(Encoding.UTF8.GetBytes(command)))
            throw new InvalidDataException("NATIVE_LINK_REPLY_COMMAND");
        String(head, ref cursor);
        uint compression = Word(head, ref cursor);
        String(head, ref cursor);
        var payload = String(service, ref offset);
        if ((compression & 1) == 0) return payload.ToArray();
        using var input = new MemoryStream(payload.ToArray());
        using var inflater = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        inflater.CopyTo(output);
        return output.ToArray();
    }
}
