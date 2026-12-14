using System.Text.Json.Serialization;

namespace Lagrange.Core.Common;

/// <summary>Failure metadata and an optional private MsgPush protobuf copy.
/// Exception messages are excluded.</summary>
public sealed record ServerPacketFailureDiagnostic(
    string Command, int Sequence, string ExceptionType, string? StackTrace)
{
    public const string MsgPushCommand = "trpc.msg.olpush.OlPushService.MsgPush";

    public DateTimeOffset Utc { get; init; } = DateTimeOffset.UtcNow;

    public ServerPacketExceptionDiagnostic? ExceptionTree { get; init; }

    [JsonIgnore]
    public ReadOnlyMemory<byte> PacketData { get; init; }

    public static ServerPacketFailureDiagnostic Capture(string command, int sequence, Exception error) =>
        Capture(command, sequence, error, default);

    public static ServerPacketFailureDiagnostic Capture(string command, int sequence, Exception error,
        ReadOnlyMemory<byte> packetData) =>
        new(command, sequence, error.GetType().FullName ?? error.GetType().Name, error.StackTrace)
        {
            ExceptionTree = ServerPacketExceptionDiagnostic.Capture(error),
            PacketData = command == MsgPushCommand ? packetData.ToArray() : default
        };
}

/// <summary>Exception types and stacks only; aggregate branches retain their order.</summary>
public sealed record ServerPacketExceptionDiagnostic(
    string ExceptionType, string? StackTrace, IReadOnlyList<ServerPacketExceptionDiagnostic> InnerExceptions)
{
    internal static ServerPacketExceptionDiagnostic Capture(Exception error) =>
        new(error.GetType().FullName ?? error.GetType().Name, error.StackTrace,
            error is AggregateException aggregate
                ? aggregate.InnerExceptions.Select(Capture).ToArray()
                : error.InnerException is { } inner ? [Capture(inner)] : []);
}
