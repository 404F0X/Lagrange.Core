using System.Numerics;
using Lagrange.Proto.Primitives;

namespace Lagrange.Proto.Test;

[TestFixture]
public class ProtoReaderLongVarIntTest
{
    [TestCase("FFEAB89DFEBFBBF818", 1797197934613116287UL,
        "CD94F5949EEDC4DCF101", 17417974379326556749UL)]
    [TestCase("F88FCD93EC96BCF818", 1797200919057876984UL,
        "CAE4908EF49081ED5F", 6906837957496549962UL)]
    [TestCase("A7EDA0DDC9AFC0F818", 1797219360996603559UL,
        "EAC580E894F397FED401", 15347246742198297322UL)]
    public void MsgPushRandom_ConsumesNineByteValueAndFollowingField(
        string randomHex, ulong random, string sequenceHex, ulong sequence)
    {
        // Only the non-sensitive ContentHead fields 4 and 5 from the incident packets.
        byte[] data = [0x20, .. Convert.FromHexString(randomHex), 0x28, .. Convert.FromHexString(sequenceHex)];
        var reader = new ProtoReader(data);

        Assert.That(reader.DecodeVarInt<uint>(), Is.EqualTo(0x20u));
        Assert.That(reader.DecodeVarInt<uint>(), Is.EqualTo(unchecked((uint)random)));
        Assert.That(reader.DecodeVarInt<uint>(), Is.EqualTo(0x28u));
        Assert.That(reader.DecodeVarInt<ulong>(), Is.EqualTo(sequence));
        Assert.That(reader.IsCompleted, Is.True);
    }

    [TestCase("FFFFFFFFFFFFFFFFFF01", ulong.MaxValue)]
    [TestCase("80808080808080808001", 1UL << 63)]
    public void TenByteValue_TruncatesAndPreservesFollowingField(string hex, ulong value)
    {
        AssertLongValue<byte>(hex, value);
        AssertLongValue<ushort>(hex, value);
        AssertLongValue<uint>(hex, value);
        AssertLongValue<int>(hex, value);
    }

    private static void AssertLongValue<T>(string hex, ulong value) where T : unmanaged, INumber<T>
    {
        byte[] encoded = Convert.FromHexString(hex);
        // Keep at least 16 bytes available so the public entry point takes the fast path.
        byte[] data = [.. encoded, 0x28, 0x96, 0x01, 0x30, 0x01, 0x38, 0x01];
        var reader = new ProtoReader(data);

        Assert.That(reader.DecodeVarInt<T>(), Is.EqualTo(T.CreateTruncating(value)));
        Assert.That(reader.DecodeVarInt<uint>(), Is.EqualTo(0x28u));
        Assert.That(reader.DecodeVarInt<uint>(), Is.EqualTo(150u));
        Assert.That(reader.CreateSpan(4).ToArray(), Is.EqualTo(new byte[] { 0x30, 0x01, 0x38, 0x01 }));
        Assert.That(reader.IsCompleted, Is.True);
    }

    [TestCase(8)]
    [TestCase(9)]
    public void TruncatedLongValue_PreservesUInt32SlowPathExceptionBoundary(int length)
    {
        byte[] data = Enumerable.Repeat((byte)0x80, length).ToArray();
        var reader = new ProtoReader(data);

        try
        {
            reader.DecodeVarInt<uint>();
            Assert.Fail("A truncated varint must retain the existing slow-path exception.");
        }
        catch (InvalidDataException)
        {
        }

        // The existing uint slow path rejects at five bytes; the tail is not consumed.
        Assert.That(reader.CreateSpan(length - 5).ToArray(), Is.EqualTo(data[5..]));
        Assert.That(reader.IsCompleted, Is.True);
    }
}
