namespace Donskikh.Audio;

/// <summary>Источник для деки: чтение кадров, переход, признак конца и ошибка чтения.</summary>
public interface IDeckSource : IFrameReader, IDisposable
{
    int Channels { get; }
    int SampleRate { get; }
    long LengthFrames { get; }
    bool EndOfStream { get; }
    Exception? Error { get; }
    void Seek(long frame);
}

/// <summary>
/// Чтение без отдельного потока — для тестов, где дека «проигрывается» быстрее реального времени
/// и результат должен быть одинаковым на любом компьютере.
/// </summary>
public sealed class DirectSource(IFrameSource source) : IDeckSource
{
    private bool _eof;
    public int Channels => source.Channels;
    public int SampleRate => source.SampleRate;
    public long LengthFrames => source.LengthFrames;
    public bool EndOfStream => _eof;
    public Exception? Error { get; private set; }

    public int Read(Span<float> destination)
    {
        if (_eof) return 0;
        try
        {
            var n = source.Read(destination[..(destination.Length / Channels * Channels)]);
            if (n <= 0) _eof = true;
            return Math.Max(0, n);
        }
        catch (Exception ex)
        {
            Error = ex;
            _eof = true;
            return 0;
        }
    }

    public void Seek(long frame)
    {
        source.Seek(frame);
        _eof = false;
    }

    public void Dispose() => source.Dispose();
}

/// <summary>
/// Чтение файла заранее в отдельном потоке: звуковой поток только копирует готовые кадры из кольца
/// и никогда не ждёт диск или декодер. Переход (<see cref="Seek"/>) сбрасывает кольцо; пока новые
/// кадры не готовы, <see cref="Read"/> отдаёт 0 кадров, но <see cref="EndOfStream"/> остаётся false.
/// </summary>
public sealed class PrefetchSource : IDeckSource
{
    private readonly IFrameSource _source;
    private readonly float[] _ring;
    private readonly int _capacityFrames;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private int _readFrame;      // индекс кадра для чтения в кольце
    private int _countFrames;    // кадров в кольце
    private long _nextSourceFrame; // номер в файле кадра, который будет прочитан следующим
    private long? _pendingSeek;
    private int _generation;
    private bool _eof;
    private volatile bool _disposed;

    public PrefetchSource(IFrameSource source, double seconds = 2.0)
    {
        _source = source;
        Channels = source.Channels;
        SampleRate = source.SampleRate;
        LengthFrames = source.LengthFrames;
        _capacityFrames = Math.Max(4096, (int)(source.SampleRate * seconds));
        _ring = new float[_capacityFrames * Channels];
        _thread = new Thread(Run) { IsBackground = true, Name = "DONSKIKH prefetch", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public int Channels { get; }
    public int SampleRate { get; }
    public long LengthFrames { get; }

    /// <summary>Файл дочитан, и в кольце ничего не осталось.</summary>
    public bool EndOfStream { get { lock (_gate) return _eof && _countFrames == 0 && _pendingSeek == null; } }

    /// <summary>Номер в файле кадра, который вернёт следующий <see cref="Read"/>.</summary>
    public long ReadPositionFrames { get { lock (_gate) return _pendingSeek ?? _nextSourceFrame - _countFrames; } }

    /// <summary>Ошибка чтения в фоне (битый файл и т. п.).</summary>
    public Exception? Error { get; private set; }

    public int Read(Span<float> destination)
    {
        int frames;
        lock (_gate)
        {
            if (_disposed || _pendingSeek != null) return 0;
            frames = Math.Min(_countFrames, destination.Length / Channels);
            var first = Math.Min(frames, _capacityFrames - _readFrame);
            _ring.AsSpan(_readFrame * Channels, first * Channels).CopyTo(destination);
            if (frames > first)
                _ring.AsSpan(0, (frames - first) * Channels).CopyTo(destination[(first * Channels)..]);
            _readFrame = (_readFrame + frames) % _capacityFrames;
            _countFrames -= frames;
            if (frames > 0) _wake.Set();
        }
        return frames;
    }

    public void Seek(long frame)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pendingSeek = Math.Max(0, frame);
            _countFrames = 0;
            _readFrame = 0;
            _eof = false;
            _generation++;
            _wake.Set();
        }
    }

    private void Run()
    {
        try { ReadAhead(); }
        finally
        {
            // Медленное чтение может пережить Join. Декодер освобождает только читающий поток.
            try { _source.Dispose(); }
            catch (Exception ex) { Donskikh.Core.AppLog.Warn($"Декодер не закрылся: {ex.Message}"); }
            finally { _wake.Dispose(); }
        }
    }

    private void ReadAhead()
    {
        var chunk = new float[4096 * Channels];
        while (!_disposed)
        {
            long? seek;
            int generation, free;
            lock (_gate)
            {
                seek = _pendingSeek;
                generation = _generation;
                free = _capacityFrames - _countFrames;
            }
            try
            {
                if (seek is { } target)
                {
                    _source.Seek(target);
                    lock (_gate)
                    {
                        if (_generation == generation)
                        {
                            _pendingSeek = null;
                            _nextSourceFrame = target;
                        }
                    }
                    continue;
                }
                bool eof;
                lock (_gate) eof = _eof;
                if (eof || free < 1024) { _wake.WaitOne(50); continue; }

                var want = Math.Min(free, chunk.Length / Channels);
                var got = _source.Read(chunk.AsSpan(0, want * Channels));
                lock (_gate)
                {
                    if (_generation != generation) continue; // пока читали — был переход
                    if (got <= 0) { _eof = true; continue; }
                    var writeFrame = (_readFrame + _countFrames) % _capacityFrames;
                    var first = Math.Min(got, _capacityFrames - writeFrame);
                    chunk.AsSpan(0, first * Channels).CopyTo(_ring.AsSpan(writeFrame * Channels));
                    if (got > first)
                        chunk.AsSpan(first * Channels, (got - first) * Channels).CopyTo(_ring);
                    _countFrames += got;
                    _nextSourceFrame += got;
                }
            }
            catch (Exception ex)
            {
                if (_disposed) return;
                Error = ex;
                lock (_gate) { _eof = true; _pendingSeek = null; }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _wake.Set();
            _disposed = true;
        }
        _thread.Join(1000);
    }
}
