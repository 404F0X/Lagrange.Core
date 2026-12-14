using Lagrange.Core.Common;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;
using Lagrange.Core.Internal.Logic;

namespace Lagrange.Core.Internal.Services.Message;

[EventSubscribe<PushMessageEvent>(Protocols.All)]
[Service("trpc.msg.olpush.OlPushService.MsgPush")]
internal class PushMessageService : BaseService<PushMessageEvent, PushMessageEvent>
{
    protected override ValueTask<PushMessageEvent> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var msg = ProtoHelper.Deserialize<MsgPush>(input.Span);
        if (Windows52230HeartbeatState.IsTarget(context))
        {
            try { context.EventContext.GetLogic<MessageSyncLogic>().History.Add([msg.CommonMessage]); }
            catch (IOException error) { context.LogWarning("WindowsMessageSync", "History storage failed: {0}", null, error.GetType().Name); }
            catch (UnauthorizedAccessException error) { context.LogWarning("WindowsMessageSync", "History storage failed: {0}", null, error.GetType().Name); }
        }
        
        return new ValueTask<PushMessageEvent>(new PushMessageEvent(msg, input));
    }
}
