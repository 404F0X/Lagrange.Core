using System.Text.Json.Serialization;

namespace Lagrange.Core.Common;

/// <summary>Private WT request payload copied before WT encryption. Contains credentials;
/// store only in private artifacts. No encryption keys are captured.</summary>
public sealed record WtLoginRequestDiagnostic(string Command, [property: JsonIgnore] long Uin,
    DateTimeOffset Utc, [property: JsonIgnore] ReadOnlyMemory<byte> Payload);

/// <summary>Independent private copies of the serialized outgoing WT SSO and socket frame.
/// Contains credentials; never include these buffers in ordinary logs or public status.</summary>
public sealed record WtLoginPacketDiagnostic(string Command, int Sequence, DateTimeOffset Utc,
    [property: JsonIgnore] ReadOnlyMemory<byte> SsoData,
    [property: JsonIgnore] ReadOnlyMemory<byte> WireFrame);
