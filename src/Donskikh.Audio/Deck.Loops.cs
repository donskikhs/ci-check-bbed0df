namespace Donskikh.Audio;

/// <summary>
/// Петли и мгновенные переходы к меткам — точно до кадра и без повторного чтения файла (как <c>engageLoop</c>/
/// <c>jumpSeamlessly</c> на Mac, но без ожидания декодера):
/// <list type="bullet">
/// <item>дека помнит последние 30 с сыгранного звука (<see cref="Record"/>): петля назад и переход к метке в этих
/// пределах берутся из памяти;</item>
/// <item>первый проход петли записывается сам — к концу петли её звук уже весь в памяти, дальше она крутится из
/// буфера, а файл стоит на конце петли; выход из петли — с конца текущего круга, без шва;</item>
/// <item>звук, которого нет в памяти (метка далеко), подаёт вызывающий (<see cref="JumpTo"/>, <see cref="SetLoop"/>).</item>
/// </list>
/// Номера кадров «на входе фильтра» (виртуальные) растут всегда; места в файле при прыжках пересчитываются по
/// отметкам (<see cref="RealFrame"/>).
/// </summary>
public sealed partial class Deck
{
    private const double HistorySeconds = 30;

    private sealed class LoopBuffer(long start, long end, int channels)
    {
        public long Start { get; } = start;
        public long End { get; } = end;
        public int Length => (int)(End - Start);
        public float[] Buffer { get; } = new float[(end - start) * channels];
        public int Filled;
        public bool Released;
    }

    private LoopBuffer? _loop;
    private int _loopPos = -1;   // ≥ 0 — звук идёт из буфера петли с этого кадра
    private float[]? _jump;
    private long _jumpStart;
    private int _jumpPos;
    private readonly List<(double Virtual, long Real)> _marks = [];
    /// <summary>Запланированный плавный прыжок (Beat Jump): в месте <c>Switch</c> файла звук продолжается с <c>Target</c>.</summary>
    private sealed record Splice(long Switch, long Target, float[] Material, int Offset, int Fade);
    private Splice? _splice;
    private float[] _spliceOld = [];
    /// <summary>Склейка прыжка — 12 мс по равномощной кривой (как <c>BeatJumpSplice</c> на Mac).</summary>
    public const double SpliceFadeSeconds = 0.012;
    private float[] _history = [];
    private long _historyEnd = -1;  // место в файле сразу после последнего запомненного кадра
    private int _historyCount;      // запомнено кадров подряд

    /// <summary>Идущая петля (секунды трека) или null.</summary>
    public (double Start, double End)? LoopRange
    {
        get
        {
            lock (_gate)
                return _loop is { Released: false } l && _cur != null ? (l.Start / _cur.Rate, l.End / _cur.Rate) : null;
        }
    }

    /// <summary>Место в файле (кадры) для номера кадра на входе фильтра.</summary>
    private double RealFrame(double virtualFrame)
    {
        for (var i = _marks.Count - 1; i >= 0; i--)
            if (virtualFrame >= _marks[i].Virtual) return _marks[i].Real + (virtualFrame - _marks[i].Virtual);
        return virtualFrame - _trackOrigin;
    }

    private void AddMark(long realFrame)
    {
        _marks.Add((_nextFrameNumber, realFrame));
        if (_marks.Count > 16) _marks.RemoveAt(0);
    }

    private void ResetLoopState()
    {
        _loop = null;
        _loopPos = -1;
        _jump = null;
        _splice = null;
        _marks.Clear();
        _historyCount = 0;
        _historyEnd = -1;
    }

    /// <summary>Запомнить поданные кадры (начиная с места <paramref name="realStart"/>), если они идут подряд.</summary>
    private void Record(ReadOnlySpan<float> frames, double realStart)
    {
        if (_cur == null) return;
        var ch = _cur.Channels;
        var capacity = (int)(HistorySeconds * _cur.Rate);
        if (_history.Length != capacity * ch) { _history = new float[capacity * ch]; _historyCount = 0; }
        var start = (long)Math.Round(realStart);
        if (start != _historyEnd) _historyCount = 0;
        var n = frames.Length / ch;
        for (var i = 0; i < n; i++)
        {
            var slot = (int)((start + i) % capacity) * ch;
            frames.Slice(i * ch, ch).CopyTo(_history.AsSpan(slot, ch));
        }
        _historyEnd = start + n;
        _historyCount = Math.Min(capacity, _historyCount + n);
    }

