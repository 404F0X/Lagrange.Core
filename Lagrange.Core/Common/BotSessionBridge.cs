using Lagrange.Core.Events.EventArgs;
using System.Globalization;

namespace Lagrange.Core.Common;

public sealed record BotSessionTickets(long Uin, string Uid, byte[] Guid,
    byte[] A2, byte[] D2, byte[] D2Key, byte[]? A1 = null);

/// <summary>Send has completed; Reply retains the encrypted original frame.</summary>
public sealed record BotRawRequest(uint Sequence, Task<ReadOnlyMemory<byte>> Reply);

/// <summary>Shares this bot's sole socket and sequence allocator with an SDK owner.</summary>
public sealed class BotSessionBridge
{
    private readonly BotContext _context;
    internal object Gate { get; } = new();
    private string _msfDefaultUin = "";
    internal string MsfDefaultUin { get { lock (Gate) return _msfDefaultUin; } }

    // Phone confirmation sets the WT account first. MSF adopts it only after
    // authentication, at the shared Online entry (including restored sessions).
    internal void SetMsfDefaultUin()
    {
        lock (Gate) _msfDefaultUin = _context.Keystore.Uin.ToString(CultureInfo.InvariantCulture);
    }
    internal byte[]? PreviousD2Key { get; private set; }

    internal BotSessionBridge(BotContext context) => _context = context;
    public long ServerSeconds => checked((long)_context.ServerClock.Seconds());
    public BotClockSnapshot ClockSnapshot => _context.ServerClock.Snapshot;
    public uint ReserveSequence() => unchecked((uint)_context.ServiceContext.GetNewSequence());
    public Task<BotRawRequest> SendRawRequestAsync(uint sequence, ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken = default) =>
        _context.PacketContext.SendRawRequestAsync(sequence, frame, cancellationToken);
    public Task<BotRawRequest> SendRawRequestAsync(uint sequence, string command, ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken = default) =>
        _context.PacketContext.SendRawRequestAsync(sequence, command, frame, cancellationToken);
    public void StopRawRequests() => _context.PacketContext.StopRawRequests();

    public BotSessionTickets CaptureTickets()
    {
        lock (Gate)
        {
            var store = _context.Keystore;
            return new(store.Uin, store.Uid, store.Guid.ToArray(),
                store.WLoginSigs.A2.ToArray(), store.WLoginSigs.D2.ToArray(),
                store.WLoginSigs.D2Key.ToArray(), store.WLoginSigs.A1.ToArray());
        }
    }

    public bool UpdateSessionTickets(BotSessionTickets tickets)
    {
        ArgumentNullException.ThrowIfNull(tickets);
        if (tickets.D2Key.Length != 16) throw new ArgumentException("SESSION_TICKET_KEY_LENGTH");
        bool updated;
        lock (Gate)
        {
            var store = _context.Keystore;
            if (tickets.Uin != store.Uin || !string.Equals(tickets.Uid, store.Uid, StringComparison.Ordinal)
                || !tickets.Guid.AsSpan().SequenceEqual(store.Guid))
                throw new InvalidOperationException("SESSION_TICKET_IDENTITY_MISMATCH");
            var sigs = store.WLoginSigs;
            updated = !sigs.A2.AsSpan().SequenceEqual(tickets.A2)
                || !sigs.D2.AsSpan().SequenceEqual(tickets.D2)
                || !sigs.D2Key.AsSpan().SequenceEqual(tickets.D2Key);
            if (updated)
            {
                PreviousD2Key = sigs.D2Key.ToArray();
                sigs.A2 = tickets.A2.ToArray();
                sigs.D2 = tickets.D2.ToArray();
                sigs.D2Key = tickets.D2Key.ToArray();
            }
        }
        if (updated) _context.EventInvoker.PostEvent(new BotRefreshKeystoreEvent(_context.Keystore));
        return updated;
    }
}
