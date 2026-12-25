using System.ComponentModel;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

/// <summary>W10 №7: слежение после сбоя включается само. Время и диск подменены — без ожиданий.</summary>
public sealed class FolderWatcherRecoveryTests : IDisposable
{
    private readonly FakeTime _time = new();
    private readonly FakeDisk _disk = new();
    private readonly FolderWatcher _watcher;
    private int _checks;

    public FolderWatcherRecoveryTests()
    {
        _watcher = new FolderWatcher(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), _time, _disk);
        _watcher.FoldersChanged += _ => _checks++;
        _watcher.Watch([(1, "/m")]);
        Assert.Equal(0, _disk.Attempts); // к диску — не из потока, который позвал (окно)
        _time.Advance(TimeSpan.Zero);
    }

    public void Dispose() => _watcher.Dispose();

    private int Checks(TimeSpan time) { _checks = 0; _time.Advance(time); return _checks; }

    [Fact]
    public void ErrorRestartsTheWatchWithoutAnyHelp()
    {
        Assert.Equal(1, _disk.Live);
        _disk.Failed!(new Win32Exception(1117));
        Assert.Equal(0, _disk.Live);
        Assert.Equal(1, Checks(TimeSpan.FromMinutes(1)));
        Assert.Equal(1, _disk.Live);
        _disk.Changed!(null);
        Assert.Equal(1, Checks(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, Checks(TimeSpan.FromHours(5))); // без изменений проверок нет
    }

    /// <summary>Буфер переполнился — слежение живо, но часть изменений потеряна: папка проверяется.</summary>
    [Fact]
    public void OverflowAsksForACheckAndKeepsWatching()
    {
        _disk.Failed!(new InternalBufferOverflowException());
        Assert.Equal((1, 1), (Checks(TimeSpan.FromSeconds(10)), _disk.Live));
        Assert.Equal(1, _disk.Attempts);
    }

    [Fact]
    public void DriveThatComesBackIsWatchedAndChecked()
    {
        _disk.Present = false;
        _disk.Failed!(new Win32Exception(55));
        Assert.Equal(1, Checks(TimeSpan.FromHours(3)));
        Assert.Equal(1, _disk.Attempts); // папки нет — и включать нечего
        Assert.InRange(_disk.Asked, 10, 200);
        _disk.Present = true;
        Assert.Equal(1, Checks(TimeSpan.FromMinutes(2)));
        Assert.Equal(1, _disk.Live);
    }

    [Fact]
    public void FolderMissingAtStartIsPickedUpLater()
    {
        _disk.Present = false;
        _watcher.Watch([(2, "/usb")]);
        Assert.Equal((0, 0), (Checks(TimeSpan.FromHours(1)), _disk.Live));
        _disk.Present = true;
        Assert.Equal((1, 1), (Checks(TimeSpan.FromMinutes(2)), _disk.Live));
    }

    /// <summary>Папка на месте, а следить нельзя (случай тестера): меньший буфер, затем редкое сравнение списка файлов.</summary>
    [Fact]
    public void RefusedFolderIsComparedInsteadWithoutLoad()
    {
        _disk.Refuse = true;
        _watcher.Watch([(2, "/no")]);
        Checks(TimeSpan.FromHours(1));
        Assert.InRange(_disk.Attempts, 8, 25);
        Assert.Equal((64 * 1024, 8 * 1024), (_disk.Buffers[1], _disk.Buffers[^1]));
        Assert.Equal(0, Checks(TimeSpan.FromHours(2))); // список прежний
        _disk.Files = 5;
        Assert.Equal(1, Checks(TimeSpan.FromHours(1)));
        _disk.Refuse = false;
        Assert.Equal((1, 1), (Checks(TimeSpan.FromMinutes(6)), _disk.Live));
    }

    /// <summary>Наблюдатель включается и тут же падает: повторы растут, проверок — не больше, чем повторов.</summary>
    [Fact]
    public void FlappingWatchDoesNotLoadTheDisk()
    {
        _disk.FailAtOnce = true;
        _disk.Failed!(new Win32Exception(5));
        Assert.InRange(Checks(TimeSpan.FromHours(2)), 1, 60);
        Assert.InRange(_disk.Attempts, 10, 60);
        _disk.FailAtOnce = false;
        Checks(TimeSpan.FromMinutes(6));
        Assert.Equal(1, _disk.Live); // сбой до конца запуска не оставил мёртвого наблюдателя
    }

    [Fact]
    public void RemovedFolderIsNotRetried()
    {
        _disk.Refuse = true;
        _disk.Failed!(new Win32Exception(5));
        var late = _disk.Failed;
        _watcher.Watch([]);
        var attempts = _disk.Attempts;
        late(new Win32Exception(5));
        Assert.Equal(0, Checks(TimeSpan.FromHours(1)));
        Assert.Equal(attempts, _disk.Attempts);
    }

    [Fact]
    public void RealFolderIsDescribedAndListed()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-watch-").FullName;
        try
        {
            var disk = new FolderSystem();
            Assert.Contains("диск ", disk.Describe(dir));
            var empty = disk.Listing(dir);
            File.WriteAllText(Path.Combine(dir, "обложка.jpg"), "x");
            Assert.Equal(empty, disk.Listing(dir));
            File.WriteAllText(Path.Combine(dir, "a.mp3"), "x");
            var one = disk.Listing(dir);
            Assert.NotEqual(empty, one);
            File.WriteAllText(Path.Combine(dir, "a.mp3"), "xy");
            Assert.NotEqual(one, disk.Listing(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>В журнал попадает и код, и путь; отчёт для разработчика путь скрывает.</summary>
    [Fact]
    public void JournalLineIsUsefulAndCanBeRedacted()
    {
        var text = FolderWatcher.Describe(new Win32Exception(1117));
        Assert.Contains("Win32 1117", text);
        Assert.Contains("HResult 0x", text);
        var line = DiagnosticReport.Redact($@"Не удалось следить за папкой ({text}; диск Fixed, exFAT, открытие списка: Win32 5): F:\Music\Секретная свадьба 17.10.2026: Error reading the F:\Music\Секретная свадьба 17.10.2026 directory.", "/home/x", "x");
        Assert.DoesNotContain("Секретная", line);
        Assert.Contains("exFAT, открытие списка: Win32 5", line);
        Assert.Contains("Win32 1117", line);
    }

    private sealed class FakeDisk : IFolderSystem
    {
        public bool Present = true, Refuse, FailAtOnce;
        public long Files = 1;
        public int Live, Attempts, Asked;
        public List<int> Buffers = [];
        public Action<string?>? Changed;
        public Action<Exception>? Failed;

        public bool IsRemote(string path) => false;
        public bool Exists(string path) { Asked++; return Present; }
        public long? Listing(string path) => Files;
        public string Describe(string path) => "";

        public IDisposable Watch(string path, int buffer, Action<string?> changed, Action<Exception> failed)
        {
            Attempts++;
            Buffers.Add(buffer);
            if (Refuse) throw new FileNotFoundException("Error reading the /no directory.");
            (Changed, Failed) = (changed, failed);
            Live++;
            if (FailAtOnce) failed(new Win32Exception(5));
            return new Stop(() => Live--);
        }

        private sealed class Stop(Action stop) : IDisposable
        {
            private Action? _stop = stop;
            public void Dispose() { _stop?.Invoke(); _stop = null; }
        }
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        private readonly List<Alarm> _alarms = [];

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, () => callback(state));
            alarm.Change(dueTime, period);
            _alarms.Add(alarm);
            return alarm;
        }

        public void Advance(TimeSpan by)
        {
            var end = _now + by;
            while (_alarms.Where(a => a.Due <= end).MinBy(a => a.Due) is { } next)
            {
                if (next.Due > _now) _now = next.Due!.Value;
                next.Due = null;
                next.Callback();
            }
            _now = end;
        }

        private sealed class Alarm(FakeTime time, Action callback) : ITimer
        {
            public DateTimeOffset? Due;
            public Action Callback => callback;
            public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime < TimeSpan.Zero ? null : time._now + dueTime; return true; }
            public void Dispose() { Due = null; time._alarms.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }
}
