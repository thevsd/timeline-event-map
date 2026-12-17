using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SkiaSharp;

// The numbers come from the server's own appsettings.json, like LoginThrottleTests.
public class ImagesTests
{
    static readonly LimitsOptions O = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build()
        .GetSection("Limits").Get<LimitsOptions>() ?? throw new InvalidOperationException("No Limits in appsettings.json");

    [Fact]
    public void SettingsAreValid() => Assert.True(O.Valid);

    [Fact]
    public async Task ShrinksToOutputPixelsWebp()
    {
        var (webp, problem) = await Images.Normalize(Png(1200, 800), O, 1);
        Assert.Null(problem);
        using var codec = SKCodec.Create(new MemoryStream(webp!));
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        Assert.Equal(O.OutputPixels, codec.Info.Width);
        Assert.Equal(O.OutputPixels * 800 / 1200, codec.Info.Height);
    }

    [Fact]
    public async Task SmallImagesAreNotEnlarged()
    {
        var (webp, _) = await Images.Normalize(Png(100, 50), O, 1);
        using var codec = SKCodec.Create(new MemoryStream(webp!));
        Assert.Equal((100, 50), (codec.Info.Width, codec.Info.Height));
    }

    // A real decompression bomb: a small file whose header claims more pixels than MaxSourcePixels.
    [Fact]
    public async Task RefusesTooManyPixelsBeforeDecoding()
    {
        var side = (int)Math.Sqrt(O.MaxSourcePixels) + 1;
        var bomb = Png(side, side);
        Assert.True(bomb.Length < O.UploadBytes);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Status((await Images.Normalize(bomb, O, 1)).Problem));
    }

    [Fact]
    public async Task RefusesWhatIsNotAnImage() =>
        Assert.Equal(StatusCodes.Status415UnsupportedMediaType,
            Status((await Images.Normalize(new MemoryStream("hello"u8.ToArray()), O, 1)).Problem));

    [Fact]
    public async Task SaveRefusesEmbeddedPictures()
    {
        var (_, problem) = await Images.CheckLinks(Doc("data:image/webp;base64,AAAA"), "me", null!, O);
        Assert.Equal(StatusCodes.Status400BadRequest, Status(problem));
    }

    [Fact]
    public async Task SaveRefusesTooManyUploadedPictures()
    {
        var links = Enumerable.Range(0, O.PortraitsPerTimeline + 1).Select(_ => Images.UrlPrefix + Guid.NewGuid()).ToArray();
        var (_, problem) = await Images.CheckLinks(Doc(links), "me", null!, O);
        Assert.Equal(StatusCodes.Status400BadRequest, Status(problem));
    }

    // Web addresses and missing pictures need no database: nothing to look up.
    [Fact]
    public async Task SaveAcceptsWebAddresses()
    {
        var (ids, problem) = await Images.CheckLinks(Doc("https://example.com/a.png", null), "me", null!, O);
        Assert.Null(problem);
        Assert.Empty(ids);
    }

    static JsonObject Doc(params string?[] images) => new()
    {
        ["events"] = new JsonArray(),
        ["people"] = new JsonArray(images.Select((image, i) => (JsonNode)new JsonObject { ["name"] = $"p{i}", ["image"] = image }).ToArray()),
    };

    static int? Status(IResult? problem) => (problem as IStatusCodeHttpResult)?.StatusCode;

    // A grey PNG; one colour compresses to almost nothing, so even a huge one is a small file.
    static MemoryStream Png(int w, int h)
    {
        var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var row = new byte[w * 4 + 1];
            Array.Fill(row, (byte)0x80, 1, w * 4);
            for (var y = 0; y < h; y++) z.Write(row);
        }
        var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = 6;
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", raw.ToArray());
        Chunk(png, "IEND", []);
        png.Position = 0;
        return png;
    }

    static void Chunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(head, data.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(head, 4);
        s.Write(head);
        s.Write(data);
        var crc = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc([.. head[4..], .. data]));
        s.Write(crc);
    }

    // PNG chunk checksum (CRC-32, as in zlib).
    static uint Crc(byte[] bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFFu;
    }
}
