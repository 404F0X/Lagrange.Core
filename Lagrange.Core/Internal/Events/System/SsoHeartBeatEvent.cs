using System.Buffers.Binary;
using Lagrange.Core.Common;
using Lagrange.Core.Events;

namespace Lagrange.Core.Internal.Events.System;

internal class SsoHeartBeatEventReq : ProtocolEvent
{
    public Windows52230HeartbeatInputs Inputs { get; init; }

    public ulong CapturedSeconds { get; init; }
}

internal class SsoHeartBeatEventResp(int interval, bool parsed = true) : ProtocolEvent
{
    public int Interval { get; } = interval;

    public bool Parsed { get; } = parsed;
}

// Retains the existing InvalidOperationException contract while allowing owners
// to distinguish an actual MSF status from local send/parse exceptions.
internal sealed class SsoResponseException(int retCode, string message) : InvalidOperationException(message)
{
    public int RetCode { get; } = retCode;
}

internal sealed class Windows52230HeartbeatState(Windows52230HeartbeatOptions options, Func<ulong> serverSeconds)
{
    public uint Interval { get; private set; }

    public ulong CapturedSeconds { get; private set; }

    public static bool IsTarget(BotContext context) => context.Config.Protocol == Protocols.Windows
        && context.AppInfo.AppId == 1600001604 && context.AppInfo.SubAppId == 537379411;

    public void Registered(uint? interval) => Schedule(Clamp(interval ?? Interval));

    public SsoHeartBeatEventReq CreateRequest() => new()
    {
        Inputs = options.ReadInputs(), CapturedSeconds = CapturedSeconds
    };

    public bool Complete(int code, uint? interval)
    {
        if (code != 0 && options.Counter > 2) return false;
        options.Counter = 0;
        Schedule(code == 0 && interval is { } value ? Clamp(value) : Interval <= 59 ? 120 : Interval);
        return true;
    }

    private void Schedule(uint interval)
    {
        Interval = interval;
        CapturedSeconds = (options.ServerSeconds ?? serverSeconds)();
    }

    private static uint Clamp(uint interval) => Math.Clamp(interval, 120U, 500U);

    public static uint? RegistrationInterval(ReadOnlySpan<byte> body)
    {
        if (!TryReadField(body, 7, out _, out int offset, out int length) || offset < 0) return null;
        return TryReadField(body.Slice(offset, length), 4, out var interval, out _, out _) ? interval : null;
    }

    public static bool TryReplyInterval(ReadOnlySpan<byte> body, out uint interval)
    {
        bool parsed = TryReadField(body, 3, out var value, out _, out _);
        interval = value ?? 0;
        return parsed;
    }

    // The native CPB getter keeps the first repeated value of the current kind,
    // accepts fixed integers, and returns zero for an absent/non-numeric field.
    private static bool TryReadField(ReadOnlySpan<byte> body, uint target, out uint? number,
        out int bytesOffset, out int bytesLength)
    {
        number = null;
        bytesOffset = -1;
        bytesLength = 0;
        if (body.IsEmpty) return false;
        int offset = 0, kind = 0;
        while (offset < body.Length)
        {
            // A failed tag read has the same native stop semantics as tag zero.
            if (!ReadVarint(body, ref offset, out var rawTag)) break;
            uint tag = unchecked((uint)rawTag), wire = tag & 7;
            if (tag == 0 || wire == 4) break;
            ulong value;
            int start = offset, length = 0;
            if (wire == 0)
            {
                if (!ReadVarint(body, ref offset, out value)) return false;
            }
            else if (wire is 1 or 2 or 5)
            {
                uint size;
                if (wire == 2)
                {
                    if (!ReadVarint(body, ref offset, out var rawSize)) return false;
                    size = unchecked((uint)rawSize);
                }
                else size = wire == 1 ? 8U : 4U;
                if (size > (uint)(body.Length - offset)) return false;
                start = offset;
                length = (int)size;
                value = wire == 1 ? BinaryPrimitives.ReadUInt64LittleEndian(body[offset..])
                    : wire == 5 ? BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]) : 0;
                offset += length;
            }
            else return false;
            if ((tag >> 3) != target) continue;
            int nextKind = wire == 2 ? 1 : 2;
            if (kind == nextKind) continue;
            kind = nextKind;
            number = wire == 2 ? null : unchecked((uint)value);
            bytesOffset = wire == 2 ? start : -1;
            bytesLength = length;
        }
        return true;
    }

    private static bool ReadVarint(ReadOnlySpan<byte> body, ref int offset, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (offset == body.Length) return false;
            byte next = body[offset++];
            value |= (ulong)(next & 127) << shift;
            if (next < 128) return true;
        }
        return false;
    }
}
