namespace Lagrange.Core.Events.EventArgs;

/// <summary>A historical FirstView batch. It does not represent a new live message.</summary>
public sealed class BotMessageSyncEvent(long batchId, uint requestFlags, uint pushFlag,
    int storedMessages, ReadOnlyMemory<byte> payload) : EventBase
{
    public long BatchId { get; } = batchId;
    public uint RequestFlags { get; } = requestFlags;
    public uint PushFlag { get; } = pushFlag;
    public int StoredMessages { get; } = storedMessages;
    /// <summary>Complete FirstView protobuf, including group metadata, system and guild data.</summary>
    public ReadOnlyMemory<byte> Payload { get; } = payload.ToArray();
    public override string ToEventMessage() =>
        $"{nameof(BotMessageSyncEvent)}: Batch={BatchId}, StoredMessages={StoredMessages}";
}
