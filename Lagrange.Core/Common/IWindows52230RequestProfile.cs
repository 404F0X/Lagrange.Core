namespace Lagrange.Core.Common;

/// <summary>The ordinary MSF header produced by the same native-profile owner
/// that supplies the signing service and connection-control requests.</summary>
public interface IWindows52230RequestProfile
{
    bool NativeRequestProfileEnabled { get; }

    Task<Windows52230RequestProfile> GetNativeRequestProfile(SsoSecureInfo? signature, string uid);
}

public sealed record Windows52230RequestProfile(
    uint HeadField8, uint HeadField12, ReadOnlyMemory<byte> FixedHeader,
    string HeadVersion, ReadOnlyMemory<byte> Reserve);
