using System.Diagnostics;
using Lagrange.Core.Common;

namespace Lagrange.Core.Internal.Context;

/// <summary>One serial connection owner; submission waits for send, never for a reply.</summary>
internal sealed class Windows52230LinkOwner : IDisposable
{
    internal const string Alive = "Heartbeat.Alive";
    internal const string CorrectTime = "Client.CorrectTime";
    private readonly object _gate = new();
    private readonly SemaphoreSlim _submissions = new(1, 1);
    private readonly Windows52230LinkState _state = new();
    private readonly IWindows52230LinkCodec _codec;
    private readonly Func<uint> _nextSequence;
    private readonly Func<string> _uid;
    private readonly Func<uint, string, ReadOnlyMemory<byte>, Action<ReadOnlyMemory<byte>>, Task> _send;
    private readonly CorrectedServerClock _clock;
    private readonly Func<double> _monotonic;
    private readonly Func<long> _wallTicks;
    private readonly Action<Exception> _failure;
    private readonly Timer? _timer;
    private bool _connected;

    public Windows52230LinkOwner(IWindows52230LinkCodec codec, Func<uint> nextSequence,
        Func<string> uid,
        Func<uint, string, ReadOnlyMemory<byte>, Action<ReadOnlyMemory<byte>>, Task> send,
        CorrectedServerClock clock, Action<Exception> failure,
        Func<double>? monotonic = null, Func<long>? wallTicks = null, bool automaticTimer = true)
    {
        _codec = codec;
        _nextSequence = nextSequence;
        _uid = uid;
        _send = send;
        _clock = clock;
        _failure = failure;
        _monotonic = monotonic ?? (() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        _wallTicks = wallTicks ?? (() => DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks);
        if (automaticTimer) _timer = new Timer(_ => RunTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task ConnectedAsync()
    {
        await _submissions.WaitAsync();
        try
        {
            lock (_gate)
            {
                if (_state.Closed || _connected) return;
                _connected = true;
            }
            await _codec.NativeLinkConnected();
            lock (_gate)
            {
                if (_state.Closed) return;
                _state.Connected(_monotonic());
                Arm();
            }
            await Submit(Alive);
            await Submit(CorrectTime);
        }
        catch { Dispose(); throw; }
        finally { _submissions.Release(); }
    }

    private async Task Submit(string command)
    {
        lock (_gate) { if (_state.Closed) return; }
        uint sequence = _nextSequence();
        var frame = await _codec.EncodeNativeLink(sequence, command, _uid());
        lock (_gate)
        {
            if (_state.Closed) return;
            if (command == CorrectTime)
            {
                _state.BeginCorrectTime(sequence, _monotonic(), _wallTicks());
                Arm();
            }
        }
        await _send(sequence, command, frame, body =>
        {
            if (command != CorrectTime) return;
            lock (_gate)
            {
                // The PacketContext has already committed the response header.
                if (_state.CompleteCorrectTime(sequence, _monotonic()) is { } started)
                    _clock.AcceptCorrectTimeReply(body.Span, started);
            }
        });
    }

    public void Received()
    {
        lock (_gate)
        {
            if (!_connected || _state.Closed) return;
            _state.Received(_monotonic(), _wallTicks());
            Arm();
        }
    }

    public async Task TickAsync()
    {
        await _submissions.WaitAsync();
        try
        {
            bool send;
            lock (_gate)
            {
                if (_state.Closed) return;
                send = _state.Check(_monotonic(), _wallTicks());
                Arm();
            }
            if (send) await Submit(Alive);
        }
        finally { _submissions.Release(); }
    }

    private void Arm()
    {
        if (_timer is not null && !_state.Closed && _state.NextWake is { } due)
            _timer.Change(TimeSpan.FromSeconds(Math.Max(0, due - _monotonic())), Timeout.InfiniteTimeSpan);
    }

    private async void RunTimer()
    {
        try { await TickAsync(); }
        catch (Exception error)
        {
            Dispose();
            _failure(error);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_state.Closed) return;
            _state.Close();
            _timer?.Dispose();
        }
    }
}
