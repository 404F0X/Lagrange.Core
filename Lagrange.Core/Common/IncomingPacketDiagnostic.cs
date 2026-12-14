using System.Text.Json.Serialization;

namespace Lagrange.Core.Common;

/// <summary>An owned private copy of a complete decrypted ordinary SSO response
/// or push, including the original header and possibly compressed body.</summary>
public sealed record IncomingPacketDiagnostic(
    string Command, int Sequence, int RetCode, DateTimeOffset Utc,
    [property: JsonIgnore] ReadOnlyMemory<byte> SsoData);
