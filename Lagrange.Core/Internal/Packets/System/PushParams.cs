using Lagrange.Proto;

namespace Lagrange.Core.Internal.Packets.System;

[ProtoPackable]
internal partial class PushParams
{
    [ProtoMember(4)] public List<OnlineDevice> OnlineDevices { get; set; } = new();

    [ProtoMember(6)] public GuildParams GuildParams { get; set; } = new();

    [ProtoMember(7)] public string ErrMsg { get; set; } = string.Empty;

    [ProtoMember(9)] public uint GroupMsgStorageTime { get; set; }
}

[ProtoPackable]
internal partial class GuildParams
{
    [ProtoMember(1)] public uint GuildFlag { get; set; }

    [ProtoMember(2)] public uint GuildSwitchFlag { get; set; }
}

[ProtoPackable]
internal partial class OnlineDevice
{
    [ProtoMember(1)] public uint InstId { get; set; }

    [ProtoMember(2)] public uint ClientType { get; set; }

    [ProtoMember(3)] public uint State { get; set; }

    [ProtoMember(4)] public uint PlatId { get; set; }

    [ProtoMember(5)] public string PlatType { get; set; } = string.Empty;

    [ProtoMember(6)] public uint NewClientType { get; set; }

    [ProtoMember(7)] public string DeviceName { get; set; } = string.Empty;
}

// The fixed Windows 52230 message-sync schema differs from the older protocol
// above. Keep the two wire layouts explicit when selecting the service parser.
[ProtoPackable]
internal partial class Windows52230PushParams
{
    [ProtoMember(1)] public int Result { get; set; }
    [ProtoMember(2)] public string ErrMsg { get; set; } = string.Empty;
    [ProtoMember(3)] public int ResponseSequence { get; set; }
    [ProtoMember(4)] public List<Windows52230OnlineDevice> OnlineDevices { get; set; } = new();
    [ProtoMember(6)] public Windows52230GuildParams? GuildParams { get; set; }
    [ProtoMember(9)] public ulong GroupMsgStorageTime { get; set; }
}

[ProtoPackable]
internal partial class Windows52230GuildParams
{
    [ProtoMember(1)] public uint GuildFlag { get; set; }
    [ProtoMember(2)] public uint GuildSwitchFlag { get; set; }
    [ProtoMember(3)] public uint ServiceMessageNoticeFlag { get; set; }
}

[ProtoPackable]
internal partial class Windows52230OnlineDevice
{
    [ProtoMember(1)] public uint InstId { get; set; }
    [ProtoMember(2)] public uint ClientType { get; set; }
    [ProtoMember(3)] public uint State { get; set; }
    [ProtoMember(4)] public uint PlatId { get; set; }
    [ProtoMember(6)] public uint NewClientType { get; set; }
    [ProtoMember(8)] public string Field8 { get; set; } = string.Empty;
    [ProtoMember(9)] public uint Field9 { get; set; }
    [ProtoMember(10)] public uint Field10 { get; set; }
    [ProtoMember(11)] public string Field11 { get; set; } = string.Empty;
    [ProtoMember(12)] public uint Field12 { get; set; }
}
