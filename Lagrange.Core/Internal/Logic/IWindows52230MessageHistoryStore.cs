using Lagrange.Core.Internal.Packets.Message;

namespace Lagrange.Core.Internal.Logic;

internal interface IWindows52230MessageHistoryStore
{
    int Add(IEnumerable<CommonMessage> messages);
    List<CommonMessage> Get(int messageType, long peerUin, ulong startSequence, ulong endSequence);
    ulong? LatestSequence(int messageType, long peerUin);
    bool Covers(int messageType, long peerUin, ulong startSequence, ulong endSequence);
}
