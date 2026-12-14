using System.Collections.Concurrent;
using Lagrange.Core.Common;
using System.Buffers.Binary;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Packets.Struct;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Services;

namespace Lagrange.Core.Internal.Context;

internal class PacketContext
{
    private readonly ConcurrentDictionary<int, SsoPacketValueTaskSource> _pendingTasks = new();
    private readonly Dictionary<int, TaskCompletionSource<ReadOnlyMemory<byte>>> _rawPending = new();
    private readonly Dictionary<int, (string Command, Action<ReadOnlyMemory<byte>> Complete)> _nativeLinkPending = new();
    private bool _rawStopped;

    private readonly BotKeystore _keystore;
    private readonly SsoPacker _ssoPacker;
    private readonly ServicePacker _servicePacker;

    internal readonly BotSignProvider SignProvider;
    internal WindowsOverloadState Overload { get; } = new();

    private readonly BotContext _context;

    public PacketContext(BotContext context)
    {
        _context = context;
        _keystore = context.Keystore;
        _ssoPacker = new SsoPacker(context);
        _servicePacker = new ServicePacker(context);

        SignProvider = context.Config.SignProvider ?? context.Config.Protocol switch
        {
            Protocols.Linux or Protocols.Windows or Protocols.MacOs => new DefaultBotSignProvider(),
            Protocols.AndroidPhone or Protocols.AndroidPad => new DefaultAndroidBotSignProvider(),
            _ => throw new ArgumentOutOfRangeException(nameof(context.Config.Protocol))
        };

        SignProvider.Context = context; // Initialize the sign provider with the context
    }

    public ValueTask<BotSsoPacket> SendPacket(BotSsoPacket packet, ServiceAttribute options,
        Action<BotSsoPacket>? orderedResponse = null, Action? validateSubmission = null)
    {
        var tcs = new SsoPacketValueTaskSource { OrderedResponse = orderedResponse };
        _pendingTasks.TryAdd(packet.Sequence, tcs);

        Task.Run(async () => // Schedule the task to the ThreadPool
        {
            try
            {
                var frame = await EncodePacketAsync(packet, options);
                validateSubmission?.Invoke();
                await _context.SocketContext.Send(frame);
            }
            catch (Exception e)
            {
                if (_pendingTasks.TryRemove(packet.Sequence, out var tcs))
                {
                    tcs.SetException(e);
                }
            }
        });

        return new ValueTask<BotSsoPacket>(tcs, 0);
    }

