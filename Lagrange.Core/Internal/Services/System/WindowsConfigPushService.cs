using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Events;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Services;

namespace Lagrange.Core.Internal.Services.System;

internal sealed class WindowsConfigPushEvent : ProtocolEvent;

[EventSubscribe<WindowsConfigPushEvent>(Protocols.Windows)]
[Service("ConfigPushSvc.PushReq")]
internal sealed class WindowsConfigPushService : BaseService<WindowsConfigPushEvent, WindowsConfigPushEvent>
{
    // One latest opaque server-list snapshot. Candidate routing and persistence
    // have a separate owner in the original client and are not applied here.
    internal ReadOnlyMemory<byte> ServerList { get; private set; }

    protected override async ValueTask<WindowsConfigPushEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        if (!Windows52230HeartbeatState.IsTarget(context) || !context.SocketContext.Connected)
            return new();

        var request = WindowsConfigPushCodec.Decode(input.Span);
        if (request.Type != 1) return new();
        // 02BBD802 does not recheck the inner ServerList reader's error;
        // a valid type1 PushReq still receives an ACK for malformed vData.
        ServerList = request.Data;

        // 02BBDD1F creates a fresh UniPacket with requestId=0; its inner iSeq
        // echoes the JCE push sequence, independently of both SSO sequences.
        byte[] response = WindowsConfigPushCodec.EncodeAck(request.Type, request.Sequence, 0, "ConfigPush.PushResp");
        int sequence = context.ServiceContext.GetNewSequence();
        await context.PacketContext.SendOneWayPacket(new BotSsoPacket("ConfigPushSvc.PushResp", response, sequence),
            new ServiceAttribute("ConfigPushSvc.PushResp"));
        context.LogInfo("WindowsConfigPush", "PushResp sent: sequence={0}", sequence);
        return new();
    }
}
