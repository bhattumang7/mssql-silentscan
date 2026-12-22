using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ByteStringHashTests
{
    [Theory]
    [InlineData(new byte[] { 0x61, 0x62, 0x63 }, 3, 0x4225adf3)]
    [InlineData(new byte[] { }, 0, 0x3039)]
    [InlineData(new byte[] { 0x61, 0x00, 0x62, 0x00 }, 4, 0x08d1ef58)]
    public void HashesTheGivenBytes(byte[] bytes, int length, int expected) => Assert.Equal(expected, ByteStringHash.Of(bytes, length));

    [Fact]
    public void MissingBytesAndNonPositiveLengthsHashTheLengthOnly()
    {
        Assert.Equal(Reference([], 3), ByteStringHash.Of(null, 3));
        Assert.Equal(Reference([], -1), ByteStringHash.Of([0x61], -1));
        Assert.Equal(Reference([], 0), ByteStringHash.Of(null, 0));
    }

    [Fact]
    public void BytesAreSignExtendedAndTheShiftWrapsAtTwentyFour()
    {
        byte[] bytes = [0x80, 0xff, 0x01, 0x7f, 0x90, 0x02, 0x03];
        Assert.Equal(Reference([-128, -1 << 5, 1 << 10, 127 << 15, -112 << 20, 2 << 1, 3 << 6], 7), ByteStringHash.Of(bytes, 7));
    }

    [Fact]
    public void ALengthBeyondTheBytesIsRefused() => Assert.Throws<ArgumentOutOfRangeException>(() => ByteStringHash.Of([0x61], 2));

    private static int Reference(int[] terms, int length)
    {
        unchecked
        {
            var hash = (uint)(length * 0x238f13af);
            foreach (var term in terms)
            {
                hash += (uint)term;
            }

            return (int)((0x3039u - (hash * 0x3e39b195u)) & 0x7fffffffu);
        }
    }
}
