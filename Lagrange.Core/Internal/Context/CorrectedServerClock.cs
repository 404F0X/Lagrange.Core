using System.Buffers.Binary;

namespace Lagrange.Core.Internal.Context;

/// <summary>The native shared wall-clock correction, initially zero.</summary>
internal sealed class CorrectedServerClock(Func<long>? unixTicks = null)
{
    private readonly Func<long> _unixTicks = unixTicks ??
        (() => DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks);
    private readonly object _gate = new();
    private long _offsetTicks;

    public ulong Seconds()
    {
        lock (_gate)
            return checked((ulong)(checked(_unixTicks() + _offsetTicks) / TimeSpan.TicksPerSecond));
    }

    public void ObserveResponseTail(ReadOnlySpan<byte> tail)
    {
        // The native terminal BE32 read leaves its zero-initialized result on
        // a short read. This is outside the protobuf reserve extension.
        if (tail.Length < sizeof(uint)) return;
        uint seconds = BinaryPrimitives.ReadUInt32BigEndian(tail);
        if (seconds == 0) return;
        lock (_gate)
            _offsetTicks = checked((long)seconds * TimeSpan.TicksPerSecond - _unixTicks());
    }
}
