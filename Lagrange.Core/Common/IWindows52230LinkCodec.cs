namespace Lagrange.Core.Common;

/// <summary>Pure codec for native connection requests; Core owns sequence and socket.</summary>
public interface IWindows52230LinkCodec
{
    bool NativeLinkEnabled { get; }

    Task NativeLinkConnected();

    Task<ReadOnlyMemory<byte>> EncodeNativeLink(uint sequence, string command, string uid);
}

/// <summary>A replacement correction, never a rebased remote wall timestamp.</summary>
public sealed record BotClockSnapshot(long Version, long OffsetNanoseconds);
