using System.Text;

namespace Donskikh.Audio;

/// <summary>Огибающая трека: уровни 0…1 (RMS по отрезкам, нормированы по пику) — как <c>Waveform</c> на Mac.</summary>
public sealed record Waveform(float[] Levels)
{
    public const int DefaultResolution = 1000;
    public bool IsEmpty => Levels.Length == 0;

    /// <summary>Сжать или растянуть до <paramref name="count"/> столбиков (пик в каждом отрезке).</summary>
    public float[] Resampled(int count)
    {
        if (count <= 0 || Levels.Length == 0) return [];
        if (Levels.Length == count) return Levels;
        var result = new float[count];
        var step = (double)Levels.Length / count;
        for (var i = 0; i < count; i++)
        {
            var start = Math.Min((int)(i * step), Levels.Length - 1);
            var end = Math.Max(start + 1, Math.Min(Levels.Length, (int)((i + 1) * step)));
            var peak = 0f;
            for (var j = start; j < end; j++) if (Levels[j] > peak) peak = Levels[j];
            result[i] = peak;
        }
        return result;
    }
}

/// <summary>Расчёт волны — перенос <c>WaveformAnalyzer.swift</c>: RMS по всем каналам в каждом отрезке.</summary>
public static class WaveformAnalyzer
{
    public sealed class TruncatedFileException(string message) : IOException(message);

    public static Waveform Analyze(string path, int resolution = Waveform.DefaultResolution, CancellationToken ct = default,
        double? start = null, double? end = null)
    {
        using var source = AudioDecoding.Open(path, start, end, ct);
        return Analyze(source, resolution, ct);
    }

    public static Waveform Analyze(IFrameSource source, int resolution = Waveform.DefaultResolution, CancellationToken ct = default)
    {
        var channels = source.Channels;
        var total = source.LengthFrames;
        if (total <= 0 || resolution <= 0 || channels <= 0) return new Waveform([]);
        var bins = (int)Math.Min(resolution, total);
        var framesPerBin = (double)total / bins;
        var sums = new double[bins];
        var counts = new long[bins];
        var buffer = new float[65536 * channels];
        long offset = 0;
        while (offset < total)
        {
            ct.ThrowIfCancellationRequested();
            var n = source.Read(buffer);
            if (n <= 0) break;
            for (var i = 0; i < n && offset + i < total; i++)
            {
                var bin = Math.Min(bins - 1, (int)((offset + i) / framesPerBin));
                double sq = 0;
                var s = i * channels;
                for (var c = 0; c < channels; c++) sq += buffer[s + c] * buffer[s + c];
                sums[bin] += sq;
                counts[bin] += channels;
            }
            offset += n;
        }
        var missing = total - offset;
        if (missing > Math.Max(source.SampleRate, total / 100))
            throw new TruncatedFileException($"Прочитано {offset} из {total} кадров — файл оборван");

        var levels = new float[bins];
        for (var i = 0; i < bins; i++)
            if (counts[i] > 0) levels[i] = (float)Math.Sqrt(sums[i] / counts[i]);
        var peak = levels.Max();
        if (peak > 0) for (var i = 0; i < bins; i++) levels[i] /= peak;
        return new Waveform(levels);
    }
}

/// <summary>
/// Кэш волн на диске и в памяти (как <c>WaveformCache</c> на Mac): ключ — путь, размер, дата изменения
/// и версия алгоритма; изменённый файл получает новую волну.
/// </summary>
public sealed class WaveformCache(string? directory, int memoryLimit = 64)
{
    private const int FormatVersion = 3;
    private readonly object _gate = new();
    private readonly Dictionary<string, Waveform> _memory = [];
    private readonly LinkedList<string> _order = [];

