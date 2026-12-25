namespace Donskikh.Audio;

/// <summary>
/// Источник звука: кадры float, перемежающиеся по каналам (L R L R …), в своей частоте.
/// Не зависит от SoundFlow — деку и пересчёт частоты можно проверять на синтетическом сигнале.
/// </summary>
public interface IFrameSource : IDisposable
{
    int Channels { get; }
    int SampleRate { get; }

    /// <summary>Длина в кадрах; 0 — неизвестна.</summary>
    long LengthFrames { get; }

    /// <summary>
    /// Читает до <c>destination.Length / Channels</c> кадров. Возвращает число прочитанных кадров;
    /// 0 — конец файла.
    /// </summary>
    int Read(Span<float> destination);

    /// <summary>Переход к кадру (от начала файла).</summary>
    void Seek(long frame);

    /// <summary>Переход, который можно остановить: у форматов без точной перемотки он стоит чтения всего пропущенного.</summary>
    void Seek(long frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Seek(frame);
    }
}
