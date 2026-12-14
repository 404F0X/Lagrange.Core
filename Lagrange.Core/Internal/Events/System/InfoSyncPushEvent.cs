using Lagrange.Core.Events;
using Lagrange.Core.Internal.Packets.System;

namespace Lagrange.Core.Internal.Events.System;

internal class InfoSyncPushEvent : ProtocolEvent
{
    internal InfoSyncPush? Push { get; init; }
    internal ReadOnlyMemory<byte> Raw { get; init; }
}
