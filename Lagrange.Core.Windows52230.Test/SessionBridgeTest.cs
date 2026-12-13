using System.Buffers.Binary;
using System.Text;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Packets.Struct;
using Lagrange.Core.Utility.Cryptography;
using Lagrange.Core.Events;
using Lagrange.Core.Services;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Events.System;
using System.Reflection;

namespace Lagrange.Core.Test.Binary;

public class SessionBridgeTest
{
    private static readonly byte[] FirstKey = Enumerable.Repeat((byte)0x11, 16).ToArray();
    private static readonly byte[] SecondKey = Enumerable.Repeat((byte)0x22, 16).ToArray();

    private static BotContext Bot(IService? push = null) => new(
        new BotConfig { Protocol = Protocols.Windows, CustomServices = push is null ? [] : [push] },
        new BotKeystore { Uin = 123, Uid = "test-uid", Guid = new byte[16],
            WLoginSigs = new() { A1 = [9], A2 = [1], D2 = [2], D2Key = FirstKey.ToArray() } },
        new BotAppInfo { SubAppId = 537379411 });

    private static byte[] I32(int value)
    {
        var result = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(result, value);
        return result;
    }

    private static byte[] Blob(byte[] value) => [.. I32(value.Length + 4), .. value];

    private sealed class PushEvent : ProtocolEvent;

    [Service("test.business.push")]
    private sealed class PushService : IService
    {
        internal readonly TaskCompletionSource<byte[]> Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<ProtocolEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
        {
            Seen.TrySetResult(input.ToArray());
            return ValueTask.FromResult<ProtocolEvent>(new PushEvent());
        }
        public ValueTask<ReadOnlyMemory<byte>> Build(ProtocolEvent input, BotContext context) =>
            throw new NotSupportedException();
    }

    private static (byte[] Frame, byte[] Plain) Reply(int sequence, string command,
        byte[] key, int status = 0, byte[]? body = null, int compression = 0)
    {
        byte[] head = [.. I32(sequence), .. I32(status), .. Blob([]),
            .. Blob(Encoding.UTF8.GetBytes(command)), .. Blob([]), .. I32(compression), .. Blob([]), .. I32(123456789)];
        byte[] plain = [.. Blob(head), .. Blob(body ?? [4, 5, 6])];
        byte[] wire = [.. I32(12), 1, 0, .. Blob("123"u8.ToArray()), .. TeaProvider.Encrypt(plain, key)];
        return ([.. I32(wire.Length + 4), .. wire], plain);
    }

