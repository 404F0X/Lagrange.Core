using System.Reflection;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Internal.Services.System;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Test.Binary;

public class Windows52230HeartbeatTest
{
    [TestCase(0U, 120U)]
    [TestCase(360U, 360U)]
    [TestCase(uint.MaxValue, 500U)]
    public void RegistrationUsesUnsignedClamp(uint supplied, uint expected)
    {
        var state = new Windows52230HeartbeatState(new(), () => 1000);
        state.Registered(supplied);
        Assert.That(state.Interval, Is.EqualTo(expected));
        Assert.That(state.CapturedSeconds, Is.EqualTo(1000UL));
    }

    [Test]
    public void MissingRegistrationIntervalRetainsPreviousValue()
    {
        var state = new Windows52230HeartbeatState(new(), () => 1000);
        Assert.That(Windows52230HeartbeatState.RegistrationInterval(Convert.FromHexString("3A021200")), Is.Null);
        state.Registered(null);
        Assert.That(state.Interval, Is.EqualTo(120U));
        state.Registered(340);
        state.Registered(null);
        Assert.That(state.Interval, Is.EqualTo(340U));
        Assert.That(Windows52230HeartbeatState.RegistrationInterval(Convert.FromHexString("3A0320E902")), Is.EqualTo(361U));
    }

    [Test]
    public void ClockIsCapturedOnArrangementAndInputsAreReadOnFiring()
    {
        ulong now = 1000;
        int clockReads = 0, inputReads = 0;
        var inputs = new Windows52230HeartbeatInputs();
        var options = new Windows52230HeartbeatOptions
        {
            ReadInputs = () => { inputReads++; return inputs; }
        };
        var state = new Windows52230HeartbeatState(options, () => { clockReads++; return now; });
        state.Registered(300);
        Assert.That(inputReads, Is.Zero);
        now = 2000;
        inputs = new(7, 9, 0x80000003);
        var request = state.CreateRequest();
        Assert.That(request.CapturedSeconds, Is.EqualTo(1000UL));
        Assert.That(request.Inputs, Is.EqualTo(inputs));
        Assert.That(clockReads, Is.EqualTo(1));
        Assert.That(inputReads, Is.EqualTo(1));
        Assert.That(state.Complete(0, 240), Is.True);
        Assert.That(state.Interval, Is.EqualTo(240U));
        Assert.That(state.CreateRequest().CapturedSeconds, Is.EqualTo(2000UL));
        Assert.That(clockReads, Is.EqualTo(2));
    }

    [Test]
    public void ExplicitCorrectedClockOverridesContextPort()
    {
        var options = new Windows52230HeartbeatOptions { ServerSeconds = () => 9876 };
        var state = new Windows52230HeartbeatState(options, () => throw new Exception("unused context clock"));
        state.Registered(200);
        Assert.That(state.CreateRequest().CapturedSeconds, Is.EqualTo(9876UL));
    }

    [Test]
    public void SignedCounterGateIsIndependentOfProviderAndDoesNotInventIncrements()
    {
        int clockReads = 0;
        var options = new Windows52230HeartbeatOptions
        {
            Counter = 3, ReadInputs = () => new(0, 0, uint.MaxValue)
        };
        var state = new Windows52230HeartbeatState(options, () => (ulong)++clockReads);
        state.Registered(360);
        Assert.That(state.CreateRequest().Inputs.ProviderValue, Is.EqualTo(uint.MaxValue));
        Assert.That(options.Counter, Is.EqualTo(3));
        Assert.That(state.Complete(-10003, null), Is.False);
        Assert.That(clockReads, Is.EqualTo(1));
        Assert.That(options.Counter, Is.EqualTo(3));
        options.Counter = int.MinValue;
        Assert.That(state.Complete(-10003, null), Is.True);
        Assert.That(options.Counter, Is.Zero);
        Assert.That(state.Interval, Is.EqualTo(360U));
        Assert.That(clockReads, Is.EqualTo(2));
    }

