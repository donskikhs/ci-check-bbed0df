using System.Buffers.Binary;
using System.Text;

namespace Donskikh.Audio.Tests;

/// <summary>Отчёт ad81d4: MP4 не открылся, а причина не была названа.</summary>
public class Mp4ContentsTests
{
    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] Track(string handler, string codec) => Box("trak", Box("mdia",
        Box("hdlr", new byte[8], Encoding.ASCII.GetBytes(handler), new byte[13]),
        Box("minf", Box("stbl", Box("stsd", new byte[8], Box(codec, new byte[20]))))));

    private static Mp4Contents? Look(params byte[][] boxes) => Mp4Contents.Look(new MemoryStream(boxes.SelectMany(b => b).ToArray()));

    private static readonly byte[] Head = Box("ftyp", "mp42\0\0\0\0"u8.ToArray());

    [Fact]
    public void ReasonIsFound()
    {
        Assert.Equal(new Mp4Contents(true, "ec-3"), Look(Head, Box("mdat", new byte[50]), Box("moov", Box("mvhd", new byte[20]), Track("vide", "avc1"), Track("soun", "ec-3"))));
        Assert.Equal(new Mp4Contents(true, null), Look(Head, Box("moov", Track("vide", "avc1"))));
        Assert.Equal(new Mp4Contents(false, null), Look(Head, Box("mdat", new byte[50])));
        Assert.Equal(new Mp4Contents(false, null), Look(Head, Box("mdat", new byte[50])[..30])); // оборван
        Assert.Equal(new Mp4Contents(false, null), Look(Head, [0, 0, 0, 1, .. "moov"u8, 0, 0, 0, 0, 0, 0, 0, 9, 0, 0])); // размер меньше заголовка
        Assert.Null(Look(Box("mdat", new byte[50])));
        Assert.Null(Look([1, 2, 3]));
        Assert.Null(Look());
        Assert.NotNull(Look(Head, Box("moov", Box("trak", "hdlr"u8.ToArray()))));
    }
}
