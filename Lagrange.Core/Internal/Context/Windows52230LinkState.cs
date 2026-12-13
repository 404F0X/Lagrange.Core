namespace Lagrange.Core.Internal.Context;

/// <summary>The connection's five-second check and seven-second CorrectTime claim.</summary>
internal sealed class Windows52230LinkState
{
    public const double CheckSeconds = 5;
    public const long SilenceTicks = 10 * TimeSpan.TicksPerSecond;
    public double? Due { get; private set; }
    public long? LastReceivedTicks { get; private set; }
    public bool Closed { get; private set; }
    private (uint Sequence, double Deadline, long SentTicks)? _correctTime;
    public double? NextWake => _correctTime is { } time
        ? Due is { } due ? Math.Min(due, time.Deadline) : time.Deadline : Due;

    public void Connected(double now) => Due = now + CheckSeconds;

    public void Received(double now, long wallTicks)
    {
        if (Closed) return;
        LastReceivedTicks = wallTicks;
        Due = now + CheckSeconds;
    }

    public bool Check(double now, long wallTicks)
    {
        if (_correctTime is { } time && now >= time.Deadline) _correctTime = null;
        if (Closed || Due is not { } due || now < due) return false;
        Due = now + CheckSeconds;
        return LastReceivedTicks is not { } received || wallTicks - received > SilenceTicks;
    }

    public void BeginCorrectTime(uint sequence, double now, long wallTicks) =>
        _correctTime = (sequence, now + 7, wallTicks);

    public long? CompleteCorrectTime(uint sequence, double now)
    {
        if (Closed || _correctTime is not { } row || row.Sequence != sequence) return null;
        _correctTime = null;
        return now <= row.Deadline ? row.SentTicks : null;
    }

    public void Close()
    {
        Closed = true;
        Due = null;
        _correctTime = null;
    }
}
