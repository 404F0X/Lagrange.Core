using System.Text.Json.Serialization;

namespace Lagrange.Core.Common;

/// <summary>Failure metadata and an optional private MsgPush protobuf copy.
/// Exception messages are excluded.</summary>
public sealed record ServerPacketFailureDiagnostic(
    string Command, int Sequence, string ExceptionType, string? StackTrace)
{
    public const string MsgPushCommand = "trpc.msg.olpush.OlPushService.MsgPush";

    public DateTimeOffset Utc { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public ReadOnlyMemory<byte> PacketData { get; init; }

    public static ServerPacketFailureDiagnostic Capture(string command, int sequence, Exception error) =>
        Capture(command, sequence, error, default);

    public static ServerPacketFailureDiagnostic Capture(string command, int sequence, Exception error,
        ReadOnlyMemory<byte> packetData) =>
        new(command, sequence, error.GetType().FullName ?? error.GetType().Name, error.StackTrace)
        {
            PacketData = command == MsgPushCommand ? packetData.ToArray() : default
        };
}
