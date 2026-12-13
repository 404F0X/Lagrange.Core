namespace Lagrange.Core.Common;

/// <summary>Core request submission metadata only; no credentials or body.</summary>
public sealed record OutgoingPacketDiagnostic(
    string Command, int Sequence, int BodyLength, DateTimeOffset Utc);
