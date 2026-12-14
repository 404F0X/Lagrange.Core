using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Events;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Services;

namespace Lagrange.Core.Internal.Services.System;

internal sealed class WindowsHelloPushEvent : ProtocolEvent;

[EventSubscribe<WindowsHelloPushEvent>(Protocols.Windows)]
[Service("SSO.HelloPush")]
internal sealed class WindowsHelloPushService : BaseService<WindowsHelloPushEvent, WindowsHelloPushEvent>
{
    protected override async ValueTask<WindowsHelloPushEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        // 01B4AD68 checks the connected processor flag; 01B4AE28 copies the
        // entire opaque push before sending it through the normal messenger.
        if (!Windows52230HeartbeatState.IsTarget(context) || !context.SocketContext.Connected)
            return new();

        byte[] response = input.ToArray();
        int sequence = context.ServiceContext.GetNewSequence();
        await context.PacketContext.SendOneWayPacket(new BotSsoPacket("SSO.HelloPush", response, sequence),
            new ServiceAttribute("SSO.HelloPush"));
        context.LogInfo("WindowsHelloPush", "Echo sent: sequence={0}", sequence);
        return new();
    }
}
