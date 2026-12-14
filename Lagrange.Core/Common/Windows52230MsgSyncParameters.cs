namespace Lagrange.Core.Common;

/// <summary>A Windows 52230 PushParams snapshot, independent of protocol models.</summary>
public sealed record Windows52230MsgSyncParameters(
    int Result,
    string ErrMsg,
    int ResponseSequence,
    IReadOnlyList<Windows52230OnlineDeviceInfo> OnlineDevices,
    Windows52230GuildInfo? GuildParams,
    ulong GroupMsgStorageTime);

/// <summary>One complete Windows 52230 online-device entry.</summary>
public sealed record Windows52230OnlineDeviceInfo(
    uint InstId,
    uint ClientType,
    uint State,
    uint PlatId,
    uint NewClientType,
    string Field8,
    uint Field9,
    uint Field10,
    string Field11,
    uint Field12);

/// <summary>Guild presence is represented by a nullable snapshot property.</summary>
public sealed record Windows52230GuildInfo(
    uint GuildFlag,
    uint GuildSwitchFlag,
    uint ServiceMessageNoticeFlag);
