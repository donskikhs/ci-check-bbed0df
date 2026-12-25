using System.Buffers.Binary;

namespace Donskikh.Audio;

/// <summary>
/// Что внутри MP4, который не открылся декодером: дописан ли он (раздел <c>moov</c>) и какой кодек у звука
/// (<paramref name="Sound"/> — четыре буквы из описания дорожки; null — звуковой дорожки нет). Отчёт ad81d4: на файл без
/// понятной причины плеер говорил «повреждён».
/// </summary>
internal sealed record Mp4Contents(bool HasIndex, string? Sound)
{
    private const int MaxIndex = 64 << 20;

    /// <summary>null — это не MP4 или его не прочитать.</summary>
    public static Mp4Contents? Look(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Look(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static Mp4Contents? Look(Stream file)
    {
        var head = new byte[16];
        var first = true;
        for (long at = 0; at + 8 <= file.Length;)
        {
            file.Position = at;
            var n = file.ReadAtLeast(head, 16, throwOnEndOfStream: false);
            if (n < 8) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            var body = at + 8;
            if (size == 1 && n == 16) { size = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(8)); body = at + 16; }
            else if (size == 0) size = file.Length - at;
            var type = head.AsSpan(4, 4);
            if (first && !type.SequenceEqual("ftyp"u8)) return null;
            first = false;
            if (size < body - at || size > file.Length - at) return new(false, null); // раздел обрывается
            if (type.SequenceEqual("moov"u8))
            {
                if (size > MaxIndex) return null;
                var index = new byte[(int)(at + size - body)];
                file.Position = body;
                file.ReadExactly(index);
                return new(true, SoundIn(index));
            }
            at += size;
        }
        return first ? null : new(false, null);
    }

    /// <summary>Дорожка со звуком: <c>trak</c>, где обработчик — <c>soun</c>; кодек — первая запись её <c>stsd</c>.</summary>
    private static string? SoundIn(ReadOnlySpan<byte> index)
    {
        while (index.Length >= 8)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(index);
            if (size < 8 || size > index.Length) return null;
            var box = index[..(int)size];
            if (box.Slice(4, 4).SequenceEqual("trak"u8))
            {
                var handler = box.IndexOf("hdlr"u8);
                if (handler > 0 && handler + 16 <= box.Length && box.Slice(handler + 12, 4).SequenceEqual("soun"u8))
                {
                    var codec = box.IndexOf("stsd"u8);
                    return codec > 0 && codec + 20 <= box.Length ? System.Text.Encoding.ASCII.GetString(box.Slice(codec + 16, 4)) : "?";
                }
            }
            index = index[(int)size..];
        }
        return null;
    }
}
