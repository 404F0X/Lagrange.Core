using System.Buffers.Binary;
using System.Text;
using Lagrange.Core.Common;
using Lagrange.Core.Internal.Context;

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static byte[] U32(uint value)
{
    var result = new byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(result, value);
    return result;
}

static byte[] String(byte[] value) => [.. U32((uint)value.Length + 4), .. value];

static byte[] Reply(uint sequence, string command, uint status, byte[] body)
{
    byte[] head = [.. U32(sequence), .. U32(status), .. String([]),
        .. String(Encoding.UTF8.GetBytes(command)), .. String([]), .. U32(0), .. String([]), .. U32(150)];
    return [.. String(head), .. String(body)];
}

long wall = 100 * TimeSpan.TicksPerSecond + 1_234_567;
double mono = 0;
var clock = new CorrectedServerClock(() => wall);
var log = new List<string>();
var codec = new Codec(log);
uint counter = 100;
var callbacks = new Dictionary<uint, Action<ReadOnlyMemory<byte>>>();
var sent = new List<(uint Sequence, string Command)>();
Task Send(uint sequence, string command, ReadOnlyMemory<byte> frame, Action<ReadOnlyMemory<byte>> complete)
{
    Require(BinaryPrimitives.ReadUInt32BigEndian(frame.Span) == sequence, "encoded sequence changed");
    log.Add("send:" + command);
    sent.Add((sequence, command));
    callbacks.Add(sequence, complete);
    // Deliberately withhold every reply: connection completion must not await one.
    return Task.CompletedTask;
}
using var owner = new Windows52230LinkOwner(codec, () => ++counter, () => "current-uid",
    Send, clock, error => throw error, () => mono, () => wall, automaticTimer: false);
await owner.ConnectedAsync();
Require(log.SequenceEqual(new[] { "connected", "encode:Heartbeat.Alive", "send:Heartbeat.Alive",
    "encode:Client.CorrectTime", "send:Client.CorrectTime" }), "connect/encode/physical-send order");
Require(sent.Select(x => x.Sequence).SequenceEqual(new uint[] { 101, 102 }), "one shared allocator");
await owner.ConnectedAsync();
Require(sent.Count == 2, "duplicate connected submission");

// A nonzero MSF reply still commits its four-byte body after header correction.
mono = 7;
wall += 7 * TimeSpan.TicksPerSecond;
clock.ObserveResponseTail(U32(150));
var beforeBody = clock.Snapshot;
var service = Reply(102, Windows52230LinkOwner.CorrectTime, 1000, U32(200));
callbacks[102](Windows52230LinkReply.Payload(service, Windows52230LinkOwner.CorrectTime));
Require(clock.Seconds() == 200 && clock.Snapshot.Version == beforeBody.Version + 1,
    "nonzero MSF/exact-seven-second body must overwrite header first");
Require(clock.Snapshot.OffsetNanoseconds == (200 * TimeSpan.TicksPerSecond - wall) * 100,
    "snapshot must preserve subsecond offset");
var accepted = clock.Snapshot;
callbacks[102](U32(201));
Require(clock.Snapshot == accepted, "CorrectTime duplicate completion");

// Every complete receive, including business/push traffic, resets the check deadline.
owner.Received();
mono = 12; wall += 5 * TimeSpan.TicksPerSecond;
await owner.TickAsync();
Require(sent.Count == 2, "five-second quiet check must not send");
mono = 17; wall += 5 * TimeSpan.TicksPerSecond;
await owner.TickAsync();
Require(sent.Count == 2, "exact ten-second silence must not send");
mono = 22; wall += 5 * TimeSpan.TicksPerSecond;
await owner.TickAsync();
Require(sent.Count == 3 && sent[^1] == (103u, Windows52230LinkOwner.Alive), "strictly over ten sends once");
mono = 100; wall += 78 * TimeSpan.TicksPerSecond;
await owner.TickAsync();
Require(sent.Count == 4, "late timer must not catch up");
owner.Received();
mono = 104; wall += 4 * TimeSpan.TicksPerSecond;
await owner.TickAsync();
Require(sent.Count == 4, "receive must rearm five-second deadline");
owner.Dispose();
mono = 200;
await owner.TickAsync();
Require(sent.Count == 4, "closed link submitted work");

// Clock gates use a fresh uncorrected wall read; zero server seconds are valid.
wall = 300 * TimeSpan.TicksPerSecond;
var gateClock = new CorrectedServerClock(() => wall);
Require(!gateClock.AcceptCorrectTimeReply(U32(400), wall - 7 * TimeSpan.TicksPerSecond - 1), "late wall RTT accepted");
Require(!gateClock.AcceptCorrectTimeReply([1, 2, 3], wall), "short body accepted");
Require(gateClock.AcceptCorrectTimeReply(U32(0), wall), "zero server time rejected");
Require(gateClock.Seconds() == 0 && gateClock.Snapshot.Version == 1, "zero time commit/snapshot");
var state = new Windows52230LinkState();
state.Connected(0);
state.BeginCorrectTime(1, 0, 123);
state.Check(7, 123);
Require(state.CompleteCorrectTime(1, 7) is null, "expired seven-second pending retained");
state.BeginCorrectTime(2, 0, 456);
Require(state.CompleteCorrectTime(2, 7.000001) is null, "late monotonic reply accepted");
bool mismatch = false;
try { Windows52230LinkReply.Payload(service, Windows52230LinkOwner.Alive); }
catch (InvalidDataException) { mismatch = true; }
Require(mismatch, "control command association missing");
Console.WriteLine("NativeLink checks passed: connection ordering, shared sequence/send, receive rearm, idle gate, no catchup, CorrectTime gates, header/body order, exact clock snapshot.");

sealed class Codec(List<string> log) : IWindows52230LinkCodec
{
    public bool NativeLinkEnabled => true;
    public Task NativeLinkConnected() { log.Add("connected"); return Task.CompletedTask; }
    public Task<ReadOnlyMemory<byte>> EncodeNativeLink(uint sequence, string command, string uid)
    {
        if (uid != "current-uid") throw new Exception("current UID not forwarded");
        log.Add("encode:" + command);
        byte[] frame = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(frame, sequence);
        return Task.FromResult<ReadOnlyMemory<byte>>(frame);
    }
}
