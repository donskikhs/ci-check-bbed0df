using System.Xml;

namespace Donskikh.Core.DJ;

/// <summary>Предел разбора превышен — отдельно от «файл испорчен».</summary>
internal sealed class XmlLimitException() : XmlException("Превышен предел глубины или числа записей");

/// <summary>
/// Пределы чтения библиотек DJ-программ. С запасом на порядок против самых больших настоящих (170 тыс. треков):
/// останавливают только испорченный или подставной файл, иначе он съел бы память, а глубокая вложенность уронила бы
/// процесс (переполнение стека не перехватывается).
/// </summary>
internal sealed record XmlLimits(int Depth = 256, long Elements = 100_000_000, int Playlists = 100_000, int Entries = 5_000_000)
{
    public static readonly XmlLimits Default = new();

    /// <summary>XmlDocument держит в памяти каждый узел — предел ниже, чем у чтения потоком.</summary>
    public static readonly XmlLimits Document = new(Elements: 30_000_000);

    private const int CancelEvery = 0xFFF;

    /// <summary>Проверка на каждом элементе.</summary>
    public void Check(int depth, ref long elements, CancellationToken ct)
    {
        if (depth > Depth || ++elements > Elements) throw new XmlLimitException();
        if ((elements & CancelEvery) == 0) ct.ThrowIfCancellationRequested();
    }
}

/// <summary>Файлы rekordbox, iTunes и VirtualDJ — в <see cref="XmlDocument"/>, с пределами, отменой и без DTD.</summary>
internal static class LimitedXml
{
    public static XmlDocument Parse(string xml, CancellationToken ct, XmlLimits? limits = null) =>
        Load(new Reader(new StringReader(xml), limits ?? XmlLimits.Document, ct));

    public static XmlDocument Load(string file, CancellationToken ct)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Load(new Reader(stream, XmlLimits.Document, ct));
    }

    private static XmlDocument Load(Reader reader)
    {
        using (reader)
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.Load(reader);
            return doc;
        }
    }

    private sealed class Reader : XmlTextReader
    {
        private readonly XmlLimits _limits;
        private readonly CancellationToken _ct;
        private long _elements;

        public Reader(TextReader text, XmlLimits limits, CancellationToken ct) : base(text) => (_limits, _ct) = Setup(limits, ct);
        public Reader(Stream stream, XmlLimits limits, CancellationToken ct) : base(stream) => (_limits, _ct) = Setup(limits, ct);

        private (XmlLimits, CancellationToken) Setup(XmlLimits limits, CancellationToken ct)
        {
            XmlResolver = null;
            DtdProcessing = DtdProcessing.Ignore; // у iTunes Library.xml есть DOCTYPE — он не нужен, но и не ошибка
            return (limits, ct);
        }

        public override bool Read()
        {
            var more = base.Read();
            if (more && NodeType == XmlNodeType.Element) _limits.Check(Depth, ref _elements, _ct);
            return more;
        }
    }
}