    public Waveform Get(string path, int resolution = Waveform.DefaultResolution, CancellationToken ct = default,
        double? start = null, double? end = null)
    {
        var key = Key(path, resolution, start, end);
        lock (_gate)
            if (_memory.TryGetValue(key, out var hit)) return hit;
        var waveform = ReadDisk(key) ?? WriteDisk(key, WaveformAnalyzer.Analyze(path, resolution, ct, start, end));
        lock (_gate)
        {
            if (_memory.TryAdd(key, waveform))
            {
                _order.AddLast(key);
                while (_order.Count > memoryLimit) { _memory.Remove(_order.First!.Value); _order.RemoveFirst(); }
            }
        }
        return waveform;
    }

    public bool IsCached(string path, int resolution = Waveform.DefaultResolution, double? start = null, double? end = null)
    {
        var key = Key(path, resolution, start, end);
        lock (_gate) if (_memory.ContainsKey(key)) return true;
        return directory != null && File.Exists(System.IO.Path.Combine(directory, key + ".wf"));
    }

    /// <summary>Ключ кэша; у трека CUE — своя волна для своего отрезка (как на Mac).</summary>
    public static string Key(string path, int resolution, double? start = null, double? end = null)
    {
        var info = new FileInfo(path);
        var modified = info.Exists ? new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0 : 0;
        var text = FormattableString.Invariant($"{FormatVersion}|{resolution}|{System.IO.Path.GetFullPath(path)}|{(info.Exists ? info.Length : 0)}|{modified}");
        if (start != null || end != null) text += FormattableString.Invariant($"|segment{start ?? 0}-{(end is { } e ? e.ToString(System.Globalization.CultureInfo.InvariantCulture) : "end")}");
        return Fnv1a64(text);
    }

    private Waveform? ReadDisk(string key)
    {
        if (directory == null) return null;
        var file = System.IO.Path.Combine(directory, key + ".wf");
        try
        {
            if (!File.Exists(file)) return null;
            var bytes = File.ReadAllBytes(file);
            // Дата файла — «когда волна нужна была в последний раз» (для чистки старых; дата доступа в Windows не ведётся).
            // Отметка — отдельно: не вышло (файл только для чтения, занят) — волна всё равно прочитана (аудит 08.12).
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(1)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (bytes.Length % 4 != 0) return null;
            var levels = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, levels, 0, bytes.Length);
            return new Waveform(levels);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private Waveform WriteDisk(string key, Waveform waveform)
    {
        if (directory == null || waveform.IsEmpty) return waveform;
        try
        {
            Directory.CreateDirectory(directory);
            var bytes = new byte[waveform.Levels.Length * 4];
            Buffer.BlockCopy(waveform.Levels, 0, bytes, 0, bytes.Length);
            var temp = System.IO.Path.Combine(directory, key + ".tmp");
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, System.IO.Path.Combine(directory, key + ".wf"), overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return waveform;
    }

    /// <summary>
    /// Чистка кэша на диске (Mac 1.1.15, «место на диске»): волны, не нужные <paramref name="maxAge"/>, удаляются, а если
    /// всё равно больше <paramref name="maxBytes"/> — самые давние. Возвращает число удалённых.
    /// </summary>
    public static int Trim(string directory, long maxBytes = 200L * 1024 * 1024, TimeSpan? maxAge = null, DateTime? now = null)
    {
        if (!Directory.Exists(directory)) return 0;
        var age = maxAge ?? TimeSpan.FromDays(120);
        var current = now ?? DateTime.UtcNow;
        var files = new DirectoryInfo(directory).EnumerateFiles("*.wf").OrderBy(f => f.LastWriteTimeUtc).ToList();
        var total = files.Sum(f => f.Length);
        var removed = 0;
        foreach (var f in files)
        {
            if (current - f.LastWriteTimeUtc <= age && total <= maxBytes) break;
            try { var length = f.Length; f.Delete(); total -= length; removed++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var temp in new DirectoryInfo(directory).EnumerateFiles("*.tmp").Where(f => current - f.LastWriteTimeUtc > TimeSpan.FromDays(1)))
            try { temp.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return removed;
    }

    private static string Fnv1a64(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(text)) { hash ^= b; hash *= 1099511628211UL; }
        return hash.ToString("x16");
    }
}