    [TestCase("0801", true, 0U)]
    [TestCase("18E90218F403", true, 361U)]
    [TestCase("1D68010000", true, 360U)]
    [TestCase("1A00", true, 0U)]
    [TestCase("", false, 0U)]
    [TestCase("1A02FF", false, 0U)]
    public void NativeReplyPresenceAndParseResultAreSeparate(string hex, bool parsed, uint expected)
    {
        Assert.That(Windows52230HeartbeatState.TryReplyInterval(Convert.FromHexString(hex), out var value), Is.EqualTo(parsed));
        Assert.That(value, Is.EqualTo(expected));
    }

    [Test]
    public void MissingReplyFieldUses120ButParseFailureRetainsPreviousInterval()
    {
        var state = new Windows52230HeartbeatState(new(), () => 1000);
        state.Registered(350);
        Assert.That(state.Complete(0, null), Is.True);
        Assert.That(state.Interval, Is.EqualTo(350U));
        Assert.That(state.Complete(0, 0), Is.True);
        Assert.That(state.Interval, Is.EqualTo(120U));
        Assert.That(state.Complete(0, uint.MaxValue), Is.True);
        Assert.That(state.Interval, Is.EqualTo(500U));
    }

    [Test]
    public async Task NativeServiceWritesBothSilenceValuesAndSchedulingEpoch()
    {
        using var context = Context(Protocols.Windows, 537379411);
        IService service = new SsoHeartBeatService();
        var body = await service.Build(new SsoHeartBeatEventReq
        {
            Inputs = new(7, 9, 0x80000003), CapturedSeconds = 1600000000
        }, context);
        Assert.That(Convert.ToHexString(body.Span), Is.EqualTo("08011204080710091883808080082080A0F8FA05"));
        var zero = await service.Build(new SsoHeartBeatEventReq(), context);
        Assert.That(Convert.ToHexString(zero.Span), Is.EqualTo("080112040800100018002000"));
    }

    [Test]
    public async Task NativeServiceKeepsEmptyAndMalformedRepliesDistinctFromSuccess()
    {
        using var context = Context(Protocols.Windows, 537379411);
        IService service = new SsoHeartBeatService();
        var empty = (SsoHeartBeatEventResp)await service.Parse(ReadOnlyMemory<byte>.Empty, context);
        var bad = (SsoHeartBeatEventResp)await service.Parse(Convert.FromHexString("1A02FF"), context);
        var missing = (SsoHeartBeatEventResp)await service.Parse(Convert.FromHexString("0801"), context);
        Assert.That(empty.Parsed, Is.False);
        Assert.That(bad.Parsed, Is.False);
        Assert.That(missing.Parsed, Is.True);
        Assert.That(missing.Interval, Is.Zero);
    }

    [Test]
    public async Task InfoSyncExposesNestedRegistrationInterval()
    {
        using var context = Context(Protocols.Windows, 537379411);
        IService service = new InfoSyncService();
        var body = ProtoHelper.Serialize(new SsoSyncInfoResponse
        {
            RegisterResponse = new RegisterResponse { Msg = "register success", HeartbeatInterval = 361 }
        });
        var result = (InfoSyncEventResp)await service.Parse(body, context);
        Assert.That(result.Message, Is.EqualTo("register success"));
        Assert.That(result.HeartbeatInterval, Is.EqualTo(361U));
    }

    [TestCase(Protocols.Windows, 537379411, true)]
    [TestCase(Protocols.Windows, 537291048, false)]
    [TestCase(Protocols.AndroidPhone, 537379411, false)]
    public void DefaultPolicySelectsOnlyNativeWindowsProfile(Protocols protocol, int subAppId, bool selected)
    {
        using var context = Context(protocol, subAppId);
        Assert.That(Windows52230HeartbeatState.IsTarget(context), Is.EqualTo(selected));
        var owner = context.EventContext.GetLogic<WtExchangeLogic>();
        var native = typeof(WtExchangeLogic).GetField("_nativeHeartBeat", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);
        Assert.That(native is not null, Is.EqualTo(selected));
        Assert.That(context.Config.Windows52230Heartbeat.Counter, Is.Zero);
        Assert.That(context.Config.Windows52230Heartbeat.ReadInputs(), Is.EqualTo(new Windows52230HeartbeatInputs()));
    }

