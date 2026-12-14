using Lagrange.Core.Common.Entity;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Common;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Logic;

internal class MessagingLogic(BotContext context) : ILogic
{
    private readonly MessagePacker _packer = new(context);

    public Task<BotMessage> Parse(CommonMessage msg) => _packer.Parse(msg);

    private MessageSyncLogic Sync => context.EventContext.GetLogic<MessageSyncLogic>();

    public ulong? LatestSynchronizedSequence(MessageType type, long peerUin) =>
        Windows52230HeartbeatState.IsTarget(context) ? Sync.History.LatestSequence(WireType(type), peerUin) : null;

    public async Task<List<BotMessage>> GetSynchronizedMessages(MessageType type, long peerUin, ulong start, ulong end)
    {
        var result = new List<BotMessage>();
        if (!Windows52230HeartbeatState.IsTarget(context)) return result;
        foreach (var message in Sync.History.Get(WireType(type), peerUin, start, end))
            result.Add(await _packer.Parse(message, resolveRemote: false));
        return result;
    }

    private static int WireType(MessageType type) => type switch
    {
        MessageType.Group => 82, MessageType.Private => 166, MessageType.Temp => 141,
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private void RememberHistory(IEnumerable<CommonMessage> messages)
    {
        if (!Windows52230HeartbeatState.IsTarget(context)) return;
        try { Sync.History.Add(messages); }
        catch (IOException error) { context.LogWarning("WindowsMessageSync", "History storage failed: {0}", null, error.GetType().Name); }
        catch (UnauthorizedAccessException error) { context.LogWarning("WindowsMessageSync", "History storage failed: {0}", null, error.GetType().Name); }
    }

    public Task<CommonMessage> BuildFake(BotMessage msg) => _packer.BuildFake(msg);

    public async Task<List<BotMessage>> GetGroupMessage(long groupUin, ulong startSequence, ulong endSequence)
    {
        if (Windows52230HeartbeatState.IsTarget(context) && Sync.History.Covers(82, groupUin, startSequence, endSequence))
            return await GetSynchronizedMessages(MessageType.Group, groupUin, startSequence, endSequence);
        var result = await context.EventContext.SendEvent<GetGroupMessageEventResp>(new GetGroupMessageEventReq(groupUin, startSequence, endSequence));
        RememberHistory(result.Chains);
        var messages = new List<BotMessage>(result.Chains.Count);
        foreach (var chain in result.Chains) messages.Add(await Parse(chain));
        return messages;
    }

    public async Task<List<BotMessage>> GetRoamMessage(long peerUin, uint time, uint count)
    {
        string peerUid = context.CacheContext.ResolveCachedUid(peerUin) ?? throw new InvalidTargetException(peerUin);
        var result = await context.EventContext.SendEvent<GetRoamMessageEventResp>(new GetRoamMessageEventReq(peerUid, time, count));
        var messages = new List<BotMessage>(result.Chains.Count);
        foreach (var chain in result.Chains) messages.Add(await Parse(chain));
        return messages;
    }

    public async Task<List<BotMessage>> GetC2CMessage(long peerUin, ulong startSequence, ulong endSequence)
    {
        if (Windows52230HeartbeatState.IsTarget(context) && Sync.History.Covers(166, peerUin, startSequence, endSequence))
            return await GetSynchronizedMessages(MessageType.Private, peerUin, startSequence, endSequence);
        string peerUid = context.CacheContext.ResolveCachedUid(peerUin) ?? throw new InvalidTargetException(peerUin);
        var result = await context.EventContext.SendEvent<GetC2CMessageEventResp>(new GetC2CMessageEventReq(peerUid, startSequence, endSequence));
        RememberHistory(result.Chains);
        var messages = new List<BotMessage>(result.Chains.Count);
        foreach (var chain in result.Chains) messages.Add(await Parse(chain));
        return messages;
    }

    public async Task<BotMessage> SendFriendMessage(long friendUin, MessageChain chain)
    {
        var friend = await context.CacheContext.ResolveFriend(friendUin) ?? throw new InvalidTargetException(friendUin);
        var self = await context.CacheContext.ResolveFriend(context.BotUin) ?? throw new InvalidTargetException(context.BotUin);
        var message = await BuildMessage(chain, self, friend);
        var result = await context.EventContext.SendEvent<SendMessageEventResp>(new SendMessageEventReq(message));

        if (result == null) throw new InvalidOperationException();
        if (result.Result != 0) throw new OperationException(result.Result);

        message.Sequence = result.Sequence;
        message.Time = result.SendTime;

        return message;
    }

    public async Task<BotMessage> SendGroupMessage(long groupUin, MessageChain chain)
    {
        var (group, self) = await context.CacheContext.ResolveMember(groupUin, context.BotUin) ?? throw new InvalidTargetException(context.BotUin, groupUin);
        var message = await BuildMessage(chain, self, group);
        var result = await context.EventContext.SendEvent<SendMessageEventResp>(new SendMessageEventReq(message));

        if (result == null) throw new InvalidOperationException();
        if (result.Result != 0) throw new OperationException(result.Result);

        message.Sequence = result.Sequence;
        message.Time = result.SendTime;

        return message;
    }

    public Task RecallMessage(BotMessage message)
    {
        return message.Contact switch
        {
            BotGroupMember member => context.EventContext.SendEvent<GroupRecallMsgEventResp>(
                new GroupRecallMsgEventReq(
                    member.Group.GroupUin,
                    message.Sequence
                )
            ).AsTask(),
            BotFriend friend => context.EventContext.SendEvent<C2CRecallMsgEventResp>(new C2CRecallMsgEventReq(
                friend.Uin == context.BotUin ? message.Receiver.Uid : friend.Uid,
                message.Sequence,
                message.ClientSequence,
                message.Random,
                (uint)message.Time
            )).AsTask(),
            _ => throw new NotImplementedException(),
        };
    }

    public Task SetEssenceMessage(BotMessage message)
    {
        if (message.Contact is not BotGroupMember member) throw new ArgumentException("Only group messages can be set as essence messages.", nameof(message));

        return SetEssenceMessage(member.Group.GroupUin, message.Sequence, message.Random);
    }

    public Task RemoveEssenceMessage(BotMessage message)
    {
        if (message.Contact is not BotGroupMember member) throw new ArgumentException("Only group messages can be removed from essence messages.", nameof(message));

        return RemoveEssenceMessage(member.Group.GroupUin, message.Sequence, message.Random);
    }

    public Task SetEssenceMessage(long groupUin, ulong sequence, uint random)
    {
        return context.EventContext.SendEvent<SetEssenceMessageEventResp>(new SetEssenceMessageEventReq(groupUin, sequence, random)).AsTask();
    }

    public Task RemoveEssenceMessage(long groupUin, ulong sequence, uint random)
    {
        return context.EventContext.SendEvent<RemoveEssenceMessageEventResp>(new RemoveEssenceMessageEventReq(groupUin, sequence, random)).AsTask();
    }

    private async Task<BotMessage> BuildMessage(MessageChain chain, BotContact contact, BotContact receiver)
    {
        uint random = (uint)Random.Shared.Next();
        var message = new BotMessage(chain, contact, receiver, DateTimeOffset.Now.ToUnixTimeSeconds())
        {
            Random = random,
            MessageId = (0x10000000ul << 32) | random
        };

        foreach (var entity in chain)
        {
            await entity.Preprocess(context, message);
        }

        return message;
    }
}