    /// <summary>Скопировать звук [from, to) из памяти (буфер петли или история); false — его там нет целиком.</summary>
    private bool Known(long from, long to, Span<float> destination)
    {
        if (_cur == null || to < from) return false;
        var ch = _cur.Channels;
        if (_loop is { } l && from >= l.Start && to <= l.Start + l.Filled)
        {
            l.Buffer.AsSpan((int)(from - l.Start) * ch, (int)(to - from) * ch).CopyTo(destination);
            return true;
        }
        if (_historyCount > 0 && from >= _historyEnd - _historyCount && to <= _historyEnd)
        {
            var capacity = _history.Length / ch;
            for (var f = from; f < to; f++)
                _history.AsSpan((int)(f % capacity) * ch, ch).CopyTo(destination.Slice((int)(f - from) * ch, ch));
            return true;
        }
        return false;
    }

    /// <summary>Чтение при петле или переходе; −1 — читать как обычно.</summary>
    private int ReadLooped(Span<float> destination)
    {
        if (_cur == null) return -1;
        var ch = _cur.Channels;
        var want = destination.Length / ch;
        if (_splice is { } splice && _jump == null && _loop == null)
        {
            var at = (long)Math.Round(RealFrame(_nextFrameNumber));
            if (at < splice.Switch)
            {
                // До точки подмены — обычное чтение, но не дальше неё.
                var upTo = (int)Math.Min(want, splice.Switch - at);
                var read = _cur.Source.Read(destination[..(upTo * ch)]);
                if (read > 0) { Record(destination[..(read * ch)], at); _nextFrameNumber += read; return read; }
                // Пусто: файл кончился — прыжка нет; просто данные ещё не подоспели — прыжок ждёт (аудит 01.12).
                if (_cur.Source.EndOfStream) _splice = null;
                return 0;
            }
            _splice = null;
            if (at == splice.Switch) PerformSplice(splice, ch);
            if (_jump != null) return ReadLooped(destination);
        }
        if (_jump != null)
        {
            var k = Math.Min(want, _jump.Length / ch - _jumpPos);
            _jump.AsSpan(_jumpPos * ch, k * ch).CopyTo(destination);
            Record(destination[..(k * ch)], _jumpStart + _jumpPos);
            _jumpPos += k;
            _nextFrameNumber += k;
            if (_jumpPos * ch >= _jump.Length) _jump = null;
            return k;
        }
        if (_loop is not { } l) return -1;
        if (_loopPos >= 0)
        {
            var k = Math.Min(want, l.Filled - _loopPos);
            l.Buffer.AsSpan(_loopPos * ch, k * ch).CopyTo(destination);
            _loopPos += k;
            _nextFrameNumber += k;
            if (_loopPos >= l.Length) Wrap(l);
            else if (_loopPos >= l.Filled) _loopPos = -1; // дальше — из файла (он стоит на месте Start + Filled)
            return k;
        }
        var real = (long)Math.Round(RealFrame(_nextFrameNumber));
        if (real >= l.End)
        {
            Wrap(l);
            return _loop == null ? -1 : ReadLooped(destination);
        }
        var limit = (int)Math.Min(want, l.End - real);
        var n = _cur.Source.Read(destination[..(limit * ch)]);
        if (n > 0)
        {
            // Первый проход: звук петли записывается в её буфер.
            if (real - l.Start == l.Filled)
            {
                destination[..(n * ch)].CopyTo(l.Buffer.AsSpan(l.Filled * ch));
                l.Filled += n;
            }
            Record(destination[..(n * ch)], real);
            _nextFrameNumber += n;
        }
        return n;
    }

