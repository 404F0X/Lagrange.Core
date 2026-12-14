using Lagrange.Core.Events;

namespace Lagrange.Core.Internal.Events.System;

internal class InfoSyncEventReq : ProtocolEvent
{
    internal uint? MessageSyncFlags { get; init; }
    internal uint SentMessageSyncFlags { get; set; }
    internal uint SentMessageSyncRandom { get; set; }
    internal bool ResponseObserved { get; set; }
    internal InfoSyncEventResp? ObservedResponse { get; set; }
    internal long? Lifecycle { get; set; }
}

internal class InfoSyncEventResp(string message, uint? heartbeatInterval = null, int result = 0,
    uint responseRandom = 0) : ProtocolEvent
{
    public string Message { get; } = message;

    public uint? HeartbeatInterval { get; } = heartbeatInterval;
    internal int Result { get; } = result;
    internal uint ResponseRandom { get; } = responseRandom;
}

internal sealed class MessageSyncResponseParseException(Exception inner)
    : InvalidOperationException("MSGSYNC_RESPONSE_PARSE_FAILED", inner);