    [Test]
    public void NativeLinkKeepsOneAssociationPerCommandAndRetiredAliveUsesOrdinaryDispatch()
    {
        using var bot = Bot();
        int aliveCompletions = 0, timeCompletions = 0;
        bot.PacketContext.RegisterNativeLinkRequest(1, "Client.CorrectTime", _ => timeCompletions++);
        for (int sequence = 2; sequence <= 1000; sequence++)
            bot.PacketContext.RegisterNativeLinkRequest(sequence, "Heartbeat.Alive", _ => aliveCompletions++);
        var field = typeof(Lagrange.Core.Internal.Context.PacketContext).GetField("_nativeLinkPending",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (System.Collections.IDictionary)field.GetValue(bot.PacketContext)!;
        Assert.That(pending.Count, Is.EqualTo(2));
        Assert.That(pending.Contains(1) && pending.Contains(1000), Is.True);
        var (retiredAlive, _) = Reply(2, "Heartbeat.Alive", FirstKey, body: []);
        bot.PacketContext.DispatchPacket(retiredAlive);
        Assert.That(aliveCompletions, Is.Zero);
        Assert.That(pending.Count, Is.EqualTo(2));
        var (currentAlive, _) = Reply(1000, "Heartbeat.Alive", FirstKey, body: []);
        bot.PacketContext.DispatchPacket(currentAlive);
        Assert.That(aliveCompletions, Is.EqualTo(1));
        Assert.That(timeCompletions, Is.Zero);
        Assert.That(pending.Count, Is.EqualTo(1));
        bot.SessionBridge.StopRawRequests();
        Assert.That(pending.Count, Is.Zero);
    }

    [Test]
    public async Task RawReplyPreservesEncryptedFrameAndNonzeroStatusBody()
    {
        using var bot = Bot();
        int sequence = unchecked((int)bot.SessionBridge.ReserveSequence());
        var pending = bot.PacketContext.RegisterRawRequest(sequence);
        var (frame, _) = Reply(sequence, "sdk.reply", FirstKey, -10003, [0xff, 0, 1], compression: 7);
        var original = frame.ToArray();
        bot.PacketContext.DispatchPacket(frame);
        var result = await pending.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(result.ToArray(), Is.EqualTo(original));
        Assert.That(frame, Is.EqualTo(original));
        Assert.That(bot.SessionBridge.ServerSeconds, Is.InRange(123456789L, 123456791L));
    }

    [Test]
    public async Task UnregisteredBusinessPushKeepsCoreDispatchAndRawPending()
    {
        var service = new PushService();
        using var bot = Bot(service);
        int sequence = unchecked((int)bot.SessionBridge.ReserveSequence());
        var pending = bot.PacketContext.RegisterRawRequest(sequence);
        var (frame, _) = Reply(sequence + 1, "test.business.push", FirstKey);
        bot.PacketContext.DispatchPacket(frame);
        var body = await service.Seen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(body, Is.EqualTo(new byte[] { 4, 5, 6 }));
        Assert.That(pending.Task.IsCompleted, Is.False);
        var (matched, _) = Reply(sequence, "sdk.reply", FirstKey);
        bot.PacketContext.DispatchPacket(matched);
        Assert.That((await pending.Task).ToArray(), Is.EqualTo(matched));
    }

    [Test]
    public void RotationSupportsBothReplyKeysAndRetainsIdentityAndOtherTickets()
    {
        using var bot = Bot();
        var bridge = bot.SessionBridge;
        Assert.That(bridge.UpdateSessionTickets(new(123, "test-uid", new byte[16], [3], [4], SecondKey)), Is.True);
        Assert.That(bridge.UpdateSessionTickets(new(123, "test-uid", new byte[16], [3], [4], SecondKey)), Is.False);
        var parser = new ServicePacker(bot);
        foreach (var key in new[] { FirstKey, SecondKey })
        {
            var (frame, plain) = Reply(12, "business.reply", key);
            var original = frame.ToArray();
            Assert.That(parser.Parse(frame).ToArray(), Is.EqualTo(plain));
            Assert.That(frame, Is.EqualTo(original));
        }
        Assert.That(bot.Keystore.WLoginSigs.A1, Is.EqualTo(new byte[] { 9 }));
        Assert.Throws<InvalidOperationException>(() => bridge.UpdateSessionTickets(
            new(999, "test-uid", new byte[16], [7], [8], FirstKey)));
        Assert.That(bot.Keystore.WLoginSigs.D2Key, Is.EqualTo(SecondKey));
        bridge.UpdateSessionTickets(new(123, "test-uid", new byte[16], [5], [6], new byte[16]));
        var (expired, _) = Reply(13, "too.old", FirstKey);
        Assert.Throws<InvalidDataException>(() => parser.Parse(expired));
    }

    [Test]
    public void StopRetiresAllRawRequestsAndPreventsAnotherSend()
    {
        using var bot = Bot();
        int first = unchecked((int)bot.SessionBridge.ReserveSequence());
        int second = unchecked((int)bot.SessionBridge.ReserveSequence());
        Assert.That(second, Is.EqualTo(first + 1));
        var one = bot.PacketContext.RegisterRawRequest(first);
        var two = bot.PacketContext.RegisterRawRequest(second);
        Assert.Throws<InvalidOperationException>(() => bot.PacketContext.RegisterRawRequest(first));
        bot.SessionBridge.StopRawRequests();
        Assert.That(one.Task.IsCanceled && two.Task.IsCanceled, Is.True);
        Assert.Throws<InvalidOperationException>(() => bot.PacketContext.RegisterRawRequest(second + 1));
    }

    [Test]
    public async Task PhysicalDisconnectWithoutRawPendingPublishesOnceAndRetiresHeartbeat()
    {
        using var bot = new BotContext(new BotConfig { Protocol = Protocols.Windows },
            new BotKeystore(), new BotAppInfo { AppId = 1600001604, SubAppId = 537379411 });
        var offline = new TaskCompletionSource<BotOfflineEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        bot.EventInvoker.RegisterEvent<BotOfflineEvent>((_, value) =>
        {
            Interlocked.Increment(ref count);
            offline.TrySetResult(value);
        });
        bot.SocketContext.OnDisconnect(); // Connected/login-pending is not online.
        Assert.That(offline.Task.IsCompleted, Is.False);
        var owner = bot.EventContext.GetLogic<WtExchangeLogic>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var enabled = typeof(WtExchangeLogic).GetField("_nativeHeartBeatEnabled", flags)!;
        var heartbeat = (Windows52230HeartbeatState)typeof(WtExchangeLogic)
            .GetField("_nativeHeartBeat", flags)!.GetValue(owner)!;
        heartbeat.Registered(300);
        enabled.SetValue(owner, true);
        typeof(WtExchangeLogic).GetMethod("ArmNativeHeartBeat", flags)!.Invoke(owner, null);
        var tick = typeof(WtExchangeLogic).GetField("_nativeHeartBeatTick", flags)!.GetValue(owner)!;
        bot.IsOnline = true;
        bot.SocketContext.OnDisconnect();
        Assert.That(bot.IsOnline, Is.False);
        Assert.That(enabled.GetValue(owner), Is.False);
        Assert.That(tick.GetType().GetProperty("Cancelled")!.GetValue(tick), Is.True);
        Assert.That((await offline.Task.WaitAsync(TimeSpan.FromSeconds(2))).Reason,
            Is.EqualTo(BotOfflineEvent.Reasons.Disconnected));
        Parallel.For(0, 8, _ => bot.SocketContext.OnDisconnect());
        bot.SocketContext.OnDisconnect(); // Normal Logout has also already cleared IsOnline.
        await Task.Delay(50);
        Assert.That(count, Is.EqualTo(1));
    }
}
