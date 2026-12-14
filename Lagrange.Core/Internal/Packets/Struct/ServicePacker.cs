using System.Runtime.InteropServices;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.System;
using System.Buffers.Binary;
using Lagrange.Core.Services;
using Lagrange.Core.Utility.Binary;
using Lagrange.Core.Utility.Cryptography;

namespace Lagrange.Core.Internal.Packets.Struct;

internal class ServicePacker(BotContext context) : StructBase(context)
{
    private static readonly ReadOnlyMemory<byte> EmptyD2Key = new byte[16];
    private readonly BotContext _context = context;
    
    public ReadOnlyMemory<byte> BuildProtocol12(BinaryPacket sso, ServiceAttribute options)
    {
        var cipher = options.EncryptType switch
        {
            EncryptType.NoEncrypt => sso.CreateReadOnlySpan(),
            EncryptType.EncryptEmpty => TeaProvider.Encrypt(sso.CreateReadOnlySpan(), EmptyD2Key.Span),
            EncryptType.EncryptD2Key => TeaProvider.Encrypt(sso.CreateReadOnlySpan(), Keystore.WLoginSigs.D2Key),
            _ => throw new ArgumentOutOfRangeException(nameof(options.EncryptType), options.EncryptType, null)
        };
        sso.Dispose(); // may allocate on the heap, ensure to return it to the ArrayPool after encryption
        
        var writer = new BinaryPacket(0x200); // TODO: Implement the packet size
        
        writer.EnterLengthBarrier<int>();
        
        writer.Write(12);
        writer.Write((byte)options.EncryptType);
        if (options.EncryptType == EncryptType.EncryptD2Key) writer.Write(Keystore.WLoginSigs.D2, Prefix.Int32 | Prefix.WithPrefix);
        else writer.Write(4);
        writer.Write((byte)0);
        writer.Write(OuterUin(options.Command, options), Prefix.Int32 | Prefix.WithPrefix);
        writer.Write(cipher);
        
        writer.ExitLengthBarrier<int>(true);
        
        return writer.ToArray();
    }

    public ReadOnlyMemory<byte> BuildProtocol13(BotSsoPacket sso, BinaryPacket payload, ServiceAttribute options)
    {
        var cipher = options.EncryptType switch
        {
            EncryptType.NoEncrypt => payload.CreateReadOnlySpan(),
            EncryptType.EncryptEmpty => TeaProvider.Encrypt(payload.CreateReadOnlySpan(), EmptyD2Key.Span),
            EncryptType.EncryptD2Key => TeaProvider.Encrypt(payload.CreateReadOnlySpan(), Keystore.WLoginSigs.D2Key),
            _ => throw new ArgumentOutOfRangeException(nameof(options.EncryptType), options.EncryptType, null)
        }; // the payload would always be allocated on the stack for packetType 13
        
        var writer = new BinaryPacket(0x200);
        
        writer.EnterLengthBarrier<int>();
        
        writer.Write(13);
        writer.Write((byte)options.EncryptType);
        writer.Write(sso.Sequence);
        writer.Write((byte)0);
        writer.Write(OuterUin(sso.Command, options), Prefix.Int32 | Prefix.WithPrefix);
        writer.Write(cipher);
        
        writer.ExitLengthBarrier<int>(true);
        
        return writer.ToArray();
    }

    private string OuterUin(string command, ServiceAttribute options) =>
        Windows52230HeartbeatState.IsTarget(_context) && options.EncryptType == EncryptType.EncryptEmpty
            && command is "wtlogin.login" or "wtlogin.trans_emp"
                ? _context.SessionBridge.MsfDefaultUin : Keystore.Uin.ToString();

    public ReadOnlySpan<byte> Parse(ReadOnlySpan<byte> input)
    {
        var reader = new BinaryPacket(input);
        
        uint length = reader.Read<uint>();
        int protocol = reader.Read<int>();
        var authFlag = (EncryptType)reader.Read<byte>();
        byte dummy = reader.Read<byte>();
        
        int uinLength = reader.Read<int>();
        Span<char> uin = stackalloc char[uinLength - 4];
        reader.ReadString(uin);

        var encrypted = reader.ReadBytes();
        
        switch (authFlag)
        {
            case EncryptType.NoEncrypt:
                return encrypted;
            case EncryptType.EncryptEmpty:
                if (TryDecrypt(encrypted, EmptyD2Key.Span, out var emptyPlain)) return emptyPlain;
                throw new InvalidDataException("SSO_DECRYPT_FAILED");
            case EncryptType.EncryptD2Key:
                lock (_context.SessionBridge.Gate)
                {
                    if (TryDecrypt(encrypted, Keystore.WLoginSigs.D2Key, out var current)) return current;
                    if (_context.SessionBridge.PreviousD2Key is { } previous
                        && TryDecrypt(encrypted, previous, out var old)) return old;
                }
                throw new InvalidDataException("SSO_DECRYPT_FAILED");
            default:
                throw new InvalidOperationException($"Unrecognized auth flag: {authFlag}");
        }

    }

    private static bool TryDecrypt(ReadOnlySpan<byte> encrypted, ReadOnlySpan<byte> key, out byte[] plain)
    {
        plain = [];
        if (key.Length != 16 || encrypted.Length < 16 || (encrypted.Length & 7) != 0) return false;
        // Decrypt a copy: retrying the prior key and delivering raw SDK replies
        // must never observe ciphertext already changed by an earlier attempt.
        var buffer = new byte[encrypted.Length];
        TeaProvider.Decrypt(encrypted, buffer, key);
        int start = (buffer[0] & 7) + 3;
        if (start > buffer.Length - 7) return false;
        for (int i = buffer.Length - 7; i < buffer.Length; i++)
            if (buffer[i] != 0) return false;
        var candidate = buffer.AsSpan(start, buffer.Length - start - 7);
        if (candidate.Length < 12) return false;
        uint head = BinaryPrimitives.ReadUInt32BigEndian(candidate);
        if (head < 8 || head > candidate.Length - 4) return false;
        uint body = BinaryPrimitives.ReadUInt32BigEndian(candidate[(int)head..]);
        if (body < 4 || body > candidate.Length - head) return false;
        plain = candidate.ToArray();
        return true;
    }
}
