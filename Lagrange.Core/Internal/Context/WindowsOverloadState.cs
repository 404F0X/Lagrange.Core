using System.Text;
using Lagrange.Core.Internal.Packets.System;

namespace Lagrange.Core.Internal.Context;

internal sealed class WindowsServerOverloadException() : Exception("Server Overload")
{
    public int ErrorCode => 0xF5BB0;
}

/// <summary>Windows 52230's incrementally updated command-overload rules.</summary>
internal sealed class WindowsOverloadState(Func<long>? utcTicks = null)
{
    private readonly Func<long> _utcTicks = utcTicks ?? (() => DateTime.UtcNow.Ticks);
    private readonly object _gate = new();
    private readonly Dictionary<string, Rule> _rules = new(StringComparer.Ordinal);

    private sealed record Rule(long Expiry, bool Metadata);

    internal void Apply(ReadOnlySpan<byte> payload)
    {
        // Keys retain every command byte, including NUL/invalid UTF-8. The outgoing
        // SSO command is converted through its UTF-8 wire representation below.
        var entries = Decode(payload);
        lock (_gate)
        {
            long now = _utcTicks();
            foreach (var entry in entries)
            {
                if (unchecked((uint)entry.Duration) > 1800) continue;
                string key = Encoding.Latin1.GetString(entry.Command);
                _rules.Remove(key);
                if (Wildcard(key, out string prefix))
                {
                    foreach (var old in _rules.ToArray())
                        if (old.Value.Expiry <= now || (TwoParts(old.Key, out int dot)
                            && old.Key.AsSpan(0, dot).SequenceEqual(prefix)))
                            _rules.Remove(old.Key);
                }
                _rules[key] = new(unchecked(now + (long)entry.Duration * TimeSpan.TicksPerSecond), entry.Metadata);
            }
        }
    }

    internal void ThrowIfBlocked(string command)
    {
        string key = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(command));
        lock (_gate)
        {
            long now = _utcTicks();
            if (TwoParts(key, out int dot) && Match(key[..dot] + ".*", now)) return;
            Match(key, now);
        }
    }

    // A found-but-expired wildcard consumes the lookup and directly permits the
    // command. Only an absent wildcard allows the exact-key lookup to run.
    private bool Match(string key, long now)
    {
        if (!_rules.TryGetValue(key, out var rule)) return false;
        if (now < rule.Expiry) throw new WindowsServerOverloadException();
        _rules.Remove(key);
        return true;
    }

    private static bool TwoParts(string key, out int dot)
    {
        dot = key.IndexOf('.');
        return dot >= 0 && dot == key.LastIndexOf('.');
    }

    private static bool Wildcard(string key, out string prefix)
    {
        bool wildcard = TwoParts(key, out int dot) && key.AsSpan(dot + 1).SequenceEqual("*");
        prefix = wildcard ? key[..dot] : "";
        return wildcard;
    }

    private sealed class Entry
    {
        internal byte[] Command = [];
        internal int Duration;
        internal bool Metadata;
    }

    private static List<Entry> Decode(ReadOnlySpan<byte> payload)
    {
        var input = new StickyReader(payload);
        var entries = new List<Entry>();
        if (!input.Field(0, required: true, out int type) || type != 9) return entries;
        int count = input.Count();
        for (int i = 0; i < count; i++)
        {
            var entry = new Entry();
            entries.Add(entry);
            if (input.BeginStruct())
            {
                entry.Command = input.Bytes(0, required: true);
                entry.Duration = input.Int32(1, required: true);
                input.Int32(2, required: true);
                input.Bytes(3, required: true);
                entry.Metadata = input.Byte(4, required: false) != 0;
                input.EndStruct();
            }
            if (input.Error)
            {
                // Native resize(N) creates all records before decoding. Every
                // remaining default record writes the same empty key/zero rule;
                // one representative preserves their complete final effect.
                if (i + 1 < count) entries.Add(new Entry());
                break;
            }
        }
        return entries;
    }

    // A required field miss or malformed value is sticky. Completed/default
    // entries are deliberately retained rather than rejecting the whole push.
    private ref struct StickyReader(ReadOnlySpan<byte> payload)
    {
        private WindowsConfigPushCodec.Reader _reader = new(payload);
        internal bool Error { get; private set; }

        internal bool Field(int tag, bool required, out int type)
        {
            type = 12;
            if (Error) return false;
            try
            {
                while (!_reader.End)
                {
                    var saved = _reader;
                    var head = _reader.Head();
                    if (head.Type == 11 || head.Tag > tag)
                    {
                        _reader = saved;
                        break;
                    }
                    if (head.Tag == tag) { type = head.Type; return true; }
                    _reader.Skip(head.Type);
                }
            }
            catch (InvalidDataException) { Error = true; }
            Error |= required;
            return false;
        }

        internal int Count()
        {
            if (!Field(0, required: true, out int type)) return 0;
            try
            {
                int count = _reader.Int32(type);
                if (count >= 0) return count;
            }
            catch (InvalidDataException) { }
            Error = true;
            return 0;
        }

        internal int Int32(int tag, bool required)
        {
            if (!Field(tag, required, out int type)) return 0;
            try { return _reader.Int32(type); }
            catch (InvalidDataException) { Error = true; return 0; }
        }

        internal sbyte Byte(int tag, bool required)
        {
            if (!Field(tag, required, out int type)) return 0;
            try
            {
                if (type is 0 or 12) return unchecked((sbyte)_reader.Integer(type));
            }
            catch (InvalidDataException) { }
            Error = true;
            return 0;
        }

        internal byte[] Bytes(int tag, bool required)
        {
            if (!Field(tag, required, out int type)) return [];
            byte[] result = [];
            try
            {
                if (type == 13)
                {
                    if (_reader.Head() is not { Tag: 0, Type: 0 }) throw new InvalidDataException();
                }
                else if (type != 9) throw new InvalidDataException();
                int count = Count();
                if (Error) return [];
                result = new byte[count];
                for (int i = 0; i < result.Length; i++)
                {
                    int itemType = 0;
                    if (type == 9)
                    {
                        var item = _reader.Head();
                        if (item.Tag != 0 || item.Type is not (0 or 12)) throw new InvalidDataException();
                        itemType = item.Type;
                    }
                    result[i] = unchecked((byte)_reader.Integer(itemType));
                }
            }
            catch (InvalidDataException)
            {
                Error = true;
                // simple-list checks the complete raw span before any copy;
                // list<char> writes each byte and retains its decoded prefix.
                if (type == 13) Array.Clear(result);
            }
            return result;
        }

        internal bool BeginStruct()
        {
            if (Error) return false;
            try { if (_reader.Head() is { Tag: 0, Type: 10 }) return true; }
            catch (InvalidDataException) { }
            Error = true;
            return false;
        }

        internal void EndStruct()
        {
            if (Error) return;
            try
            {
                while (true)
                {
                    var head = _reader.Head();
                    if (head.Type == 11) return;
                    _reader.Skip(head.Type);
                }
            }
            catch (InvalidDataException) { Error = true; }
        }
    }
}
