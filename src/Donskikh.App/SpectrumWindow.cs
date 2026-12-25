using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Donskikh.Audio;
using Donskikh.Audio.Analysis;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Sound;

namespace Donskikh.App;

/// <summary>
/// «Спектр» (как <c>SpectrumSheet</c> на Mac): спектрограмма одного трека, чтобы своими глазами увидеть, настоящий ли
/// «320 кбит/с» или перекодирован из 128. Линия — найденный срез, под картинкой — итог словами. Считается при открытии
/// в фоновом потоке, закрытие окна отменяет расчёт.
/// </summary>
public sealed class SpectrumWindow : Window
{
    internal static readonly IBrush SuspiciousBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)).ToImmutable();
    private static readonly IBrush GenuineBrush = new SolidColorBrush(Color.FromRgb(0x32, 0xD7, 0x4B)).ToImmutable();
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x5E)).ToImmutable();

    /// <summary>Готовый расчёт: спектрограмма, точки картинки и итог.</summary>
    public sealed record Report(Spectrogram Spectrogram, byte[] Pixels, QualityResult Result)
    {
        public static Report Create(Spectrogram spectrogram, Track track) => new(spectrogram, spectrogram.Pixels(),
            SpectralQuality.Evaluate(spectrogram.Spectrum, track.IsLosslessFormat, track.DeclaredKbps));

        /// <summary>«320 из 128» без файла: 30 с тонов до 16,9 кГц с долями по полсекунды — для обхода окон.</summary>
        internal static Report Demo(Track track) => Create(Spectrogram.Compute(new DemoSource()), track);
    }

    private readonly Track _track;
    private readonly CancellationTokenSource _closed = new();
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Width = 320 };
    private readonly ContentControl _content = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
    };

    public SpectrumWindow(Track track) : this(track, null) { }

    /// <param name="report">Готовый расчёт без чтения файла — для снимков и проверок.</param>
    internal SpectrumWindow(Track track, Report? report)
    {
        _track = track;
        Title = L.T("Спектр");
        Width = 860;
        Height = 620;
        MinWidth = 560;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Resource("Surface") ?? Brushes.Black;
        var secondary = Resource("TextSecondary");

        var close = new Button { Content = L.T("Закрыть"), IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var header = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock { Text = track.WithArtist(track.DisplayTitle, " — "), FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = FormatLine(track), Foreground = secondary },
            },
        };
        var note = new TextBlock
        {
            Text = L.T("Смотрите на верхнюю границу цветной области. Ровный обрыв на 16–17 кГц — признак MP3 128 кбит/с, на 19 кГц — 192 кбит/с; настоящий 320 кбит/с и lossless идут до 20–22 кГц. Старые записи и тёмные мастеры бывают с низким срезом и в оригинале."),
            FontSize = 11, Foreground = secondary, TextWrapping = TextWrapping.Wrap,
        };
        var root = new Grid { Margin = new Thickness(20), RowSpacing = 12, RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto") };
        Control[] rows = [header, _content, note, close];
        for (var i = 0; i < rows.Length; i++) { Grid.SetRow(rows[i], i); root.Children.Add(rows[i]); }
        Content = root;

        Closed += (_, _) => _closed.Cancel();
        Opened += (_, _) => { FitScreen(); close.Focus(); };
        if (report != null) { Show(report); return; }
        _content.Content = new StackPanel
        {
            Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { _progress, new TextBlock { Text = L.T("Строится спектр…"), Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Center } },
        };
        Completion = LoadAsync();
    }

    /// <summary>Расчёт этого окна (для проверок).</summary>
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal Report? Current { get; private set; }
    internal string? ErrorText { get; private set; }
    internal double ProgressValue => _progress.Value;

    private static IBrush? Resource(string key) => (IBrush?)Application.Current?.FindResource(key);

    /// <summary>Ноутбук 1366×768 при 125–150 %: окно не выше рабочей области экрана, картинка ужимается.</summary>
    private void FitScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        var area = screen.WorkingArea.Height / screen.Scaling - 40; // заголовок окна
        if (area < Height && area >= MinHeight)
        {
            Height = area;
            Position = new PixelPoint(Position.X, screen.WorkingArea.Y + 4);
        }
    }

    // ── Расчёт ────────────────────────────────────────────────────────────────

    private async Task LoadAsync()
    {
        var ct = _closed.Token;
        var done = new TaskCompletionSource<Report>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Свой поток с пониженным приоритетом: звук и окно важнее картинки.
        new Thread(() =>
        {
            try
            {
                var spectrogram = Spectrogram.Compute(_track.AudioPath, _track.CueStart, _track.CueEnd, _track.Duration,
                    p => Dispatcher.UIThread.Post(() => _progress.Value = p), ct);
                done.SetResult(Report.Create(spectrogram, _track));
            }
            catch (OperationCanceledException) { done.SetCanceled(CancellationToken.None); }
            catch (Exception ex) { done.SetException(ex); }
        })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Спектр" }.Start();
        try
        {
            var report = await done.Task;
            if (!ct.IsCancellationRequested) Show(report);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            AppLog.Info($"Спектр не построен: {Path.GetFileName(_track.FilePath)}: {ex.Message}");
            ErrorText = L.F("Файл не прочитан: {0}", ex is AudioAnalyzer.TruncatedException ? L.T("чтение оборвалось до конца файла.") : ex.Message);
            _content.Content = new TextBlock
            {
                Text = ErrorText, Foreground = ErrorBrush, TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        }
    }

    private void Show(Report report)
    {
        Current = report;
        var plot = new SpectrogramPlot(report);
        Closed += (_, _) => plot.Dispose();
        var (text, brush, icon) = Verdict(report);
        var verdict = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (icon != null) verdict.Children.Add(new PathIcon { Data = (Geometry?)Application.Current?.FindResource(icon), Width = 16, Height = 16, Foreground = brush });
        verdict.Children.Add(new TextBlock { Text = text, Foreground = brush, FontSize = 14, FontWeight = FontWeight.SemiBold });
        var footer = new StackPanel { Spacing = 4, Margin = new Thickness(0, 8, 0, 0), Children = { verdict } };
        if (report.Spectrogram.IsCapped)
            footer.Children.Add(new TextBlock
            {
                Text = L.F("Показаны первые {0} мин трека.", (int)(report.Spectrogram.Duration / 60)), FontSize = 11, Foreground = Resource("TextSecondary"),
            });
        DockPanel.SetDock(footer, Dock.Bottom);
        _content.Content = new DockPanel { Children = { footer, plot } };
    }

    // ── Подписи ───────────────────────────────────────────────────────────────

    /// <summary>«MP3 · 320 кбит/с · 44,1 кГц».</summary>
    internal static string FormatLine(Track track) =>
        string.Join(" · ", new[] { track.Format, track.DeclaredKbps is { } kbps ? L.F("{0} кбит/с", kbps) : "", track.SampleRateText }.Where(s => s.Length > 0));

    /// <summary>Подпись линии среза: «Срез 16,9 кГц ≈ 128 кбит/с»; null — обрыва нет.</summary>
    internal static string? CutoffLabel(QualityResult result) => result.CutoffHz is { } cut
        ? L.F("Срез {0} кГц ≈ {1} кбит/с", QualityDisplay.KiloHertz(cut), SpectralQuality.EstimatedKbps(cut)) : null;

    internal static (string Text, IBrush? Brush, string? Icon) Verdict(Report report) => report.Result.Verdict switch
    {
        QualityVerdict.Genuine => ("✓ " + L.T("Спектр соответствует заявленному качеству"), GenuineBrush, null),
        QualityVerdict.Suspicious => (L.F("Похоже на перекодирование из ≈{0} кбит/с", report.Result.EstimatedKbps ?? 128), SuspiciousBrush, "IconMissing"),
        _ => (L.F("Не удалось оценить: {0}", SpectralQuality.UnknownReason(report.Spectrogram.Spectrum) == QualityUnknownReason.TooQuietOrShort
            ? L.T("трек слишком тихий или короткий") : L.T("в записи почти нет высоких частот")), Resource("TextSecondary"), null),
    };

    /// <summary>Звук для обхода окон: сумма тонов до 16,9 кГц (как тестовый сигнал Mac), громче и тише волнами.</summary>
    private sealed class DemoSource : IFrameSource
    {
        private const int Rate = 44_100;
        private readonly float[] _samples;
        private int _position;

        public DemoSource()
        {
            // Две секунды тонов с целым числом периодов повторяются без стыка — 30 с считаются быстро.
            var loop = new float[2 * Rate];
            var random = new Random(7);
            for (var f = 60.0; f < 16_900; f += 80.5 + random.Next(80) * 0.5)
            {
                var (w, amplitude, phase) = (2 * Math.PI * Math.Round(f * 2) / 2 / Rate, 0.35 / Math.Sqrt(f), random.NextDouble() * 2 * Math.PI);
                for (var i = 0; i < loop.Length; i++) loop[i] += (float)(amplitude * Math.Sin(phase + w * i));
            }
            _samples = new float[30 * Rate];
            for (var i = 0; i < _samples.Length; i++)
            {
                var t = (double)i / Rate;
                var beat = 0.45 + 0.55 * Math.Pow(Math.Sin(Math.PI * t / 0.5), 2);
                var section = 0.15 + 0.85 * (0.5 + 0.5 * Math.Cos(2 * Math.PI * t / 30));
                _samples[i] = (float)(loop[i % loop.Length] * beat * section + (random.NextDouble() - 0.5) * 5e-5);
            }
        }

        public int Channels => 1;
        public int SampleRate => Rate;
        public long LengthFrames => _samples.Length;

        public int Read(Span<float> destination)
        {
            var count = Math.Min(destination.Length, _samples.Length - _position);
            _samples.AsSpan(_position, count).CopyTo(destination);
            _position += count;
            return count;
        }

        public void Seek(long frame) => _position = (int)Math.Clamp(frame, 0, _samples.Length);
        public void Dispose() { }
    }
}