    /// <summary>Конец круга: снова с начала петли; петля отпущена или не записана целиком — дальше по файлу.</summary>
    private void Wrap(LoopBuffer l)
    {
        if (l.Released || l.Filled < l.Length)
        {
            _loop = null;
            _loopPos = -1;
            return;
        }
        AddMark(l.Start);
        _loopPos = 0;
        _historyCount = 0;
    }

    /// <summary>
    /// Включить петлю [<paramref name="start"/>, <paramref name="end"/>) секунд из звука, который уже в памяти
    /// (сыгранное за последние 30 с или текущая петля). false — звука нет: нужен <see cref="SetLoop"/> с буфером.
    /// Если сейчас место вне петли — звук сразу переходит в неё (с той же долей такта, если петля позади).
    /// </summary>
    public bool TrySetLoop(double start, double end) => SetLoopCore(start, end, null, null);

    /// <summary>Включить петлю с готовым звуком <paramref name="buffer"/> (кадры [start, end) файла, каналы трека).</summary>
    public bool SetLoop(double start, double end, float[] buffer, object? track = null) => SetLoopCore(start, end, buffer, track);

    private bool SetLoopCore(double startSeconds, double endSeconds, float[]? provided, object? track = null)
    {
        lock (_gate)
        {
            if (_cur == null || _feeding != _cur || _pendingOrigin != null || _pendingSeekFrame != null) return false;
            if (track != null && !ReferenceEquals(track, _cur)) return false; // звук петли читали для другого трека
            var ch = _cur.Channels;
            var start = (long)Math.Round(startSeconds * _cur.Rate);
            var end = (long)Math.Round(endSeconds * _cur.Rate);
            if (_cur.Source.LengthFrames > 0) end = Math.Min(end, _cur.Source.LengthFrames);
            if (end - start < 1 || start < 0) return false;
            var loop = new LoopBuffer(start, end, ch);
            var real = (long)Math.Round(RealFrame(_nextFrameNumber));
            var servingBuffer = _loopPos >= 0 && _loop != null;
            // Где сейчас стоит файл: при игре из буфера петли — на конце записанного; иначе — на месте подачи.
            var sourceAt = servingBuffer ? _loop!.Start + _loop.Filled : real;
            if (provided != null)
            {
                provided.AsSpan(0, Math.Min(provided.Length, loop.Buffer.Length)).CopyTo(loop.Buffer);
                loop.Filled = Math.Min(provided.Length / ch, loop.Length);
            }
            else
            {
                // Сколько звука петли уже известно: с её начала до места подачи (или до конца, если всё в памяти).
                var knownTo = Math.Min(end, Math.Max(real, servingBuffer ? _loop!.Start + _loop.Filled : real));
                if (knownTo > start && !Known(start, knownTo, loop.Buffer)) return false;
                loop.Filled = (int)Math.Max(0, knownTo - start);
            }
            var inside = real >= start && real < end;
            if (inside && (provided != null || servingBuffer || loop.Filled == real - start))
            {
                // Место внутри петли: продолжаем с того же места — из буфера, если звук этого места известен,
                // иначе из файла с записью первого прохода. Файл после буфера должен стоять на конце записанного.
                if (real - start < loop.Filled)
                {
                    _loopPos = (int)(real - start);
                    if (sourceAt != start + loop.Filled) _cur.Source.Seek(start + loop.Filled);
                }
                else
                {
                    _loopPos = -1;
                    if (sourceAt != real) _cur.Source.Seek(real);
                }
            }
            else
            {
                // Место вне петли: сразу в неё (петля позади — с той же долей круга, впереди — с начала).
                if (loop.Filled < loop.Length) return false;
                var offset = real >= end ? (int)((real - start) % loop.Length) : 0;
                _loopPos = offset;
                AddMark(start + offset);
                if (sourceAt != end) _cur.Source.Seek(end);
                _historyCount = 0;
            }
            _loop = loop;
            _jump = null;
            _splice = null;
            return true;
        }
    }

