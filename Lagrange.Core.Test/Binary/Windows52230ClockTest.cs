using Lagrange.Core.Internal.Context;

namespace Lagrange.Core.Test.Binary;

public class Windows52230ClockTest
{
    [Test]
    public void BirthUsesLocalTimeAndReplacementUsesReceiveSample()
    {
        long ticks = 100 * TimeSpan.TicksPerSecond + 9_999_999;
        var clock = new CorrectedServerClock(() => ticks);
        Assert.That(clock.Seconds(), Is.EqualTo(100ul));
        clock.ObserveResponseTail([0, 0, 0, 200]);
        Assert.That(clock.Seconds(), Is.EqualTo(200ul));
        ticks += TimeSpan.TicksPerSecond;
        Assert.That(clock.Seconds(), Is.EqualTo(201ul));
        clock.ObserveResponseTail([0, 0, 0, 150]);
        Assert.That(clock.Seconds(), Is.EqualTo(150ul));
    }

    [Test]
    public void ZeroAndShortTailPreserveOffsetWithoutSamplingLocalClock()
    {
        int samples = 0;
        var clock = new CorrectedServerClock(() => { samples++; return 0; });
        clock.ObserveResponseTail([]);
        clock.ObserveResponseTail([1]);
        clock.ObserveResponseTail([1, 2]);
        clock.ObserveResponseTail([1, 2, 3]);
        clock.ObserveResponseTail([0, 0, 0, 0]);
        Assert.That(samples, Is.Zero);
        clock.ObserveResponseTail([0, 0, 1, 0]);
        Assert.That(samples, Is.EqualTo(1));
        Assert.That(clock.Seconds(), Is.EqualTo(256ul));
    }
}
