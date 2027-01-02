using System.Reflection;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Structs;

namespace Donskikh.Audio;

/// <summary>
/// Декодер MP3 без таблицы перемотки. Фабрика SoundFlow всегда просит 100 точек, и ради них библиотека при каждом открытии
/// дважды читает файл целиком (3 ч — 540 МБ чтения), а мы ими не пользуемся: место в MP3 ищет <see cref="Mp3Seeker"/>.
/// Число точек — параметр закрытого класса, отсюда отражение; другая версия библиотеки — открывается как раньше.
/// </summary>
internal static class Mp3Decoder
{
    private static readonly MiniAudioCodecFactory Factory = new();
    private static readonly ConstructorInfo? Constructor = typeof(MiniAudioCodecFactory).Assembly
        .GetType("SoundFlow.Backends.MiniAudio.MiniAudioDecoder")?
        .GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(Stream), typeof(SampleFormat), typeof(int), typeof(int), typeof(uint)]);

    /// <summary>Параметр найден (проверка при смене версии SoundFlow).</summary>
    internal static bool SkipsSeekTable => Constructor != null;

    public static ISoundDecoder? Create(Stream stream, int channels, int rate) =>
        Constructor != null
            ? (ISoundDecoder)Constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, [stream, SampleFormat.F32, channels, rate, 0u], null)
            : Factory.CreateDecoder(stream, "mp3", new AudioFormat { Format = SampleFormat.F32, Channels = channels, SampleRate = rate });
}
