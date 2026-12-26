using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Donskikh.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// WasapiOut — простой проверенный класс NAudio; новый построитель тут не нужен.
#pragma warning disable CS0618

namespace Donskikh.Audio;

/// <summary>
/// Запасной путь в звуковую карту Windows, когда miniaudio её не открыла (отчёт 5241f0: «Line 3/4 (M-Audio AIR 192|8)» —
/// FormatNotSupported). Общий режим WASAPI с пересчётом формата самой Windows. Звук тот же — 48 кГц, стерео в свою пару.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiFallback : AudioOutput.IFallbackOutput
{
    /// <summary>Тот же запас, что у обычного пути: курсор и метки считают место звука по нему.</summary>
    public const int LatencyMs = (int)(AudioOutput.PeriodMs * AudioOutput.PeriodCount);
    private readonly MMDevice _device;
    private readonly WasapiOut _out;

    private WasapiFallback(MMDevice device, WasapiOut player) 
    {
        _device = device;
        _out = player;
        // Карту отключили или сменили её формат: поток заканчивается сам — сторож откроет вывод заново.
        player.PlaybackStopped += (_, e) =>
        {
            _alive = false;
            if (e.Exception != null) AppLog.Warn($"Звук: запасной путь оборвался: {e.Exception.Message}");
        };
    }

    private volatile bool _alive = true;
    public bool IsAlive => _alive;

    /// <summary>Открыть и запустить; причина неудачи каждого шага — в журнал (по отчёту видно, что ответила карта).</summary>
    public static WasapiFallback Start(string? name, int channels, Action<Span<float>, int> render)
    {
        using var list = new MMDeviceEnumerator();
        var device = name == null ? list.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : Find(list, name);
        try
        {
            AppLog.Info($"Звук: формат «{device.FriendlyName}» в Windows — {Describe(() => { using var c = device.CreateAudioClient(); return c.MixFormat.ToString(); })}");
            var player = new WasapiOut(device, AudioClientShareMode.Shared, false, LatencyMs);
            try
            {
                player.Init(new Feed(channels, render));
                var output = new WasapiFallback(device, player);
                player.Play();
                return output;
            }
            catch { player.Dispose(); throw; }
        }
        catch { device.Dispose(); throw; }
    }

    private static MMDevice Find(MMDeviceEnumerator list, string name)
    {
        MMDevice? found = null;
        foreach (var d in list.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            if (found == null && d.FriendlyName == name) found = d; else d.Dispose();
        return found ?? throw new InvalidOperationException($"Windows не нашла устройство «{name}»");
    }

    private static string Describe(Func<string> read)
    {
        try { return read(); }
        catch (Exception ex) { return $"не прочитан: {ex.Message} (0x{ex.HResult:X8})"; }
    }

    public void Dispose()
    {
        try { _out.Stop(); } catch (Exception) { /* карту уже отключили */ }
        _out.Dispose();
        _device.Dispose();
    }

    private sealed class Feed(int channels, Action<Span<float>, int> render) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(AudioOutput.SampleRate, channels);

        public int Read(Span<byte> buffer)
        {
            var whole = buffer.Length - buffer.Length % (4 * channels);
            render(MemoryMarshal.Cast<byte, float>(buffer[..whole]), channels);
            return whole;
        }
    }
}
