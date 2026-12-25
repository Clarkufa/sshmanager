using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace SshManager.Tests;

/// <summary>The RFB decoders against a small server in this process.</summary>
public class VncClientTests
{
    private const int Size = 20;

    private static byte[] U16(params int[] values) => values.SelectMany(value => new[] { (byte)(value >> 8), (byte)value }).ToArray();
    private static byte[] U32(int value) => U16(value >> 16 & 0xffff, value & 0xffff);
    private static byte[] Update(params byte[][] rectangles) => [0, 0, .. U16(rectangles.Length), .. rectangles.SelectMany(bytes => bytes)];
    private static byte[] Rectangle(int x, int y, int w, int h, int encoding, params byte[] data) => [.. U16(x, y, w, h), .. U32(encoding), .. data];
    private static byte[] Pixel(int colour) => [(byte)colour, (byte)(colour >> 8), (byte)(colour >> 16), 0];

    /// <summary>Connects a client, lets the server send <paramref name="messages"/> and fall silent, then checks.</summary>
    private static void Run(byte[] messages, Action<VncClient, ManualResetEventSlim> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var sent = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var server = Task.Run(() =>
        {
            using var connection = listener.AcceptTcpClient();
            var stream = connection.GetStream();
            void Skip(int count) => stream.ReadExactly(new byte[count]);
            stream.Write("RFB 003.008\n"u8);
            Skip(12);
            stream.Write([1, 1]); // one security type: None
            Skip(1);
            stream.Write(U32(0));
            Skip(1);
            stream.Write([.. U16(Size, Size), .. new byte[16], .. U32(0)]);
            stream.Write(messages);
            sent.Set();
            finish.Wait(TimeSpan.FromSeconds(20));
        });
        using var updated = new ManualResetEventSlim();
        using (var client = new VncClient())
        {
            client.Updated += _ => updated.Set();
            client.Start("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "");
            try
            {
                Assert.True(sent.Wait(TimeSpan.FromSeconds(10)), "the server did not get through the handshake");
                check(client, updated);
            }
            finally { finish.Set(); }
        }
        Assert.True(server.Wait(TimeSpan.FromSeconds(10)));
    }

    public static TheoryData<string, byte[]> Unfinished => new()
    {
        { "Raw", Update(Rectangle(0, 0, Size, Size, 0, 1, 2, 3, 0)) },
        { "CopyRect", Update(Rectangle(0, 0, 4, 4, 1, 0)) },
        { "Hextile", Update(Rectangle(0, 0, Size, Size, 5, 2, 9)) },
        { "ZRLE", Update(Rectangle(0, 0, Size, Size, 16, [.. U32(500), 0x78, 0x9c])) },
    };

    /// <summary>The window draws under Frame.Lock: a server that stops in the middle of an update must not hold it.</summary>
    [Theory]
    [MemberData(nameof(Unfinished))]
    public void AStalledUpdateDoesNotBlockDrawing(string encoding, byte[] update) => Run(update, (client, updated) =>
    {
        Thread.Sleep(300); // the client is inside the rectangle now
        Assert.True(Monitor.TryEnter(client.Frame.Lock, 1000), encoding + " holds the frame while it waits for the server");
        Monitor.Exit(client.Frame.Lock);
        Assert.False(updated.IsSet);
    });

    [Fact]
    public void EveryEncodingDrawsItsPixels()
    {
        byte[] tile; // ZRLE: one solid 4x4 tile of 0x0A0B0C
        using (var packed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write([1, 0x0c, 0x0b, 0x0a]);
                zlib.Flush();
                tile = packed.ToArray();
            }
        }
        var update = Update(
            Rectangle(0, 0, 2, 1, 0, [.. Pixel(0x112233), .. Pixel(0x445566)]),
            Rectangle(5, 6, 2, 1, 1, U16(0, 0)),
            // Background 0x010203, foreground 0x040506 and one 2x3 subrectangle at (1,2).
            Rectangle(8, 8, 8, 8, 5, [2 | 4 | 8, .. Pixel(0x010203), .. Pixel(0x040506), 1, 0x12, 0x12]),
            Rectangle(16, 0, 4, 4, 16, [.. U32(tile.Length), .. tile]));
        Run(update, (client, updated) =>
        {
            Assert.True(updated.Wait(TimeSpan.FromSeconds(10)), "no update");
            int At(int x, int y) => client.Frame.Pixels[y * Size + x];
            Assert.Equal((0x112233, 0x445566), (At(0, 0), At(1, 0)));
            Assert.Equal((0x112233, 0x445566), (At(5, 6), At(6, 6)));
            Assert.Equal((0x010203, 0x010203), (At(8, 8), At(15, 15)));
            Assert.Equal((0x040506, 0x040506, 0x010203), (At(9, 10), At(10, 12), At(11, 10)));
            Assert.Equal((0x0a0b0c, 0x0a0b0c, 0), (At(16, 0), At(19, 3), At(15, 0)));
        });
    }
}
