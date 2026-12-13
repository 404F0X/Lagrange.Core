using System.Buffers.Binary;
using Lagrange.Core.Common;

namespace Lagrange.Core.Internal.Context;

/// <summary>The native shared wall-clock correction, initially zero.</summary>
internal sealed class CorrectedServerClock(Func<long>? unixTicks = null)
{
    private readonly Func<long> _unixTicks = unixTicks ??
        (() => DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks);
    private readonly object _gate = new();
    private long _offsetTicks;
    private long _version;

    public BotClockSnapshot Snapshot
    {
        get { lock (_gate) return new(_version, checked(_offsetTicks * 100)); }
    }

    private bool ReplaceOffset(long offset)
    {
        if (_offsetTicks == offset) return false;
        _offsetTicks = offset;
        ++_version;
        return true;
    }

    public bool UpdateServerTime(uint seconds)
    {
        lock (_gate)
            return ReplaceOffset(checked((long)seconds * TimeSpan.TicksPerSecond - _unixTicks()));
    }

    public bool AcceptCorrectTimeReply(ReadOnlySpan<byte> body, long sentLocalTicks)
    {
        if (body.IsEmpty) return false;
        // Fresh uncorrected wall read for RTT, then a second read for commit.
        if (_unixTicks() - sentLocalTicks > 7 * TimeSpan.TicksPerSecond || body.Length != 4)
            return false;
        return UpdateServerTime(BinaryPrimitives.ReadUInt32BigEndian(body));
    }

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
        UpdateServerTime(seconds);
    }
}
