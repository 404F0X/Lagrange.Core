using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Events;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Services;

namespace Lagrange.Core.Internal.Logic;

[EventSubscribe<PushParamsEvent>(Protocols.Windows)]
[EventSubscribe<InfoSyncPushEvent>(Protocols.Windows)]
internal sealed class MessageSyncLogic : ILogic, IDisposable
{
    private const uint MessageMask = 0x40C;
    private readonly BotContext _context;
    internal Windows52230MessageHistoryStore History { get; }
    internal Windows52230MessageSyncData Data { get; }
    private readonly object _gate = new();
    private readonly Func<bool> _ready;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<uint, Task<int>>? _send;
    private readonly Action<int, uint> _state;
    private Windows52230MsgSyncParameters? _parameters;
    private uint _requestFlags;
    private uint _requestRandom;
    private uint _retryMask;
    private int _retryCount;
    private int _retrySeconds = 30;
    private long _generation;
    private long _lifecycle;
    private CancellationTokenSource? _timer;
    private Task? _timerTask;
    private TaskCompletionSource<InfoSyncEventResp?>? _registration;
    private bool _stopped, _disposed;
    private bool _historyDurable = true;

    public MessageSyncLogic(BotContext context) : this(context,
        () => context.SocketContext.Connected && context.Keystore.WLoginSigs.D2.Length != 0,
        (delay, token) => Task.Delay(delay, token), null,
        (state, error) => context.LogInfo("WindowsMessageSync", "State: state={0}, error={1}", state, error)) { }

    internal MessageSyncLogic(BotContext context, Func<bool> ready,
        Func<TimeSpan, CancellationToken, Task> delay, Func<uint, Task<int>>? send,
        Action<int, uint> state)
    {
        _context = context;
        History = new Windows52230MessageHistoryStore(context);
        Data = new Windows52230MessageSyncData(context);
        _ready = ready;
        _delay = delay;
        _send = send;
        _state = (syncState, error) =>
        {
            if (syncState is 2 or 7 && _historyDurable)
            {
                try { Data.Commit(); }
                catch (IOException failure) { LogStorageFailure(failure); }
                catch (UnauthorizedAccessException failure) { LogStorageFailure(failure); }
            }
            state(syncState, error);
        };
    }

    internal Windows52230MsgSyncParameters? Parameters
    {
        get { lock (_gate) return _parameters; }
    }

    internal void BeginRequest(uint flags, uint random)
    {
        lock (_gate)
        {
            if (_disposed || _stopped) throw new OperationCanceledException("MSGSYNC_OWNER_STOPPED");
            CancelTimer();
            _requestFlags = flags;
            _requestRandom = random;
            _retryMask = 0;
        }
    }

    internal void BeginServiceRequest(InfoSyncEventReq request, uint flags, uint random)
    {
        lock (_gate)
        {
            request.Lifecycle ??= _lifecycle;
            ValidateRequest(request);
            BeginRequest(flags, random);
        }
    }

    internal void ValidateRequest(InfoSyncEventReq request)
    {
        lock (_gate)
            if (_stopped || _disposed || request.Lifecycle != _lifecycle)
                throw new OperationCanceledException("MSGSYNC_OWNER_STOPPED");
    }

    internal void ObserveResponse(uint requestFlags, int result, uint? responseRandom = null)
    {
        lock (_gate)
        {
            if (_stopped || _disposed) return;
            if (responseRandom is { } random && random != _requestRandom)
                _context.LogInfo("WindowsMessageSync", "Response random mismatch");
            if (result is not (0 or 100000511) && !Resend(requestFlags))
                _registration?.TrySetResult(null);
        }
    }

    internal void ResponseParseFailed()
    {
        lock (_gate)
        {
            if (_stopped || _disposed) return;
            _state(7, 0);
            _registration?.TrySetResult(null);
        }
    }

    internal void TransportFailed(uint requestFlags)
    {
        lock (_gate)
            if (!_stopped && !_disposed && !Resend(requestFlags)) _registration?.TrySetResult(null);
    }

