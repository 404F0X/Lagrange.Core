using System.Text.Json.Serialization;

namespace Lagrange.Core.Common;

/// <summary>A private, owned copy of the decrypted SSO frame, including its entire
/// header and original (possibly compressed) body. No protobuf fields are projected.</summary>
public sealed record KickPacketDiagnostic(string Command, int Sequence, DateTimeOffset Utc,
    [property: JsonIgnore] ReadOnlyMemory<byte> SsoData)
{
    public const string KickCommand = "trpc.qq_new_tech.status_svc.StatusService.KickNT";
}
