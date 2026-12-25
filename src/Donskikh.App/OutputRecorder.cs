using Donskikh.Core;
using NAudio.Wave;
using NAudio.CoreAudioApi;

// Системная запись выхода (loopback) — простой проверенный класс NAudio; новый построитель тут не нужен.
#pragma warning disable CS0618

namespace Donskikh.App;

/// <summary>
/// Проверка без человека (облако на Windows): запись того, что реально уходит на звуковое устройство
/// (WASAPI loopback устройства по умолчанию), в WAV — потом сценарий проверяет склейку, щелчки и переходы.
/// Только Windows; на других системах — запись в журнал, что недоступно.
/// </summary>
public sealed class OutputRecorder : IDisposable
{
    private readonly WasapiCapture? _capture;
    private readonly MemoryStream _buffer = new();
    private readonly string _path = "";
    private readonly object _gate = new();

    public OutputRecorder(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            AppLog.Warn("Запись выхода: только в Windows");
            return;
        }
        try
        {
            _capture = new SteadyLoopbackCapture();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            _path = path;
            // В память, а не на диск: задержка диска облачной машины не должна терять записанные пакеты
            // (иначе проверка склейки видит «потерянные отсчёты», которых в звуке не было). Файл — при остановке.
            _capture.DataAvailable += (_, e) =>
            {
                // Поток записи — выше обычного: на занятой облачной машине он не опаздывает и не теряет пакеты.
                if (Thread.CurrentThread.Priority != ThreadPriority.Highest) Thread.CurrentThread.Priority = ThreadPriority.Highest;
                lock (_gate) _buffer.Write(e.Buffer, 0, e.BytesRecorded);
            };
            _capture.StartRecording();
            AppLog.Info($"Запись выхода: {_capture.WaveFormat} → {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            AppLog.Error("Запись выхода не началась", ex);
        }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _capture?.StopRecording(); } catch (Exception) { }
        if (_capture != null && _path.Length > 0)
        {
            try
            {
                lock (_gate)
                {
                    using var writer = new WaveFileWriter(_path, _capture.WaveFormat);
                    writer.Write(_buffer.GetBuffer(), 0, (int)_buffer.Length);
                }
            }
            catch (Exception ex) { AppLog.Error("Запись выхода не сохранена", ex); }
        }
        _capture?.Dispose();
    }
}

/// <summary>
/// Запись выхода с запасом буфера 1 с (у стандартной — 100 мс): если поток записи на миг задержится, пакет не
/// пропадёт. Облако 01.12: в записи изредка терялся ровно один пакет 10 мс посреди трека — проверка склейки
/// принимала это за сбой плеера.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class SteadyLoopbackCapture() : WasapiCapture(WasapiLoopbackCapture.GetDefaultLoopbackCaptureDevice(), false, 1000)
{
    protected override NAudio.CoreAudioApi.AudioClientStreamFlags GetAudioClientStreamFlags() =>
        NAudio.CoreAudioApi.AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}