    /// <summary>Выйти из петли: звук доигрывает текущий круг до конца петли и идёт дальше по файлу без шва.</summary>
    public void ReleaseLoop()
    {
        lock (_gate)
        {
            if (_loop == null) return;
            if (_loopPos < 0) { _loop = null; return; } // первый проход — просто дальше по файлу
            _loop.Released = true;
        }
    }

    /// <summary>
    /// Мгновенный переход к месту <paramref name="seconds"/> на ходу (метка, щелчок по волне), без затухания и
    /// ожидания файла: из памяти (последние 30 с) или из <paramref name="buffer"/> (звук с этого места). false — нечем.
    /// </summary>
    public bool JumpTo(double seconds, float[]? buffer = null)
    {
        lock (_gate)
        {
            if (_cur == null || _feeding != _cur || _pendingOrigin != null || _state != DeckState.Playing) return false;
            var ch = _cur.Channels;
            var frame = (long)Math.Round(Math.Max(0, seconds) * _cur.Rate);
            var real = (long)Math.Round(RealFrame(_nextFrameNumber));
            float[] audio;
            var seekSource = true;
            if (_loop == null && _jump == null && frame <= real && _historyCount > 0 && frame >= _historyEnd - _historyCount && _historyEnd == real)
            {
                audio = new float[(real - frame) * ch];
                Known(frame, real, audio);
                seekSource = false; // файл уже стоит сразу за запомненным
            }
            else if (buffer != null) audio = buffer;
            else return false;
            _splice = null;
            _loop = null;
            _loopPos = -1;
            AddMark(frame);
            _historyCount = 0;
            _jump = audio.Length > 0 ? audio : null;
            _jumpStart = frame;
            _jumpPos = 0;
            if (seekSource) _cur.Source.Seek(frame + audio.Length / ch);
            return true;
        }
    }

    /// <summary>
    /// Плавный Beat Jump (как Mac 1.1.13): в месте <paramref name="switchSeconds"/> трека звук продолжается с
    /// <paramref name="targetSeconds"/>; <paramref name="material"/> — звук с места назначения (прочитан заранее, не в
    /// звуковом потоке). Первые 12 мс сводятся со звуком, который шёл бы дальше, — без щелчка. Если чтение уже прошло
    /// точку подмены, оба места сдвигаются на целое число долей <paramref name="periodSeconds"/> — ритм сохраняется.
    /// false — нельзя (не играет, петля, переход, материала не хватает).
    /// </summary>
    public bool ScheduleSplice(double switchSeconds, double targetSeconds, float[] material, double periodSeconds, object? track = null)
    {
        lock (_gate)
        {
            if (_cur == null || _feeding != _cur || _pendingOrigin != null || _state != DeckState.Playing || _loop != null || _jump != null
                || _pendingSeekFrame != null) return false;
            // Звук готовили для другого трека (пока читали, трек сменился) — не подставлять чужой звук (аудит 01.12).
            if (track != null && !ReferenceEquals(track, _cur)) return false;
            var ch = _cur.Channels;
            var rate = _cur.Rate;
            var fade = (int)Math.Round(SpliceFadeSeconds * rate);
            var sw = (long)Math.Round(switchSeconds * rate);
            var target = (long)Math.Round(targetSeconds * rate);
            var offset = 0;
            var at = (long)Math.Round(RealFrame(_nextFrameNumber));
            if (at > sw)
            {
                var period = Math.Max(1, (long)Math.Round(periodSeconds * rate));
                var shift = (at - sw + period - 1) / period * period;
                sw += shift;
                offset = (int)shift;
                target += shift;
            }
            if (target < 0 || material.Length / ch - offset <= fade * 2) return false;
            if (_cur.Source.LengthFrames > 0 && sw + fade >= _cur.Source.LengthFrames) return false; // подмена за концом файла
            // Звук готовится здесь, а не в звуковом потоке: там — никаких выделений памяти (аудит 01.12).
            _splice = new Splice(sw, target, material.AsSpan(offset * ch).ToArray(), 0, fade);
            return true;
        }
    }

