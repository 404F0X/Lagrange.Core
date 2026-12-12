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
    private bool _rawStopped;

    private readonly BotKeystore _keystore;
    private readonly SsoPacker _ssoPacker;
    private readonly ServicePacker _servicePacker;

    internal readonly BotSignProvider SignProvider;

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

    public ValueTask<BotSsoPacket> SendPacket(BotSsoPacket packet, ServiceAttribute options)
    {
        var tcs = new SsoPacketValueTaskSource();
        _pendingTasks.TryAdd(packet.Sequence, tcs);

        Task.Run(async () => // Schedule the task to the ThreadPool
        {
            try
            {
                ReadOnlyMemory<byte> frame;

                var secInfo = SignProvider.IsWhiteListCommand(packet.Command)
                    ? await SignProvider.GetSecSign(_keystore.Uin, packet.Command, packet.Sequence, packet.Data)
                    : null;
                // One credential generation for inner A2 and outer D2/key.
                // The potentially reentrant SIGN call stays outside this gate.
                lock (_context.SessionBridge.Gate)
                {
                    switch (options.RequestType)
                    {
                        case RequestType.D2Auth:
                        {
                            var sso = _ssoPacker.BuildProtocol12(packet, secInfo);
                            frame = _servicePacker.BuildProtocol12(sso, options);
                            break;
                        }
                        case RequestType.Simple:
                        {
                            var sso = _ssoPacker.BuildProtocol13(packet, secInfo);
                            frame = _servicePacker.BuildProtocol13(packet, sso, options);
                            break;
                        }
                        default:
                            throw new InvalidOperationException($"Unknown RequestType: {options.RequestType}");
                    }
                }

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

    public void DispatchPacket(ReadOnlySpan<byte> buffer)
    {
        var service = _servicePacker.Parse(buffer);
        if (TryDispatchRawReply(buffer, service)) return;
        var sso = _ssoPacker.Parse(service);

        if (_pendingTasks.TryRemove(sso.Sequence, out var tcs))
        {
            if (sso is { RetCode: not 0, Extra: var extra })
            {
                string msg = $"Packet '{sso.Command}' returns {sso.RetCode} with seq: {sso.Sequence}, extra: {extra}";
                tcs.SetException(new SsoResponseException(sso.RetCode, msg));
            }
            else
            {
                tcs.SetResult(sso);
            }
        }
        else
        {
            Task.Run(() => _context.EventContext.HandleServerPacket(sso));
        }
    }

    internal async Task<BotRawRequest> SendRawRequestAsync(uint sequence, ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frame.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(frame.Span) != frame.Length)
            throw new ArgumentException("RAW_SSO_FRAME_LENGTH");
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

    internal TaskCompletionSource<ReadOnlyMemory<byte>> RegisterRawRequest(int sequence)
    {
        lock (_context.SessionBridge.Gate)
        {
            if (_rawStopped) throw new InvalidOperationException("RAW_SSO_STOPPED");
            if (_pendingTasks.ContainsKey(sequence) || _rawPending.ContainsKey(sequence))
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
        }
    }
}
