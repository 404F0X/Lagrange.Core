using Lagrange.Core.Common;

namespace Lagrange.Core.Events.EventArgs;

public sealed class BotMsgSyncParametersEvent(Windows52230MsgSyncParameters parameters) : EventBase
{
    public Windows52230MsgSyncParameters Parameters { get; } = parameters;

    public override string ToEventMessage() =>
        $"{nameof(BotMsgSyncParametersEvent)}: Result={Parameters.Result}, Devices={Parameters.OnlineDevices.Count}";
}