    internal async Task<ReadOnlyMemory<byte>> EncodePacketAsync(BotSsoPacket packet, ServiceAttribute options)
    {
        ReadOnlyMemory<byte> frame;
        var wtObserver = packet.Command is "wtlogin.login" or "wtlogin.trans_emp"
            ? _context.Config.WtLoginPacketObserver : null;
        byte[]? wtSso = null;

        ThrowIfOverloaded(packet.Command, packet.Sequence);

        var secInfo = SignProvider.IsWhiteListCommand(packet.Command)
            ? await SignProvider.GetSecSign(_keystore.Uin, packet.Command, packet.Sequence, packet.Data)
            : null;
        var nativeProfile = Windows52230HeartbeatState.IsTarget(_context)
            && SignProvider is IWindows52230RequestProfile { NativeRequestProfileEnabled: true } producer
                ? await producer.GetNativeRequestProfile(secInfo, _keystore.Uid)
                : null;
        // One credential generation for inner A2 and outer D2/key.
        // The potentially reentrant SIGN call stays outside this gate.
        lock (_context.SessionBridge.Gate)
        {
            switch (options.RequestType)
            {
                case RequestType.D2Auth:
                {
                    var sso = _ssoPacker.BuildProtocol12(packet, secInfo, nativeProfile);
                    if (wtObserver is not null)
                    {
                        try { wtSso = sso.CreateReadOnlySpan().ToArray(); }
                        catch (Exception) { /* Private observation cannot change encoding. */ }
                    }
                    frame = _servicePacker.BuildProtocol12(sso, options);
                    break;
                }
                case RequestType.Simple:
                {
                    var sso = _ssoPacker.BuildProtocol13(packet, secInfo, nativeProfile);
                    if (wtObserver is not null)
                    {
                        try { wtSso = sso.CreateReadOnlySpan().ToArray(); }
                        catch (Exception) { /* Private observation cannot change encoding. */ }
                    }
                    frame = _servicePacker.BuildProtocol13(packet, sso, options);
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unknown RequestType: {options.RequestType}");
            }
        }

        if (wtSso is not null)
        {
            try { wtObserver!(new(packet.Command, packet.Sequence, DateTimeOffset.UtcNow, wtSso, frame.ToArray())); }
            catch (Exception) { /* Private observation cannot change the socket frame. */ }
        }

        return frame;
    }

    private void ThrowIfOverloaded(string command, int sequence)
    {
        if (!Windows52230HeartbeatState.IsTarget(_context)) return;
        try { Overload.ThrowIfBlocked(command); }
        catch (WindowsServerOverloadException)
        {
            _context.LogInfo("WindowsOverload", "Blocked: sequence={0}", sequence);
            throw;
        }
    }

    internal async Task SendOneWayPacket(BotSsoPacket packet, ServiceAttribute options)
    {
        try
        {
            _context.Config.OutgoingPacketObserver?.Invoke(
                new(packet.Command, packet.Sequence, packet.Data.Length, DateTimeOffset.UtcNow));
        }
        catch (Exception) { /* Observation cannot change submission. */ }
        var frame = await EncodePacketAsync(packet, options);
        using var sending = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _context.SocketContext.Send(frame, sending.Token);
    }

    public void DispatchPacket(ReadOnlySpan<byte> buffer)
    {
        var service = _servicePacker.Parse(buffer);
        if (TryDispatchNativeLinkReply(service)) return;
        if (TryDispatchRawReply(buffer, service)) return;
        var sso = _ssoPacker.Parse(service);

        if (_context.Config.IncomingPacketObserver is { } observer)
        {
            // Copy the original decrypted service, not the decoded/rebuilt body.
            // Capture nonzero statuses before pending completion can throw them.
            try { observer(new(sso.Command, sso.Sequence, sso.RetCode, DateTimeOffset.UtcNow, service.ToArray())); }
            catch (Exception) { /* Diagnostics must not alter response or push dispatch. */ }
        }

        if (_pendingTasks.TryRemove(sso.Sequence, out var tcs))
        {
            try
            {
                tcs.OrderedResponse?.Invoke(sso);
                if (sso is { RetCode: not 0, Extra: var extra })
                {
                    string msg = $"Packet '{sso.Command}' returns {sso.RetCode} with seq: {sso.Sequence}, extra: {extra}";
                    tcs.SetException(new SsoResponseException(sso.RetCode, msg));
                }
                else tcs.SetResult(sso);
            }
            catch (Exception error)
            {
                tcs.SetException(error);
            }
        }
        else if (Windows52230HeartbeatState.IsTarget(_context) && sso.Command is "OverLoadPush.notify"
                 or "trpc.msg.register_proxy.RegisterProxy.PushParams"
                 or "trpc.msg.register_proxy.RegisterProxy.InfoSyncPush")
        {
            // These synchronous consumers mutate ordered control state. Finish
            // each before receiving another push or completing its RPC response.
            _context.EventContext.HandleServerPacket(sso).GetAwaiter().GetResult();
        }
        else
        {
            Task.Run(() => _context.EventContext.HandleServerPacket(sso));
        }
    }

    internal Task<BotRawRequest> SendRawRequestAsync(uint sequence, ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken) => SendRawRequestAsync(sequence, null, frame, cancellationToken);

    internal async Task<BotRawRequest> SendRawRequestAsync(uint sequence, string? command, ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(frame.Span) != frame.Length)
            throw new ArgumentException("RAW_SSO_FRAME_LENGTH");
        if (command is not null) ThrowIfOverloaded(command, unchecked((int)sequence));
        var pending = RegisterRawRequest(unchecked((int)sequence));
        var registration = cancellationToken.Register(() => CancelRawRequest(unchecked((int)sequence), pending));
        _ = DisposeRawRegistration(pending.Task, registration);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _context.SocketContext.Send(frame, cancellationToken);
        }
        catch
        {
            CancelRawRequest(unchecked((int)sequence), pending);
            throw;
        }
        return new(sequence, pending.Task);
    }

    internal async Task SendNativeLinkAsync(uint sequence, string command, ReadOnlyMemory<byte> frame,
        Action<ReadOnlyMemory<byte>> complete)
    {
        if (frame.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(frame.Span) != frame.Length)
            throw new ArgumentException("NATIVE_LINK_FRAME_LENGTH");
        if (command is not (Windows52230LinkOwner.Alive or Windows52230LinkOwner.CorrectTime))
            throw new ArgumentException("NATIVE_LINK_COMMAND");
        int signedSequence = unchecked((int)sequence);
        RegisterNativeLinkRequest(signedSequence, command, complete);
        try
        {
            // Both native control request bodies are the fixed four bytes 00000004.
            try { _context.Config.OutgoingPacketObserver?.Invoke(new(command, signedSequence, 4, DateTimeOffset.UtcNow)); }
            catch { /* Observation cannot alter submission. */ }
            await _context.SocketContext.Send(frame);
        }
        catch
        {
            lock (_context.SessionBridge.Gate) _nativeLinkPending.Remove(signedSequence);
            throw;
        }
    }

    internal void RegisterNativeLinkRequest(int sequence, string command, Action<ReadOnlyMemory<byte>> complete)
    {
        lock (_context.SessionBridge.Gate)
        {
            if (_rawStopped) throw new InvalidOperationException("RAW_SSO_STOPPED");
            if (_pendingTasks.ContainsKey(sequence) || _rawPending.ContainsKey(sequence)
                || _nativeLinkPending.ContainsKey(sequence))
                throw new InvalidOperationException("RAW_SSO_SEQUENCE_PENDING");
            // Keep one association per command. Retired Alive replies use the
            // ordinary AliveService parser, whose incoming event has no handler.
            // CorrectTime retains its single association after the time claim
            // expires so that a late body is consumed without another update.
            foreach (var previous in _nativeLinkPending.Where(row => row.Value.Command == command)
                         .Select(row => row.Key).ToArray())
                _nativeLinkPending.Remove(previous);
            _nativeLinkPending.Add(sequence, (command, complete));
        }
    }

    private bool TryDispatchNativeLinkReply(ReadOnlySpan<byte> service)
    {
        if (service.Length < 8) return false;
        int sequence = BinaryPrimitives.ReadInt32BigEndian(service[4..]);
        lock (_context.SessionBridge.Gate)
        {
            if (!_nativeLinkPending.TryGetValue(sequence, out var pending)) return false;
            // Same one header writer as SDK raw replies, before the CorrectTime body.
            _ssoPacker.ObserveRawResponseClock(service);
            var body = Windows52230LinkReply.Payload(service, pending.Command);
            pending.Complete(body);
            _nativeLinkPending.Remove(sequence);
            return true;
        }
    }

    internal TaskCompletionSource<ReadOnlyMemory<byte>> RegisterRawRequest(int sequence)
    {
        lock (_context.SessionBridge.Gate)
        {
            if (_rawStopped) throw new InvalidOperationException("RAW_SSO_STOPPED");
            if (_pendingTasks.ContainsKey(sequence) || _rawPending.ContainsKey(sequence) || _nativeLinkPending.ContainsKey(sequence))
                throw new InvalidOperationException("RAW_SSO_SEQUENCE_PENDING");
            var pending = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _rawPending.Add(sequence, pending);
            return pending;
        }
    }

    private static async Task DisposeRawRegistration(Task<ReadOnlyMemory<byte>> reply,
        CancellationTokenRegistration registration)
    {
        try { await reply; }
        catch (Exception) { /* The request owner observes the original task. */ }
        finally { registration.Dispose(); }
    }

    private void CancelRawRequest(int sequence, TaskCompletionSource<ReadOnlyMemory<byte>> pending)
    {
        lock (_context.SessionBridge.Gate)
        {
            if (_rawPending.TryGetValue(sequence, out var current) && ReferenceEquals(current, pending))
            {
                _rawPending.Remove(sequence);
                pending.TrySetCanceled();
            }
        }
    }

    internal bool TryDispatchRawReply(ReadOnlySpan<byte> original, ReadOnlySpan<byte> service)
    {
        if (service.Length < 8) throw new InvalidDataException("RAW_SSO_RESPONSE_HEADER");
        int sequence = BinaryPrimitives.ReadInt32BigEndian(service[4..]);
        lock (_context.SessionBridge.Gate)
        {
            if (!_rawPending.TryGetValue(sequence, out var pending)) return false;
            _ssoPacker.ObserveRawResponseClock(service);
            _rawPending.Remove(sequence);
            pending.TrySetResult(original.ToArray());
            return true;
        }
    }

    internal void StopRawRequests()
    {
        lock (_context.SessionBridge.Gate)
        {
            _rawStopped = true;
            foreach (var pending in _rawPending.Values) pending.TrySetCanceled();
            _rawPending.Clear();
            _nativeLinkPending.Clear();
        }
    }
}
