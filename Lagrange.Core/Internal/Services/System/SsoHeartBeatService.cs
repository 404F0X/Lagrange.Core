using Lagrange.Core.Common;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Services.System;

[EventSubscribe<SsoHeartBeatEventReq>(Protocols.PC)]
[Service("trpc.qq_new_tech.status_svc.StatusService.SsoHeartBeat")]
internal class SsoHeartBeatService : BaseService<SsoHeartBeatEventReq, SsoHeartBeatEventResp>
{
    protected override ValueTask<ReadOnlyMemory<byte>> Build(SsoHeartBeatEventReq input, BotContext context)
    {
        var packet = new SsoHeartBeatRequest { Type = 1 };
        if (Windows52230HeartbeatState.IsTarget(context))
        {
            packet.LocalSilence = new SilenceState
            {
                LocalSilence = input.Inputs.SilenceStatus,
                SilentVersion = input.Inputs.SilentVersion
            };
            packet.BatteryState = input.Inputs.ProviderValue;
            packet.Time = input.CapturedSeconds;
        }
        
        return new ValueTask<ReadOnlyMemory<byte>>(ProtoHelper.Serialize(packet));
    }

    protected override ValueTask<SsoHeartBeatEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        if (Windows52230HeartbeatState.IsTarget(context))
        {
            bool parsed = Windows52230HeartbeatState.TryReplyInterval(input.Span, out uint interval);
            return new ValueTask<SsoHeartBeatEventResp>(new SsoHeartBeatEventResp(unchecked((int)interval), parsed));
        }
        var packet = ProtoHelper.Deserialize<SsoHeartBeatResponse>(input.Span);

        return new ValueTask<SsoHeartBeatEventResp>(new SsoHeartBeatEventResp((int)packet.Interval));
    }
}

[EventSubscribe<SsoHeartBeatEventReq>(Protocols.Android)]
[Service("trpc.qq_new_tech.status_svc.StatusService.SsoHeartBeat")]
internal class SsoHeartBeatServiceAndroid : BaseService<SsoHeartBeatEventReq, SsoHeartBeatEventResp>
{
    protected override ValueTask<ReadOnlyMemory<byte>> Build(SsoHeartBeatEventReq input, BotContext context)
    {
        var packet = new SsoHeartBeatRequest
        {
            Type = 1,
            Time = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            LocalSilence = new SilenceState { LocalSilence = 1 }
        };
        
        packet.SetBatteryState(56, true);
        
        return new ValueTask<ReadOnlyMemory<byte>>(ProtoHelper.Serialize(packet));
    }

    protected override ValueTask<SsoHeartBeatEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var packet = ProtoHelper.Deserialize<SsoHeartBeatResponse>(input.Span);

        return new ValueTask<SsoHeartBeatEventResp>(new SsoHeartBeatEventResp((int)packet.Interval));
    }
}
