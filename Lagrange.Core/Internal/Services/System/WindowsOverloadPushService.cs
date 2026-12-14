using Lagrange.Core.Common;
using Lagrange.Core.Events;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Services;

namespace Lagrange.Core.Internal.Services.System;

internal sealed class WindowsOverloadPushEvent : ProtocolEvent;

[EventSubscribe<WindowsOverloadPushEvent>(Protocols.Windows)]
[Service("OverLoadPush.notify")]
internal sealed class WindowsOverloadPushService : BaseService<WindowsOverloadPushEvent, WindowsOverloadPushEvent>
{
    protected override ValueTask<WindowsOverloadPushEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        if (Windows52230HeartbeatState.IsTarget(context) && context.SocketContext.Connected)
            context.PacketContext.Overload.Apply(input.Span);
        return ValueTask.FromResult(new WindowsOverloadPushEvent());
    }
}
