using Lagrange.Proto;

namespace Lagrange.Core.Internal.Packets.System;

[ProtoPackable]
internal partial class Windows52230SsoInfoSync
{
    [ProtoMember(1)] public uint SyncFlag { get; set; }
    [ProtoMember(2)] public uint ReqRandom { get; set; }
    [ProtoMember(4)] public uint CurActiveStatus { get; set; }
    [ProtoMember(5)] public ulong GroupLastMsgTime { get; set; }
    [ProtoMember(6)] public Windows52230C2CSyncInfo C2CSyncInfo { get; set; } = new();
    [ProtoMember(8)] public NormalConfig NormalConfig { get; set; } = new();
    [ProtoMember(9)] public RegisterInfo? RegisterInfo { get; set; }
    [ProtoMember(10)] public Dictionary<uint, uint> Unknown { get; set; } = new();
    [ProtoMember(11)] public CurAppState AppState { get; set; } = new();
}

[ProtoPackable]
internal partial class Windows52230C2CSyncInfo
{
    // These are complete opaque protobuf cookies, including unrecognized fields.
    [ProtoMember(1)] public ReadOnlyMemory<byte> CurrentCookie { get; set; }
    [ProtoMember(2)] public ulong LastMsgTime { get; set; }
    [ProtoMember(3)] public ReadOnlyMemory<byte> LastCookie { get; set; }
}
