using System.Security.Cryptography;
using Xunit;
using ZAN;
using ZAN.Protocol;

namespace Zan.Tests;

public class ProtocolTests
{
    [Fact]
    public void ValuesComeBackTheSame()
    {
        byte[] data = new ZanWriter(1).Byte(7).Bool(true).Short(-5).UInt(4000000000).Long(long.MinValue).Float(1.5f).Double(-2.25).Packed(300).Packed(uint.MaxValue).String("héé").String(null).String("").Bytes([1, 2]).ToArray();
        var r = new ZanReader(data);
        Assert.Equal(7, r.Byte()); Assert.True(r.Bool()); Assert.Equal(-5, r.Short()); Assert.Equal(4000000000, r.UInt()); Assert.Equal(long.MinValue, r.Long());
        Assert.Equal(1.5f, r.Float()); Assert.Equal(-2.25, r.Double()); Assert.Equal(300u, r.Packed()); Assert.Equal(uint.MaxValue, r.Packed());
        Assert.Equal("héé", r.String()); Assert.Null(r.String()); Assert.Equal("", r.String()); Assert.Equal([1, 2], r.Bytes()); Assert.Equal(0, r.Remaining);
        Assert.Throws<InvalidDataException>(() => r.Byte());
        Assert.Throws<InvalidDataException>(() => new ZanReader([200, 200, 200, 200, 15, 1]).Bytes());
    }

    private static (SecureChannel client, SecureChannel server) Pair()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        return (new SecureChannel(5, key, false), new SecureChannel(5, key, true));
    }

    [Fact]
    public void NumbersOver32BitsAreRefused()
    {
        Assert.Equal(uint.MaxValue, new ZanReader([0xFF, 0xFF, 0xFF, 0xFF, 0x0F]).Packed());
        Assert.Throws<InvalidDataException>(() => new ZanReader([0xFF, 0xFF, 0xFF, 0xFF, 0x1F]).Packed());
        Assert.Throws<InvalidDataException>(() => new ZanReader([0x80, 0x80, 0x80, 0x80, 0x80, 0x01]).Packed());
    }

    [Fact]
    public void EncryptionWorksBothWaysAndRefusesChangesAndCopies()
    {
        var (client, server) = Pair();
        foreach (int size in new[] { 1, 15, 16, 17, 1000 })
            foreach (var (from, to) in new[] { (client, server), (server, client) })
            {
                byte[] data = RandomNumberGenerator.GetBytes(size), packet = new byte[2000], output = new byte[2000];
                int length = from.Seal(data, 0, size, packet);
                Assert.Equal(size + SecureChannel.Overhead, length);
                byte[] changed = (byte[])packet.Clone();
                changed[length / 2] ^= 1;
                Assert.Equal(-1, to.Open(changed, length, output));
                Assert.Equal(-1, from.Open(packet, length, output)); // sent back to where it came from
                Assert.Equal(size, to.Open(packet, length, output));
                Assert.Equal(data, output[..size]);
                Assert.Equal(-1, to.Open(packet, length, output)); // a copy
            }
    }

    [Fact]
    public void PacketsMayArriveOutOfOrderButNotTwiceOrTooLate()
    {
        var (client, server) = Pair();
        var packets = Enumerable.Range(0, 3000).Select(_ => { var p = new byte[64]; client.Seal([1], 0, 1, p); return p; }).ToArray();
        var output = new byte[64];
        int Open(int i) => server.Open(packets[i], 33, output);
        Assert.Equal(1, Open(500)); Assert.Equal(1, Open(10)); Assert.Equal(-1, Open(10)); Assert.Equal(1, Open(499));
        Assert.Equal(1, Open(2999)); Assert.Equal(-1, Open(500)); Assert.Equal(-1, Open(600)); Assert.Equal(1, Open(2500)); Assert.Equal(-1, Open(2500));
    }

    [Fact]
    public void LanesResendOnlyWhatIsMissing()
    {
        LaneSet a = new(), b = new();
        a.Pack(1, [1]); a.Pack(1, [2]); a.Pack(2, [3]);
        Assert.True(b.Accept(1, 1)); Assert.False(b.Accept(1, 1)); Assert.False(b.Accept(1, 3)); Assert.False(b.Accept(99, 1));
        var w = new ZanWriter();
        b.WriteReceived(w);
        a.ReadConfirmed(new ZanReader(w.ToArray()));
        Assert.Equal(2, a.Unconfirmed().Count);
    }
}