/// <summary>Картинка спектрограммы с осями: частота слева (кГц), время снизу (м:сс), линия среза с подписью.</summary>
internal sealed class SpectrogramPlot : Control, IDisposable
{
    private const double AxisWidth = 40, TimeHeight = 22;
    private readonly SpectrumWindow.Report _report;
    private readonly WriteableBitmap? _image;

    public SpectrogramPlot(SpectrumWindow.Report report)
    {
        _report = report;
        ClipToBounds = true;
        MinHeight = 120;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
        var s = report.Spectrogram;
        if (s.IsEmpty) return;
        // Точки уже посчитаны в фоне — здесь только копирование.
        _image = new WriteableBitmap(new PixelSize(s.Columns, s.Rows), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var frame = _image.Lock();
        for (var y = 0; y < s.Rows; y++)
            Marshal.Copy(report.Pixels, y * s.Columns * 4, frame.Address + y * frame.RowBytes, s.Columns * 4);
    }

    /// <summary>Окно закрыто — картинка больше не нужна.</summary>
    public void Dispose() => _image?.Dispose();

    /// <summary>Отметки частоты, Гц: 0, 5, 10, 15, 16, 19, 20 и 22 кГц (если частота файла позволяет).</summary>
    internal static double[] FrequencyTicks(double nyquist) =>
        new double[] { 0, 5_000, 10_000, 15_000, 16_000, 19_000, 20_000, 22_000 }.Where(f => f <= nyquist).ToArray();

    /// <summary>Шаг подписей времени: не больше 10 отметок на всю длину.</summary>
    internal static double TimeStep(double duration)
    {
        foreach (var step in new double[] { 1, 2, 5, 10, 15, 30, 60, 120, 300 }) if (duration / step <= 10) return step;
        return 600;
    }

    internal static string TimeLabel(double seconds)
    {
        var total = (int)Math.Round(seconds, MidpointRounding.AwayFromZero);
        return FormattableString.Invariant($"{total / 60}:{total % 60:00}");
    }

    public override void Render(DrawingContext context)
    {
        var plot = new Rect(AxisWidth, 0, Math.Max(Bounds.Width - AxisWidth, 1), Math.Max(Bounds.Height - TimeHeight, 1));
        context.FillRectangle(Brushes.Black, plot);
        if (_image != null) context.DrawImage(_image, new Rect(_image.Size), plot);
        var secondary = (IBrush?)Application.Current?.FindResource("TextSecondary") ?? Brushes.Gray;
        var tick = new Pen(secondary);
        var s = _report.Spectrogram;
        var nyquist = Math.Max(s.Nyquist, 1);
        double Y(double hz) => plot.Bottom - hz / nyquist * plot.Height;

        // Частота. В низком окне 15 и 16, 19 и 20 кГц налезли бы друг на друга — подпись рисуется, если есть место.
        var lastY = double.PositiveInfinity;
        foreach (var hz in FrequencyTicks(nyquist))
        {
            var y = Y(hz);
            context.DrawLine(tick, new Point(AxisWidth - 5, y), new Point(AxisWidth, y));
            var label = Label((hz / 1000).ToString("0.#", L.Culture), 10, secondary);
            var top = Math.Clamp(y - label.Height / 2, 0, plot.Bottom - label.Height);
            if (lastY - top < label.Height * 0.85) continue;
            context.DrawText(label, new Point(AxisWidth - 8 - label.Width, top));
            lastY = top;
        }
        var unit = Label(L.T("кГц"), 10, secondary);
        context.DrawText(unit, new Point(AxisWidth - 8 - unit.Width, plot.Bottom + 5));

        // Время.
        var duration = Math.Max(s.Duration, 0.001);
        var step = TimeStep(duration);
        for (var t = 0.0; t <= duration; t += step)
        {
            var x = plot.X + t / duration * plot.Width;
            context.DrawLine(tick, new Point(x, plot.Bottom), new Point(x, plot.Bottom + 4));
            var label = Label(TimeLabel(t), 10, secondary);
            context.DrawText(label, new Point(Math.Clamp(x - label.Width / 2, plot.X, Math.Max(plot.X, plot.Right - label.Width)), plot.Bottom + 5));
        }

        // Срез.
        if (_report.Result.CutoffHz is not { } cut || SpectrumWindow.CutoffLabel(_report.Result) is not { } text) return;
        var line = Y(cut);
        var brush = _report.Result.Verdict == QualityVerdict.Suspicious ? SpectrumWindow.SuspiciousBrush : Brushes.White;
        context.DrawLine(new Pen(brush, 1.5, new DashStyle([4, 3], 0)), new Point(plot.X, line), new Point(plot.Right, line));
        var caption = Label(text, 11, Brushes.Black, FontWeight.Bold);
        var box = new Rect(plot.Right - caption.Width - 22, Math.Max(line - caption.Height - 8, 2), caption.Width + 12, caption.Height + 4);
        context.DrawRectangle(brush, null, box, box.Height / 2, box.Height / 2);
        context.DrawText(caption, new Point(box.X + 6, box.Y + 2));
    }

    private FormattedText Label(string text, double size, IBrush brush, FontWeight weight = FontWeight.Normal) =>
        new(text, L.Culture, FlowDirection.LeftToRight, new Typeface(GetValue(TextElementFont), weight: weight), size, brush);

    private static readonly StyledProperty<FontFamily> TextElementFont = Avalonia.Controls.Documents.TextElement.FontFamilyProperty.AddOwner<SpectrogramPlot>();
}
