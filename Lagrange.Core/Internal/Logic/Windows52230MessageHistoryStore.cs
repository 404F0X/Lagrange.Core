using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Logic;

/// <summary>Account/device-local history with detached protobuf message values.</summary>
internal sealed class Windows52230MessageHistoryStore(BotContext context) : IWindows52230MessageHistoryStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Identity, Dictionary<MessageKey, byte[]>> _partitions = new();
    private readonly string? _directory = context.Config.Windows52230MessageSyncDirectory is { } directory
        ? Path.GetFullPath(directory) : null;

    private sealed record Identity(long Uin, string Uid, string Guid);
    private readonly record struct MessageKey(int Type, long Peer, ulong Sequence);

    public int Add(IEnumerable<CommonMessage> messages)
    {
        lock (_gate)
        {
            var identity = CurrentIdentity();
            var current = Partition(identity);
            var candidate = new Dictionary<MessageKey, byte[]>(current);
            int added = 0;
            foreach (var message in messages)
            {
                byte[] bytes = ProtoHelper.Serialize(message).ToArray();
                var detached = ProtoHelper.Deserialize<CommonMessage>(bytes);
                if (TryKey(detached, identity.Uin, out var key) && candidate.TryAdd(key, bytes)) added++;
            }
            if (added == 0) return 0;
            Persist(identity, candidate);
            _partitions[identity] = candidate;
            return added;
        }
    }

    public List<CommonMessage> Get(int messageType, long peerUin, ulong startSequence, ulong endSequence)
    {
        lock (_gate)
        {
            var current = Partition(CurrentIdentity());
            return current.Where(entry => entry.Key.Type == messageType && entry.Key.Peer == peerUin
                    && entry.Key.Sequence >= startSequence && entry.Key.Sequence <= endSequence)
                .OrderBy(entry => entry.Key.Sequence)
                // A decoder may retain byte slices; its input must also be detached.
                .Select(entry => ProtoHelper.Deserialize<CommonMessage>(entry.Value.ToArray())).ToList();
        }
    }

    public ulong? LatestSequence(int messageType, long peerUin)
    {
        lock (_gate)
        {
            ulong? latest = null;
            foreach (var key in Partition(CurrentIdentity()).Keys)
                if (key.Type == messageType && key.Peer == peerUin && (latest is null || key.Sequence > latest.Value))
                    latest = key.Sequence;
            return latest;
        }
    }

    public bool Covers(int messageType, long peerUin, ulong startSequence, ulong endSequence)
    {
        lock (_gate)
        {
            var current = Partition(CurrentIdentity());
            if (endSequence < startSequence) return false;
            ulong distance = endSequence - startSequence;
            // At least distance+1 distinct keys are required. This also excludes
            // [0, ulong.MaxValue] before the addition could overflow.
            if (distance >= (ulong)current.Count) return false;
            ulong count = 0;
            foreach (var key in current.Keys)
                if (key.Type == messageType && key.Peer == peerUin
                    && key.Sequence >= startSequence && key.Sequence <= endSequence) count++;
            return count == distance + 1;
        }
    }

    private Identity CurrentIdentity() => new(context.Keystore.Uin, context.Keystore.Uid,
        Convert.ToHexString(context.Keystore.Guid));

    private Dictionary<MessageKey, byte[]> Partition(Identity identity)
    {
        if (_partitions.TryGetValue(identity, out var current)) return current;
        var loaded = new Dictionary<MessageKey, byte[]>();
        if (_directory is not null && identity.Uin != 0)
        {
            string path = FilePath(identity);
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                var document = JsonSerializer.Deserialize(stream, Windows52230HistoryJsonContext.Default.Windows52230HistoryFile)
                    ?? throw new InvalidDataException("MSGSYNC_HISTORY_DOCUMENT_REQUIRED");
                if (document.Version != 1 || document.Uin != identity.Uin || document.Uid != identity.Uid
                    || document.Guid != identity.Guid)
                    throw new InvalidDataException("MSGSYNC_HISTORY_IDENTITY_MISMATCH");
                foreach (byte[] bytes in document.Messages)
                {
                    var message = ProtoHelper.Deserialize<CommonMessage>(bytes);
                    if (TryKey(message, identity.Uin, out var key)) loaded.TryAdd(key, bytes);
                }
            }
        }
        _partitions.Add(identity, loaded);
        return loaded;
    }

    private static bool TryKey(CommonMessage message, long botUin, out MessageKey key)
    {
        key = default;
        if (message.RoutingHead is not { } routing || message.ContentHead is not { } content) return false;
        long peer;
        ulong sequence;
        switch (content.Type)
        {
            case 82 when routing.Group is { } group:
                peer = group.GroupCode;
                sequence = content.Sequence;
                break;
            case 166:
                peer = routing.FromUin == botUin ? routing.ToUin : routing.FromUin;
                sequence = content.ClientSequence;
                break;
            case 141:
                peer = routing.FromUin == botUin ? routing.ToUin : routing.FromUin;
                sequence = content.Sequence;
                break;
            default: return false;
        }
        key = new(content.Type, peer, sequence);
        return true;
    }

    private string FilePath(Identity identity)
    {
        string uid = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.Uid)));
        return Path.Combine(_directory!, $"{identity.Uin.ToString(CultureInfo.InvariantCulture)}-{identity.Guid}-{uid}.history.private.json");
    }

    private void Persist(Identity identity, Dictionary<MessageKey, byte[]> candidate)
    {
        if (_directory is null || identity.Uin == 0) return;
        Directory.CreateDirectory(_directory);
        string destination = FilePath(identity);
        string temporary = destination + "." + System.Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var document = new Windows52230HistoryFile
            {
                Uin = identity.Uin, Uid = identity.Uid, Guid = identity.Guid,
                Messages = candidate.OrderBy(entry => entry.Key.Type).ThenBy(entry => entry.Key.Peer)
                    .ThenBy(entry => entry.Key.Sequence).Select(entry => entry.Value).ToList()
            };
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document, Windows52230HistoryJsonContext.Default.Windows52230HistoryFile);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}

internal sealed class Windows52230HistoryFile
{
    public int Version { get; set; } = 1;
    public long Uin { get; set; }
    public string Uid { get; set; } = "";
    public string Guid { get; set; } = "";
    public List<byte[]> Messages { get; set; } = [];
}

[JsonSerializable(typeof(Windows52230HistoryFile))]
internal partial class Windows52230HistoryJsonContext : JsonSerializerContext;
