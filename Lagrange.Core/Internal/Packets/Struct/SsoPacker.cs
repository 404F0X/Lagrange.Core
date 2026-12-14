using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Binary;
using Lagrange.Core.Utility.Compression;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Packets.Struct;

internal class SsoPacker(BotContext context) : StructBase(context)
{
    private const string Hex = "0123456789abcdef";

    private readonly Lazy<string> _guid = new(() => Convert.ToHexString(context.Keystore.Guid).ToLowerInvariant());
    private readonly BotContext _context = context;

    public BinaryPacket BuildProtocol12(BotSsoPacket sso, SsoSecureInfo? secInfo,
        Windows52230RequestProfile? nativeProfile = null)
    {
        var head = new BinaryPacket(stackalloc byte[0x200]);
        
        head.Write(sso.Sequence); // sequence
        head.Write(nativeProfile?.HeadField8 ?? unchecked((uint)AppInfo.SubAppId));
        head.Write(nativeProfile?.HeadField12 ?? 2052u);
        head.Write(nativeProfile is null
            ? [0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]
            : nativeProfile.FixedHeader.Span);
        head.Write(Keystore.WLoginSigs.A2, Prefix.Int32 | Prefix.WithPrefix); // tgt
        head.Write(sso.Command, Prefix.Int32 | Prefix.WithPrefix); // command
        head.Write(ReadOnlySpan<byte>.Empty, Prefix.Int32 | Prefix.WithPrefix); // message_cookies
        head.Write(_guid.Value, Prefix.Int32 | Prefix.WithPrefix); // guid
        head.Write(ReadOnlySpan<byte>.Empty, Prefix.Int32 | Prefix.WithPrefix);
        head.Write(nativeProfile?.HeadVersion ?? AppInfo.CurrentVersion, Prefix.Int16 | Prefix.WithPrefix);
        WriteSsoReservedField(ref head, secInfo, nativeProfile);
        
        var headSpan = head.CreateReadOnlySpan();
        var result = new BinaryPacket(headSpan.Length + sso.Data.Length + 2 * 4); // 2 * 4 for the length of the payload
        
        result.Write(headSpan, Prefix.Int32 | Prefix.WithPrefix);
        result.Write(sso.Data.Span, Prefix.Int32 | Prefix.WithPrefix); // payload
        
        return result;
    }
    
    public BinaryPacket BuildProtocol13(BotSsoPacket sso, SsoSecureInfo? secInfo,
        Windows52230RequestProfile? nativeProfile = null)
    {
        var head = new BinaryPacket(stackalloc byte[0x200]);
        
        head.Write(sso.Command, Prefix.Int32 | Prefix.WithPrefix); // command
        head.Write(ReadOnlySpan<byte>.Empty, Prefix.Int32 | Prefix.WithPrefix); // message_cookies
        WriteSsoReservedField(ref head, secInfo, nativeProfile);
        
        var headSpan = head.CreateReadOnlySpan();
        var result = new BinaryPacket(headSpan.Length + sso.Data.Length + 2 * 4); // 2 * 4 for the length of the payload
        
        result.Write(headSpan, Prefix.Int32 | Prefix.WithPrefix);
        result.Write(sso.Data.Span, Prefix.Int32 | Prefix.WithPrefix); // payload
        
        return result;
    }

    public BotSsoPacket Parse(ReadOnlySpan<byte> data)
    {
        var parent = new BinaryPacket(data);
        var head = parent.ReadBytes(Prefix.Int32 | Prefix.WithPrefix);
        var body = parent.ReadBytes(Prefix.Int32 | Prefix.WithPrefix);
        
        var headReader = new BinaryPacket(head);
        int sequence = headReader.Read<int>();
        int retCode = headReader.Read<int>();
        string extra = headReader.ReadString(Prefix.Int32 | Prefix.WithPrefix);
        string command = headReader.ReadString(Prefix.Int32 | Prefix.WithPrefix);
        if (command == KickPacketDiagnostic.KickCommand && _context.Config.KickPacketObserver is { } observer)
        {
            // Preserve the full header, unknown fields and compressed body before
            // any later parse/dispatch can discard them or trigger host shutdown.
            try { observer(new(command, sequence, DateTimeOffset.UtcNow, data.ToArray())); }
            catch (Exception) { /* Diagnostics must not alter packet processing. */ }
        }
        var msgCookie = headReader.ReadBytes(Prefix.Int32 | Prefix.WithPrefix);
        int dataFlag = headReader.Read<int>();
        var reserveField = headReader.ReadBytes(Prefix.Int32 | Prefix.WithPrefix);

        // Publish before decompression, status handling and pending dispatch.
        if (_context.Config.Protocol == Protocols.Windows && AppInfo.SubAppId == 537379411)
            _context.ServerClock.ObserveResponseTail(head[headReader.CreateReadOnlySpan().Length..]);
        
        ReadOnlyMemory<byte> payload = dataFlag switch
        {
            0 or 4 => body.ToArray(), // allocation
            1 => ZCompression.ZDecompress(body, false),
            _ => throw new ArgumentOutOfRangeException(nameof(dataFlag))
        };

        return retCode == 0
            ? new BotSsoPacket(command, payload, sequence)
            : new BotSsoPacket(command, sequence, retCode, extra);
    }

    internal void ObserveRawResponseClock(ReadOnlySpan<byte> service)
    {
        if (_context.Config.Protocol != Protocols.Windows || AppInfo.SubAppId != 537379411) return;
        var packet = new BinaryPacket(service);
        var head = packet.ReadBytes(Prefix.Int32 | Prefix.WithPrefix);
        var reader = new BinaryPacket(head);
        reader.Read<int>(); // sequence
        reader.Read<int>(); // status
        reader.ReadBytes(Prefix.Int32 | Prefix.WithPrefix); // extra
        reader.ReadBytes(Prefix.Int32 | Prefix.WithPrefix); // command
        reader.ReadBytes(Prefix.Int32 | Prefix.WithPrefix); // cookie
        reader.Read<int>(); // compression
        reader.ReadBytes(Prefix.Int32 | Prefix.WithPrefix); // reserve
        _context.ServerClock.ObserveResponseTail(head[reader.CreateReadOnlySpan().Length..]);
    }

    private void WriteSsoReservedField(ref BinaryPacket writer, SsoSecureInfo? secInfo,
        Windows52230RequestProfile? nativeProfile)
    {
        if (nativeProfile is not null)
        {
            writer.Write(nativeProfile.Reserve.Span, Prefix.Int32 | Prefix.WithPrefix);
            return;
        }
        Span<char> trace = stackalloc char[55];

        trace[0] = '0';
        trace[1] = '1';
        trace[2] = '-';
        for (int i = 3; i < 35; i++) trace[i] = Hex[Random.Shared.Next(0, Hex.Length)];
        trace[35] = '-';
        for (int i = 36; i < 52; i++) trace[i] = Hex[Random.Shared.Next(0, Hex.Length)];
        trace[52] = '-';
        trace[53] = '0';
        trace[54] = '1';
        
        var reserved = new SsoReserveFields
        {
            TraceParent = new string(trace),
            Uid = Keystore.Uid,
            SecInfo = secInfo
        };

        if (_context.Config.Protocol.IsAndroid())
        {
            reserved.MsgType = 32;
            reserved.NtCoreVersion = 100;
        }
     
        writer.EnterLengthBarrier<int>();
        ProtoHelper.Serialize(ref writer, reserved);
        writer.ExitLengthBarrier<int>(true);
    }
}
