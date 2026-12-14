using System.Text.Json.Serialization;

namespace Lagrange.Core.Common;

/// <summary>Private decoded WT failure payload. May contain challenge material;</n+/// never include Payload in ordinary logs or public status.</summary>
public readonly record struct WtLoginFailureDiagnostic(ushort Command, ushort SubCommand,
    byte State, DateTimeOffset Utc, [property: JsonIgnore] ReadOnlyMemory<byte> Payload);