    internal async Task<InfoSyncEventResp?> Register(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<InfoSyncEventResp?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MessageSyncLogic));
            _stopped = false;
            Data.ResetStage();
            _historyDurable = true;
            _registration = completion;
            _ = SendRequest(new InfoSyncEventReq());
        }
        using var cancellation = token.UnsafeRegister(_ => Stop(), null);
        try
        {
            var result = await completion.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_registration, completion)) _registration = null;
        }
    }

    // Caller owns _gate. The random is cleared at installation, before delay.
    private bool Resend(uint mask)
    {
        if (mask == 0 || (_retryCount != 0 && (mask & 0x40) == 0) || !_ready()) return false;
        int seconds = _retryCount == 0 ? 3 : _retrySeconds;
        if (_retryCount != 0) _retrySeconds = Math.Min(300, _retrySeconds + 30);
        CancelTimer();
        var timer = new CancellationTokenSource();
        _timer = timer;
        long generation = _generation;
        _retryCount++;
        _requestRandom = 0;
        _context.LogInfo("WindowsMessageSync", "Retry: flags={0}, seconds={1}, count={2}",
            mask, seconds, _retryCount);
        _timerTask = WaitAndSend(mask, seconds, generation, timer);
        return true;
    }

    private async Task WaitAndSend(uint mask, int seconds, long generation, CancellationTokenSource timer)
    {
        try
        {
            await _delay(TimeSpan.FromSeconds(seconds), timer.Token);
            Task sending;
            lock (_gate)
            {
                if (_disposed || _stopped || generation != _generation) return;
                _timer = null;
                sending = SendRetry(mask);
            }
            await sending;
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
                if (ReferenceEquals(_timer, timer)) _timer = null;
            timer.Dispose();
        }
    }

    private Task SendRetry(uint mask)
    {
        if (mask == 0x6DF)
        {
            Data.ResetStage();
            _historyDurable = true;
        }
        return SendRequest(new InfoSyncEventReq { MessageSyncFlags = mask });
    }

    internal Action<BotSsoPacket> OrderedResponse(InfoSyncEventReq request)
    {
        ValidateRequest(request);
        long lifecycle = request.Lifecycle!.Value;
        return packet =>
        {
            lock (_gate)
            {
                request.ResponseObserved = true;
                if (lifecycle != _lifecycle || _stopped || _disposed) return;
                if (packet.RetCode != 0)
                {
                    TransportFailed(request.SentMessageSyncFlags);
                    return;
                }
                InfoSyncEventResp response;
                try
                {
                    response = (InfoSyncEventResp)_context.ServiceContext.Resolve(packet).GetAwaiter().GetResult();
                }
                catch (MessageSyncResponseParseException)
                {
                    ResponseParseFailed();
                    _context.LogInfo("WindowsMessageSync", "Response parse failed");
                    throw;
                }
                request.ObservedResponse = response;
                ObserveResponse(request.SentMessageSyncFlags, response.Result, response.ResponseRandom);
                if ((request.SentMessageSyncFlags & 0x40) != 0 && response.Result is 0 or 100000511)
                    _registration?.TrySetResult(response);
            }
        };
    }

    private async Task SendRequest(InfoSyncEventReq request)
    {
        long lifecycle;
        lock (_gate) request.Lifecycle = lifecycle = _lifecycle;
        try
        {
            if (_send is not null)
            {
                uint mask = request.MessageSyncFlags ?? 0x6DF;
                request.SentMessageSyncFlags = mask;
                int result = await _send(mask);
                lock (_gate)
                    if (lifecycle == _lifecycle) ObserveResponse(request.SentMessageSyncFlags, result);
            }
            else
            {
                await _context.EventContext.SendEvent<InfoSyncEventResp>(request);
            }
        }
        catch (Exception error) when (error is MessageSyncResponseParseException
            || error is LagrangeException { InnerException: MessageSyncResponseParseException })
        {
            lock (_gate)
            {
                if (lifecycle != _lifecycle || request.ResponseObserved) return;
                ResponseParseFailed();
                _context.LogInfo("WindowsMessageSync", "Response parse failed");
            }
        }
        catch (Exception)
        {
            lock (_gate)
                if (lifecycle == _lifecycle && !request.ResponseObserved) TransportFailed(request.SentMessageSyncFlags);
        }
    }

    private void ObservePush(InfoSyncPush push) => ObservePushData(push, ReadOnlyMemory<byte>.Empty);

    private void ObservePushData(InfoSyncPush push, ReadOnlyMemory<byte> raw)
    {
        lock (_gate)
        {
            if (_stopped || _disposed || push.PushSeq != _requestRandom) return;
            _retryMask |= RetryMaskFor(unchecked((int)push.Result), _requestFlags);
            if (!raw.IsEmpty) ApplyHistory(push, raw);
            uint flags = _requestFlags, failed = _retryMask;
            switch (push.PushFlag)
            {
                case 4:
                    if (failed == 0) _state(4, 0);
                    else RetryOrFail(failed, flags);
                    break;
                case 2:
                    if (failed == 0 && (flags & MessageMask) != 0)
                    {
                        _retryCount = 0;
                        _retrySeconds = 30;
                        _state(2, 0);
                    }
                    else if (failed != 0 && (flags & MessageMask) != 0 && (failed & MessageMask) == 0)
                        _state(2, failed);
                    else if ((flags & ~failed) == 0)
                        RetryOrFail(failed, flags);
                    break;
            }
        }
    }

    private void RetryOrFail(uint failed, uint flags)
    {
        if (Resend(failed)) return;
        if ((flags & MessageMask) != 0) _state(2, failed);
        _state(4, failed);
    }

    private void CancelTimer()
    {
        _generation++;
        _timer?.Cancel();
        _timer = null;
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            _lifecycle++;
            CancelTimer();
            _registration?.TrySetCanceled();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _stopped = true;
            _lifecycle++;
            CancelTimer();
            _registration?.TrySetCanceled();
        }
    }

    // 0261A518 returns bits relative to this request, rather than a login error.
    internal static uint RetryMaskFor(int result, uint requestFlags) => result switch
    {
        100000701 or 100000702 or 100000703 or 100000716 or 100000717 => requestFlags,
        100000704 => 1,
        100000705 => 2,
        100000707 or 100000708 or 100000709 or 100000710 or 100000711 or 100000713 => 4,
        100000714 => 0x12,
        100000719 => 0x200,
        _ => 0
    };

    public ValueTask Incoming(ProtocolEvent e)
    {
        if (!Windows52230HeartbeatState.IsTarget(_context)) return ValueTask.CompletedTask;
        if (e is PushParamsEvent { Parameters: { } parameters }) Apply(parameters);
        else if (e is InfoSyncPushEvent { Push: { } push } sync) ObservePushData(push, sync.Raw);
        return ValueTask.CompletedTask;
    }

    private void LogStorageFailure(Exception failure) =>
        _context.LogWarning("WindowsMessageSync", "History storage failed: {0}", null, failure.GetType().Name);

    private void ApplyHistory(InfoSyncPush push, ReadOnlyMemory<byte> raw)
    {
        var messages = new List<CommonMessage>();
        var groups = push.Notifications.Infos;
        var peers = push.SysNotifications?.Infos ?? [];
        int groupIndex = 0, peerIndex = 0;
        // Native merges the two existing lists by their current head timestamp;
        // it preserves each list's order, including repeated group identifiers.
        while (groupIndex < groups.Count || peerIndex < peers.Count)
        {
            bool group = peerIndex == peers.Count || (groupIndex < groups.Count
                && groups[groupIndex].LastSpeakTimestamp >= peers[peerIndex].LastSpeakTimestamp);
            if (group)
            {
                var batch = groups[groupIndex++];
                foreach (var message in batch.Messages)
                {
                    if (message.ContentHead is not { Type: 82 } head || message.RoutingHead is not { } route) continue;
                    route.Group ??= new CommonGroup { GroupCode = batch.GroupCode };
                    Data.StageMessageTime(true, unchecked((ulong)head.Time));
                    messages.Add(message);
                }
            }
            else
            {
                foreach (var message in peers[peerIndex++].Messages)
                {
                    if (message.ContentHead is not { Type: 166 or 141 } head || message.RoutingHead is null) continue;
                    Data.StageMessageTime(false, unchecked((ulong)head.Time));
                    messages.Add(message);
                }
            }
        }
        if (push.SysNotifications is { } system) Data.StageCookies(system);
        try
        {
            int added = History.Add(messages);
            var batch = Data.RecordBatch(_requestFlags, push.PushFlag, added, raw);
            _context.EventInvoker.PostEvent(batch);
            _context.LogInfo("WindowsMessageSync", "History: batch={0}, stored={1}, groups={2}, peers={3}",
                batch.BatchId, added, groups.Count, peers.Count);
        }
        // A durable cursor must never cover history which failed to land. Keep
        // this round's saved cursor until a native full reset starts a new one.
        catch (IOException failure) { _historyDurable = false; LogStorageFailure(failure); }
        catch (UnauthorizedAccessException failure) { _historyDurable = false; LogStorageFailure(failure); }
    }

    private void Apply(Windows52230PushParams parameters)
    {
        var devices = parameters.OnlineDevices.Select(d => new Windows52230OnlineDeviceInfo(
            d.InstId, d.ClientType, d.State, d.PlatId, d.NewClientType, d.Field8,
            d.Field9, d.Field10, d.Field11, d.Field12)).ToArray();
        var guild = parameters.GuildParams is { } g
            ? new Windows52230GuildInfo(g.GuildFlag, g.GuildSwitchFlag, g.ServiceMessageNoticeFlag)
            : null;
        var snapshot = new Windows52230MsgSyncParameters(parameters.Result, parameters.ErrMsg,
            parameters.ResponseSequence, Array.AsReadOnly(devices), guild, parameters.GroupMsgStorageTime);
        lock (_gate)
        {
            _retryMask |= RetryMaskFor(parameters.Result, _requestFlags);
            _parameters = snapshot;
        }
        _context.EventInvoker.PostEvent(new BotMsgSyncParametersEvent(snapshot));
        _context.LogInfo("WindowsMessageSync", "Parameters: result={0}, response_sequence={1}, devices={2}",
            snapshot.Result, snapshot.ResponseSequence, snapshot.OnlineDevices.Count);
    }
}
