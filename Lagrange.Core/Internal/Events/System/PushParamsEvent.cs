using Lagrange.Core.Events;
using Lagrange.Core.Internal.Packets.System;

namespace Lagrange.Core.Internal.Events.System;

internal class PushParamsEvent : ProtocolEvent
{
    internal Windows52230PushParams? Parameters { get; init; }
}
