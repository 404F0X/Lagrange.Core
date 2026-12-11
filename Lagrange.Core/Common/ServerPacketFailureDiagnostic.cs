namespace Lagrange.Core.Common;

/// <summary>Diagnostic metadata only; excludes packet contents and exception messages.</summary>
public sealed record ServerPacketFailureDiagnostic(
    string Command, int Sequence, string ExceptionType, string? StackTrace)
{
    public static ServerPacketFailureDiagnostic Capture(string command, int sequence, Exception error) =>
        new(command, sequence, error.GetType().FullName ?? error.GetType().Name, error.StackTrace);
}