    /// <summary>Подмена в точке прыжка: звук «дальше» (12 мс) сводится с новым, файл встаёт за подготовленным звуком.</summary>
    private void PerformSplice(Splice s, int ch)
    {
        var fade = s.Fade;
        if (_spliceOld.Length < fade * ch) _spliceOld = new float[fade * ch];
        var old = _spliceOld.AsSpan(0, fade * ch);
        old.Clear();
        var got = 0;
        while (got < fade)
        {
            var n = _cur!.Source.Read(old[(got * ch)..]);
            if (n <= 0) break;
            got += n;
        }
        var audio = s.Material; // уже подготовлен в ScheduleSplice
        for (var i = 0; i < fade; i++)
        {
            var w = (i + 0.5) / fade * Math.PI / 2;
            float a = (float)Math.Sin(w), b = (float)Math.Cos(w);
            for (var c = 0; c < ch; c++) audio[i * ch + c] = audio[i * ch + c] * a + (i < got ? old[i * ch + c] * b : 0);
        }
        AddMark(s.Target);
        _historyCount = 0;
        _jump = audio;
        _jumpStart = s.Target;
        _jumpPos = 0;
        _cur!.Source.Seek(s.Target + audio.Length / ch);
    }

    /// <summary>Запланирован плавный прыжок, который ещё не прозвучал.</summary>
    public bool HasPendingSplice { get { lock (_gate) return _splice != null; } }

    /// <summary>Запланированный прыжок (секунды): откуда и куда — второе нажатие прибавляется к нему.</summary>
    public (double Switch, double Target)? PendingSplice
    {
        get
        {
            lock (_gate)
                return _splice is { } s && _cur != null ? (s.Switch / (double)_cur.Rate, s.Target / (double)_cur.Rate) : null;
        }
    }

    /// <summary>Метка звучащего трека для <see cref="ScheduleSplice"/>: звук готовят для него, а не для следующего.</summary>
    public object? CurrentSlot { get { lock (_gate) return _cur; } }

    /// <summary>
    /// Звук места <paramref name="start"/>…<paramref name="end"/> секунд звучащего трека — из отдельно открытого файла
    /// (не в звуковом потоке: чтение до секунды). null — трек нельзя открыть ещё раз.
    /// </summary>
    public float[]? ReadSound(double start, double end)
    {
        Func<IFrameSource>? reopen;
        lock (_gate) reopen = _cur?.Reopen;
        if (reopen == null || end <= start) return null;
        using var source = reopen();
        var from = (long)Math.Round(start * source.SampleRate);
        var frames = (int)Math.Round((end - start) * source.SampleRate);
        if (source.LengthFrames > 0) frames = (int)Math.Max(0, Math.Min(frames, source.LengthFrames - from));
        source.Seek(from);
        var buffer = new float[frames * source.Channels];
        var done = 0;
        while (done < frames)
        {
            var n = source.Read(buffer.AsSpan(done * source.Channels));
            if (n <= 0) break;
            done += n;
        }
        return done == frames ? buffer : buffer[..(done * source.Channels)];
    }

    /// <summary>Заранее подготовленный звук с места метки (для мгновенного перехода) — у звучащего трека.</summary>
    public void AddSnippet(object? trackTag, double seconds, float[] sound)
    {
        lock (_gate)
            if (_cur != null && Equals(_cur.Tag, trackTag)) _cur.Snippets[(long)Math.Round(seconds * _cur.Rate)] = sound;
    }

    /// <summary>Переход к месту: из памяти, из подготовленного звука метки или (false) — никак, нужна обычная перемотка.</summary>
    public bool JumpToPrepared(double seconds)
    {
        float[]? snippet;
        lock (_gate)
        {
            if (_cur == null) return false;
            _cur.Snippets.TryGetValue((long)Math.Round(seconds * _cur.Rate), out snippet);
        }
        return JumpTo(seconds) || snippet != null && JumpTo(seconds, snippet);
    }

    /// <summary>Частота и каналы звучащего трека (для подготовки звука петли или метки вне памяти).</summary>
    public (int Rate, int Channels)? CurrentFormat
    {
        get { lock (_gate) return _cur == null ? null : ((int)_cur.Rate, _cur.Channels); }
    }
}