    [Test]
    public async Task OtherPcProfilesRetainOriginalRequestShape()
    {
        using var context = Context(Protocols.Windows, 537291048);
        IService service = new SsoHeartBeatService();
        var body = await service.Build(new SsoHeartBeatEventReq
        {
            Inputs = new(7, 9, 100), CapturedSeconds = 9876
        }, context);
        Assert.That(Convert.ToHexString(body.Span), Is.EqualTo("08011202080018002000"));
    }

    [Test]
    public void NumericMsfErrorRetainsInvalidOperationExceptionContract()
    {
        var error = new SsoResponseException(-10003, "server error");
        Assert.That(error, Is.InstanceOf<InvalidOperationException>());
        Assert.That(error.RetCode, Is.EqualTo(-10003));
        Assert.That(error.Message, Is.EqualTo("server error"));
    }

    [Test]
    public void SubmittedCompletionSurvivesKickAndLaterTimerArrangement()
    {
        using var context = Context(Protocols.Windows, 537379411);
        var owner = context.EventContext.GetLogic<WtExchangeLogic>();
        var state = (Windows52230HeartbeatState)Field("_nativeHeartBeat").GetValue(owner)!;
        Field("_nativeHeartBeatEnabled").SetValue(owner, true);
        state.Registered(300);
        Call(owner, "ArmNativeHeartBeat");
        var submitted = Field("_nativeHeartBeatTick").GetValue(owner)!;
        submitted.GetType().GetProperty("Submitted")!.SetValue(submitted, true);

        Call(owner, "StopSsoHeartBeat"); // The exact action taken by the Kick branch.
        Assert.That(Call(owner, "CompleteNativeHeartBeat", submitted, 0, (uint?)240), Is.True);
        Assert.That(state.Interval, Is.EqualTo(240U));

        // A later arrangement must not disown another already submitted reply.
        var another = Field("_nativeHeartBeatTick").GetValue(owner)!;
        another.GetType().GetProperty("Submitted")!.SetValue(another, true);
        state.Registered(400);
        Call(owner, "ArmNativeHeartBeat");
        Assert.That(Call(owner, "CompleteNativeHeartBeat", another, 0, (uint?)260), Is.True);
        Assert.That(state.Interval, Is.EqualTo(260U));
    }

    [Test]
    public void KickCancelsUnsubmittedTimerWhileDisposeRetiresCompletion()
    {
        using var context = Context(Protocols.Windows, 537379411);
        var owner = context.EventContext.GetLogic<WtExchangeLogic>();
        var state = (Windows52230HeartbeatState)Field("_nativeHeartBeat").GetValue(owner)!;
        Field("_nativeHeartBeatEnabled").SetValue(owner, true);
        state.Registered(300);
        Call(owner, "ArmNativeHeartBeat");
        var queued = Field("_nativeHeartBeatTick").GetValue(owner)!;
        Call(owner, "StopSsoHeartBeat");
        Assert.That(queued.GetType().GetProperty("Cancelled")!.GetValue(queued), Is.True);
        Assert.That(Call(owner, "CompleteNativeHeartBeat", queued, 0, (uint?)240), Is.False);

        Call(owner, "ArmNativeHeartBeat");
        var submitted = Field("_nativeHeartBeatTick").GetValue(owner)!;
        submitted.GetType().GetProperty("Submitted")!.SetValue(submitted, true);
        owner.Dispose();
        Assert.That(Call(owner, "CompleteNativeHeartBeat", submitted, 0, (uint?)240), Is.False);
        Assert.That(state.Interval, Is.EqualTo(300U));
    }

    private static FieldInfo Field(string name) => typeof(WtExchangeLogic)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static object? Call(WtExchangeLogic owner, string name, params object?[] arguments) =>
        typeof(WtExchangeLogic).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, arguments);

    private static BotContext Context(Protocols protocol, int subAppId) => BotFactory.Create(
        new BotConfig { Protocol = protocol },
        new BotAppInfo { AppId = 1600001604, SubAppId = subAppId });
}
