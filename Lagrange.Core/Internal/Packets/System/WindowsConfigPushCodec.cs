using System.Buffers.Binary;
using System.Text;

namespace Lagrange.Core.Internal.Packets.System;

internal sealed record WindowsConfigPushRequest(
    int Version, int RequestId, string Servant, string Function, int Type, byte[] Data, long Sequence);

/// <summary>The ConfigPush UniPacket/JCE schema only. Request IDs are not SSO sequences.</summary>
internal static class WindowsConfigPushCodec
{
    internal const string Servant = "QQService.ConfigPushSvc.MainServant";

    internal static WindowsConfigPushRequest Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new Reader(payload);
        int? version = null, requestId = null;
        string servant = "", function = "";
        byte[]? parameters = null;
        while (!reader.End)
        {
            var head = reader.Head();
            switch (head.Tag)
            {
                case 1 when version is null: version = reader.Int32(head.Type); break;
                case 4 when requestId is null: requestId = reader.Int32(head.Type); break;
                case 5: servant = reader.String(head.Type); break;
                case 6: function = reader.String(head.Type); break;
                case 7 when parameters is null: parameters = reader.Bytes(head.Type); break;
                case 1 or 4 or 7: throw Invalid();
                default: reader.Skip(head.Type); break;
            }
        }
        if (version is null || requestId is null || parameters is null) throw Invalid();
        reader = new Reader(parameters);
        var map = reader.Head();
        if (map is not { Tag: 0, Type: 8 }) throw Invalid();
        byte[]? request = null;
        int count = reader.Count(2);
        for (int i = 0; i < count; i++)
        {
            string key = reader.String(reader.Head().Type);
            var value = reader.Head();
            if (key != "PushReq") { reader.Skip(value.Type); continue; }
            if (request is not null) throw Invalid();
            if (version != 2) request = reader.Bytes(value.Type);
            else
            {
                if (value.Type != 8) throw Invalid();
                int types = reader.Count(2);
                for (int j = 0; j < types; j++)
                {
                    string type = reader.String(reader.Head().Type);
                    var body = reader.Head();
                    if (type != "ConfigPush.PushReq") { reader.Skip(body.Type); continue; }
                    if (request is not null) throw Invalid();
                    request = reader.Bytes(body.Type);
                }
            }
        }
        if (!reader.End || request is null) throw Invalid();
        reader = new Reader(request);
        if (reader.Head() is not { Tag: 0, Type: 10 }) throw Invalid();
        int? typeId = null;
        long? sequence = null;
        byte[]? data = null;
        bool closed = false;
        while (!reader.End)
        {
            var head = reader.Head();
            if (head.Type == 11) { closed = true; break; }
            switch (head.Tag)
            {
                case 1 when typeId is null: typeId = reader.Int32(head.Type); break;
                case 2 when data is null: data = reader.Bytes(head.Type); break;
                case 3 when sequence is null: sequence = reader.Integer(head.Type); break;
                case 1 or 2 or 3: throw Invalid();
                default: reader.Skip(head.Type); break;
            }
        }
        if (!closed || !reader.End || typeId is null || data is null || sequence is null) throw Invalid();
        return new(version.Value, requestId.Value, servant, function, typeId.Value, data, sequence.Value);
    }

    internal static byte[] EncodeAck(int type, long sequence, int requestId, string responseTypeName)
    {
        if (string.IsNullOrEmpty(responseTypeName)) throw new ArgumentException("CONFIG_PUSH_RESPONSE_TYPE");
        using var response = new MemoryStream();
        response.WriteByte(10);
        Number(response, 1, type);
        Number(response, 2, sequence);
        Bytes(response, 3, []); // Required explicit empty vData, not an omitted/default field.
        response.WriteByte(11);
        using var parameters = new MemoryStream();
        parameters.WriteByte(8); Number(parameters, 0, 1);
        String(parameters, 0, "PushResp");
        parameters.WriteByte(0x18); Number(parameters, 0, 1);
        String(parameters, 0, responseTypeName);
        Bytes(parameters, 1, response.ToArray());
        using var packet = new MemoryStream();
        Number(packet, 1, 2); Number(packet, 2, 0); Number(packet, 3, 0);
        Number(packet, 4, requestId);
        String(packet, 5, Servant); String(packet, 6, "PushRes");
        Bytes(packet, 7, parameters.ToArray());
        Number(packet, 8, 0);
        packet.WriteByte(0x98); Number(packet, 0, 0);
        packet.WriteByte(0xa8); Number(packet, 0, 0);
        return packet.ToArray();
    }

    private static InvalidDataException Invalid() => new("CONFIG_PUSH_JCE_INVALID");

    private static void Number(Stream output, int tag, long value)
    {
        int type = value == 0 ? 12 : value is >= sbyte.MinValue and <= sbyte.MaxValue ? 0
            : value is >= short.MinValue and <= short.MaxValue ? 1
            : value is >= int.MinValue and <= int.MaxValue ? 2 : 3;
        output.WriteByte((byte)(tag << 4 | type));
        if (type == 12) return;
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        output.Write(bytes[(8 - (1 << type))..]);
    }

    private static void String(Stream output, int tag, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        output.WriteByte((byte)(tag << 4 | (bytes.Length <= 255 ? 6 : 7)));
        if (bytes.Length <= 255) output.WriteByte((byte)bytes.Length);
        else
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
            output.Write(size);
        }
        output.Write(bytes);
    }

    private static void Bytes(Stream output, int tag, ReadOnlySpan<byte> bytes)
    {
        output.WriteByte((byte)(tag << 4 | 13));
        output.WriteByte(0); // simple-list element type BYTE
        Number(output, 0, bytes.Length);
        output.Write(bytes);
    }

    internal ref struct Reader(ReadOnlySpan<byte> input)
    {
        private ReadOnlySpan<byte> _remaining = input;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        internal bool End => _remaining.IsEmpty;

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > _remaining.Length) throw Invalid();
            var value = _remaining[..count];
            _remaining = _remaining[count..];
            return value;
        }

        internal (int Tag, int Type) Head()
        {
            byte value = Take(1)[0];
            return (value >> 4 == 15 ? Take(1)[0] : value >> 4, value & 15);
        }

        internal long Integer(int type) => type switch
        {
            0 => unchecked((sbyte)Take(1)[0]),
            1 => BinaryPrimitives.ReadInt16BigEndian(Take(2)),
            2 => BinaryPrimitives.ReadInt32BigEndian(Take(4)),
            3 => BinaryPrimitives.ReadInt64BigEndian(Take(8)),
            12 => 0,
            _ => throw Invalid()
        };

        internal int Int32(int type)
        {
            if (type == 3) throw Invalid();
            long value = Integer(type);
            if (value is < int.MinValue or > int.MaxValue) throw Invalid();
            return (int)value;
        }

        internal int Count(int minimumBytes = 1)
        {
            var head = Head();
            if (head.Tag != 0) throw Invalid();
            long count = Integer(head.Type);
            if (count < 0 || count > _remaining.Length / minimumBytes) throw Invalid();
            return (int)count;
        }

        internal string String(int type)
        {
            int length = type switch { 6 => Take(1)[0], 7 => BinaryPrimitives.ReadInt32BigEndian(Take(4)), _ => throw Invalid() };
            try { return Utf8.GetString(Take(length)); }
            catch (DecoderFallbackException) { throw Invalid(); }
        }

        internal byte[] Bytes(int type)
        {
            if (type == 13)
            {
                if (Head() is not { Tag: 0, Type: 0 }) throw Invalid();
                return Take(Count()).ToArray();
            }
            if (type != 9) throw Invalid();
            byte[] result = new byte[Count()];
            for (int i = 0; i < result.Length; i++)
            {
                var item = Head();
                if (item.Tag != 0 || item.Type is not (0 or 12)) throw Invalid();
                result[i] = unchecked((byte)Integer(item.Type));
            }
            return result;
        }

        internal void Skip(int type, int depth = 0)
        {
            if (depth > 32) throw Invalid();
            switch (type)
            {
                case 0 or 1 or 2 or 3: Take(1 << type); break;
                case 4: Take(4); break;
                case 5: Take(8); break;
                case 6: Take(Take(1)[0]); break;
                case 7: Take(BinaryPrimitives.ReadInt32BigEndian(Take(4))); break;
                case 8 or 9:
                    int count = Count(type == 8 ? 2 : 1);
                    for (int i = 0; i < count; i++)
                    {
                        Skip(Head().Type, depth + 1);
                        if (type == 8) Skip(Head().Type, depth + 1);
                    }
                    break;
                case 10:
                    while (true)
                    {
                        var head = Head();
                        if (head.Type == 11) break;
                        Skip(head.Type, depth + 1);
                    }
                    break;
                case 12: break;
                case 13:
                    if (Head() is not { Tag: 0, Type: 0 }) throw Invalid();
                    Take(Count());
                    break;
                default: throw Invalid();
            }
        }
    }
}
