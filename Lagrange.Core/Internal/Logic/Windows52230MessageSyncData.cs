using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Internal.Packets.System;
using Lagrange.Core.Utility;

namespace Lagrange.Core.Internal.Logic;

internal sealed class Windows52230MessageSyncData(BotContext context)
{
    private readonly object _gate = new();
    private string? _identity, _path;
    private Snapshot _saved = new();
    private ulong _groupTime, _c2cTime;
    private byte[] _current = [], _last = [];

    internal void ResetStage()
    {
        lock (_gate)
        {
            Load();
            _groupTime = _c2cTime = 0;
            _current = _last = [];
        }
    }

    internal void StageCookies(SystemNotifications notifications)
    {
        lock (_gate)
        {
            Load();
            _current = notifications.CurrentCookie.ToArray();
            _last = notifications.LastCookie.ToArray();
        }
    }

    internal void StageMessageTime(bool group, ulong unixSeconds)
    {
        lock (_gate)
        {
            Load();
            if (group) _groupTime = Math.Max(_groupTime, unixSeconds);
            else _c2cTime = Math.Max(_c2cTime, unixSeconds);
        }
    }

    // 0141D97E is called for state2 (including failure) and state7, not state4.
    // The Windows SilenceService .v48 explicitly writes false. BF07 is max-only;
    // both cookie setters ignore empty bytes. Cookie contents remain opaque.
    internal void Commit()
    {
        lock (_gate)
        {
            Load();
            var next = _saved with
            {
                GroupTime = Math.Max(_saved.GroupTime, _groupTime),
                C2CTime = Math.Max(_saved.C2CTime, _c2cTime),
                CurrentCookie = _current.Length == 0 ? _saved.CurrentCookie : _current.ToArray(),
                LastCookie = _last.Length == 0 ? _saved.LastCookie : _last.ToArray()
            };
            Save(next);
        }
    }

    internal BotMessageSyncEvent RecordBatch(uint flags, uint pushFlag, int storedMessages,
        ReadOnlyMemory<byte> payload)
    {
        lock (_gate)
        {
            Load();
            long id = checked(_saved.BatchId + 1);
            var batch = new RawBatch(id, flags, pushFlag, payload.ToArray());
            var next = _saved with { BatchId = id, Batches = [.._saved.Batches, batch] };
            Save(next);
            return new BotMessageSyncEvent(id, flags, pushFlag, storedMessages, batch.Payload);
        }
    }

    internal ReadOnlyMemory<byte> Build(SsoInfoSyncRequest packet)
    {
        lock (_gate)
        {
            Load();
            // The Windows NormalConfig and app-status getters are native no-ops:
            // the producer's empty PB and explicit zero remain authoritative.
            return ProtoHelper.Serialize(new Windows52230SsoInfoSync
            {
                SyncFlag = packet.SyncFlag, ReqRandom = packet.ReqRandom,
                CurActiveStatus = packet.CurActiveStatus, GroupLastMsgTime = _saved.GroupTime,
                C2CSyncInfo = new Windows52230C2CSyncInfo
                {
                    CurrentCookie = _saved.CurrentCookie,
                    LastMsgTime = _saved.C2CTime,
                    LastCookie = _saved.LastCookie
                },
                NormalConfig = packet.NormalConfig, RegisterInfo = packet.RegisterInfo,
                Unknown = packet.Unknown, AppState = packet.AppState
            });
        }
    }

    private void Load()
    {
        var keys = context.Keystore;
        string identity = $"{keys.Uin}:{keys.Uid}:{Convert.ToHexString(keys.Guid)}";
        if (_identity == identity) return;
        string? path = null;
        if (keys.Uin != 0 && context.Config.Windows52230MessageSyncDirectory is { } directory)
        {
            string uid = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keys.Uid)));
            path = Path.Combine(directory, $"{keys.Uin}-{Convert.ToHexString(keys.Guid)}-{uid}.sync.private.json");
        }
        var saved = path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), Windows52230SyncJsonContext.Default.Snapshot) ?? throw new InvalidDataException("EMPTY_MESSAGE_SYNC_STATE")
            : new Snapshot { Uin = keys.Uin, Uid = keys.Uid, Guid = keys.Guid.ToArray() };
        if (saved.Uin != keys.Uin || saved.Uid != keys.Uid || !saved.Guid.AsSpan().SequenceEqual(keys.Guid))
            throw new InvalidDataException("MESSAGE_SYNC_STATE_IDENTITY_MISMATCH");
        _saved = saved;
        _identity = identity;
        _path = path;
        _groupTime = _c2cTime = 0;
        _current = _last = [];
    }

    private void Save(Snapshot next)
    {
        if (_path is { } path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + System.Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, next, Windows52230SyncJsonContext.Default.Snapshot);
                    stream.Flush(flushToDisk: true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        _saved = next;
    }

    internal sealed record RawBatch(long Id, uint RequestFlags, uint PushFlag, byte[] Payload);
    internal sealed record Snapshot
    {
        public long Uin { get; init; }
        public string Uid { get; init; } = "";
        public byte[] Guid { get; init; } = [];
        public ulong GroupTime { get; init; }
        public ulong C2CTime { get; init; }
        public byte[] CurrentCookie { get; init; } = [];
        public byte[] LastCookie { get; init; } = [];
        public long BatchId { get; init; }
        public List<RawBatch> Batches { get; init; } = [];
    }
}

[JsonSerializable(typeof(Windows52230MessageSyncData.Snapshot))]
internal partial class Windows52230SyncJsonContext : JsonSerializerContext;
