using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.Mixing;

namespace Donskikh.App;

/// <summary>
/// Настройки автосведения — как вкладка «Автосведение» на Mac: включение, режим перехода, длина, подстройка темпа,
/// возврат темпа, пропуск тишины, выравнивание громкости; анализ треков. Изменения действуют сразу. Вкладка окна
/// «Настройки» (0.21.0; раньше — отдельное окно «Автосведение»).
/// </summary>
public sealed class AutomixSettingsPanel : UserControl
{
    private readonly PlayerController _player;
    private readonly Func<Task<(int Analyzed, int Failed, int Total)>> _counts;
    private readonly Action _analyzeNow;
    private readonly Func<bool> _autoAnalyzeGet;
    private readonly Action<bool> _autoAnalyzeSet;
    private readonly CheckBox _enabled = new() { Content = L.T("Автосведение"), FontWeight = FontWeight.SemiBold };
    private readonly List<RadioButton> _modes = [];
    private readonly Slider _crossfade = new() { Minimum = 2, Maximum = 20, Width = 220, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock _crossfadeValue = new() { Width = 40, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _bars = new() { ItemsSource = AutomixSettings.BarOptions.Select(b => b == 0 ? L.T("Авто") : L.F("{0} тактов", b)).ToList(), Width = 140 };
    private readonly TextBlock _autoNote = Note(L.T("Длина — по вступлению нового трека и концовке текущего. Переход начинается с фразы, громкая часть нового трека приходится на начало концовки текущего."));
    private readonly TextBlock _manualNote = Note(L.T("По кнопке «Следующий» переход всегда одной длины — 8 тактов; короче — у конца трека и когда тональности не сочетаются."));
    private readonly CheckBox _swapBass = new() { Content = L.T("Передавать бас от трека к треку") };
    private readonly CheckBox _harmonic = new() { Content = L.T("Учитывать тональность") };
    private readonly Button _arrange = new() { Content = L.T("Выстроить очередь для сведения") };
    private readonly Button _arrangePlaylist = new() { IsVisible = false };
    private readonly TextBlock _arrangeResult = Note("");
    private readonly TextBlock _echoNote = Note(L.T("Эхо-выход длится не больше 4 тактов."));
    private readonly StackPanel _crossfadeRow, _barsRow;
    private readonly ComboBox _tempo = new() { ItemsSource = AutomixSettings.TempoOptions.Select(t => $"±{Math.Round(t * 100)}%").ToList(), Width = 100 };
    private readonly CheckBox _glide = new() { Content = L.T("Возвращать исходный темп после перехода") };
    private readonly CheckBox _silence = new() { Content = L.T("Пропускать тишину в начале и в конце треков") };
    private readonly CheckBox _loudness = new() { Content = L.T("Выравнивать громкость треков") };
    private readonly TextBlock _rgNote = Note(L.T("Сейчас громкость треков задаёт ReplayGain («Настройки» → «Воспроизведение»)."));
    private readonly CheckBox _autoAnalyze = new() { Content = L.T("Анализировать новые треки автоматически") };
    private readonly CheckBox _quality = new() { Content = L.T("Проверять качество при анализе") };
    private readonly CheckBox _trust = new() { Content = L.T("Доверять темпу из тегов (Serato, Mixed In Key)") };
    private readonly CheckBox _neural = new() { Content = L.T("Сетка долей нейросетью") };
    private readonly TextBlock _countText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _analyze = new() { Content = L.T("Проанализировать") };
    private readonly StackPanel _modeGroup, _soundGroup;
    private bool _updating;

    public AutomixSettingsPanel(PlayerController player, Func<Task<(int Analyzed, int Failed, int Total)>> counts, Action analyzeNow,
        Func<bool> autoAnalyzeGet, Action<bool> autoAnalyzeSet)
    {
        _player = player;
        _counts = counts;
        _analyzeNow = analyzeNow;
        _autoAnalyzeGet = autoAnalyzeGet;
        _autoAnalyzeSet = autoAnalyzeSet;

        var modeList = new StackPanel { Spacing = 6 };
        foreach (var mode in AutomixModes.All)
        {
            var radio = new RadioButton
            {
                GroupName = "automix-mode",
                Tag = mode,
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = mode.Title() },
                        new TextBlock { Text = mode.Details(), FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 },
                    },
                },
            };
            radio.IsCheckedChanged += (_, _) => { if (!_updating && radio.IsChecked == true) Apply(_player.Automix with { Mode = mode }); };
            _modes.Add(radio);
            modeList.Children.Add(radio);
        }
        _crossfadeRow = Row(L.T("Длина кроссфейда"), _crossfade, _crossfadeValue);
        _barsRow = Row(L.T("Длина перехода"), _bars);
        _modeGroup = new StackPanel { Spacing = 10, Children = { modeList, _crossfadeRow, _barsRow, _autoNote, _manualNote, _echoNote } };
        ToolTip.SetTip(_swapBass, L.T("На сильной доле бас уходящего трека убирается, нового — включается: два баса не звучат вместе."));
        ToolTip.SetTip(_harmonic, L.T("Если тональности не сочетаются, переход короче, а гармония нового трека приглушена до смены."));
        _soundGroup = new StackPanel
        {
            Spacing = 8,
            Children = { Row(L.T("Подстройка темпа не больше"), _tempo), _glide, _swapBass, _harmonic, _silence, _loudness, _rgNote },
        };

        _enabled.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { IsEnabled = _enabled.IsChecked == true }); };
        _crossfade.ValueChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { CrossfadeSeconds = Math.Round(_crossfade.Value) }); };
        _bars.SelectionChanged += (_, _) => { if (!_updating && _bars.SelectedIndex >= 0) Apply(_player.Automix with { Bars = AutomixSettings.BarOptions[_bars.SelectedIndex] }); };
        _tempo.SelectionChanged += (_, _) => { if (!_updating && _tempo.SelectedIndex >= 0) Apply(_player.Automix with { MaxTempoChange = AutomixSettings.TempoOptions[_tempo.SelectedIndex] }); };
        _glide.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { GlideTempoBack = _glide.IsChecked == true }); };
        _silence.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { SkipSilence = _silence.IsChecked == true }); };
        _loudness.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { MatchLoudness = _loudness.IsChecked == true }); };
        _swapBass.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { SwapBass = _swapBass.IsChecked == true }); };
        _harmonic.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Automix with { HarmonicMixing = _harmonic.IsChecked == true }); };
        _arrange.Click += async (_, _) => await ArrangeAsync(ArrangeQueue);
        _arrangePlaylist.Click += async (_, _) => await ArrangeAsync(OpenPlaylist?.Invoke() is { } p && ArrangePlaylist is { } arrange ? () => arrange(p.Id) : null);
        _autoAnalyze.IsCheckedChanged += (_, _) => { if (!_updating) _autoAnalyzeSet(_autoAnalyze.IsChecked == true); };
        _quality.IsCheckedChanged += (_, _) => { if (!_updating) QualityDuringAnalysis?.Set(_quality.IsChecked == true); };
        _trust.IsCheckedChanged += (_, _) => { if (!_updating) _player.TrustTagTempo = _trust.IsChecked == true; };
        _neural.IsCheckedChanged += (_, _) => { if (!_updating) _player.NeuralBeatGrid = _neural.IsChecked == true; };
        ToolTip.SetTip(_neural, L.T("Доли и первые доли такта находит нейросеть Beat This! (на 300 треках против сеток Serato — сетка вдвое точнее). Действует на новые анализы; «Проанализировать заново» — пересчитать трек."));
        _analyze.Click += (_, _) => { _analyzeNow(); _analyze.IsEnabled = false; };

        Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    _enabled,
                    Note(L.T("Переход к следующему треку очереди делается автоматически, как у диджея. Работает во всех режимах плеера.")),
                    Header(L.T("Как сводить")),
                    _modeGroup,
                    Header(L.T("Темп и звук")),
                    _soundGroup,
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 8, Children = { _arrange, _arrangePlaylist } },
                    _arrangeResult,
                    Note(L.T("Треки после играющего переставляются так, чтобы переходы были удачнее: по темпу, тональности и энергии.")),
                    Header(L.T("Анализ треков")),
                    _autoAnalyze,
                    _quality,
                    Note(L.T("После анализа трек проверяется и по спектру: настоящий ли битрейт (около секунды на трек). Без этого — «Проверить качество» в контекстном меню.")),
                    _trust,
                    _neural,
                    Note(L.T("Если темп в теге файла согласуется с найденным анализом, сведение идёт по темпу из тега. Сначала анализируются треки без темпа и тональности в тегах.")),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { new TextBlock { Text = L.T("Проанализировано"), VerticalAlignment = VerticalAlignment.Center }, _countText, _analyze } },
                    Note(L.T("Анализ находит BPM, сетку ударов, тональность (Camelot), громкость и тишину по краям. BPM и тональность из тегов не заменяются — анализ дополняет пустые. Для бит-сведения нужна сетка ударов: без неё переход будет кроссфейдом.")),
                },
            };
        // Плейлист открыли другой, а окно настроек висит рядом: вернулись в него — кнопка уже про новый.
        Window? owner = null;
        void OnActivated(object? sender, EventArgs e) => Refresh();
        AttachedToVisualTree += (_, _) =>
        {
            _player.Changed -= Refresh;
            _player.Changed += Refresh;
            if ((owner = TopLevel.GetTopLevel(this) as Window) != null) owner.Activated += OnActivated;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _player.Changed -= Refresh;
            if (owner != null) owner.Activated -= OnActivated;
        };
        Refresh();
        _ = RefreshCountsAsync();
    }

    /// <summary>«Выстроить очередь для сведения» (задаёт главное окно).</summary>
    public Func<Task<string>>? ArrangeQueue { get; set; }

    /// <summary>Открытый плейлист и «Выстроить» для него (задаёт главное окно).</summary>
    public Func<(long Id, string Name)?>? OpenPlaylist { get; set; }
    public Func<long, Task<string>>? ArrangePlaylist { get; set; }

    /// <summary>Итог — рядом с кнопкой: очередь и плейлист за окном настроек не видны.</summary>
    private async Task ArrangeAsync(Func<Task<string>>? arrange)
    {
        if (arrange == null) return;
        _arrange.IsEnabled = _arrangePlaylist.IsEnabled = false;
        try { _arrangeResult.Text = await arrange(); }
        finally { Refresh(); }
    }

    /// <summary>«Проверять качество при анализе» (задаёт главное окно).</summary>
    public (Func<bool> Get, Action<bool> Set)? QualityDuringAnalysis { get; set; }

    private void Apply(AutomixSettings settings)
    {
        _player.Automix = settings;
        Refresh();
    }

    private void Refresh()
    {
        _updating = true;
        try
        {
            var a = _player.Automix;
            _enabled.IsChecked = a.IsEnabled;
            foreach (var r in _modes) r.IsChecked = (AutomixMode)r.Tag! == a.Mode;
            _crossfade.Value = a.CrossfadeSeconds;
            _crossfadeValue.Text = L.F("{0:0} с", a.CrossfadeSeconds);
            _bars.SelectedIndex = Array.IndexOf(AutomixSettings.BarOptions, a.Bars);
            _crossfadeRow.IsVisible = a.Mode == AutomixMode.Crossfade;
            _barsRow.IsVisible = a.Mode is not (AutomixMode.Crossfade or AutomixMode.Cut);
            _echoNote.IsVisible = a.Mode == AutomixMode.EchoOut;
            _autoNote.IsVisible = a.Bars == 0 && a.Mode is AutomixMode.Beatmatch or AutomixMode.BassSwap;
            _manualNote.IsVisible = a.Bars == 0 && a.Mode is AutomixMode.Beatmatch or AutomixMode.BassSwap or AutomixMode.Filter;
            _swapBass.IsChecked = a.SwapBass;
            _swapBass.IsEnabled = a.Mode == AutomixMode.Beatmatch;
            _harmonic.IsChecked = a.HarmonicMixing;
            _harmonic.IsEnabled = a.Mode.NeedsBeatGrid();
            _arrange.IsEnabled = !_player.IsArrangingQueue; // нечего выстраивать — скажет, почему
            var open = OpenPlaylist?.Invoke();
            _arrangePlaylist.IsVisible = open != null;
            _arrangePlaylist.IsEnabled = true;
            if (open is { } playlist) _arrangePlaylist.Content = L.F("Выстроить «{0}»", playlist.Name.Length > 40 ? playlist.Name[..39] + "…" : playlist.Name);
            _arrangeResult.IsVisible = !string.IsNullOrEmpty(_arrangeResult.Text);
            _tempo.SelectedIndex = Array.FindIndex(AutomixSettings.TempoOptions, t => Math.Abs(t - a.MaxTempoChange) < 1e-9);
            _tempo.IsEnabled = _glide.IsEnabled = a.Mode.NeedsBeatGrid();
            _glide.IsChecked = a.GlideTempoBack;
            _silence.IsChecked = a.SkipSilence;
            _loudness.IsChecked = a.MatchLoudness;
            _rgNote.IsVisible = _player.ReplayGain.Mode != Core.Sound.ReplayGainMode.Off;
            _modeGroup.IsEnabled = _soundGroup.IsEnabled = a.IsEnabled;
            _autoAnalyze.IsChecked = _autoAnalyzeGet();
            _quality.IsChecked = QualityDuringAnalysis?.Get() == true;
            _trust.IsChecked = _player.TrustTagTempo;
            _neural.IsChecked = _player.NeuralBeatGrid;
        }
        finally { _updating = false; }
    }

    internal async Task RefreshCountsAsync()
    {
        var (analyzed, failed, total) = await _counts();
        var ru = CultureInfo.GetCultureInfo("ru-RU");
        _countText.Text = L.F("{0} из {1}", analyzed.ToString("N0", ru), total.ToString("N0", ru)) + (failed > 0 ? L.F(" · не читается: {0}", failed.ToString("N0", ru)) : "");
        ToolTip.SetTip(_countText, failed > 0 ? L.T("Файлы на месте, но звук не прочитан. Проверьте файл и выберите «Проанализировать заново» в меню трека.") : null);
        _analyze.IsEnabled = analyzed + failed < total;
    }

    private static TextBlock Header(string text) => new() { Text = text, FontSize = 13, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
    private static TextBlock Note(string text) => new() { Text = text, FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Row(string label, params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Width = 220 });
        foreach (var c in controls) row.Children.Add(c);
        return row;
    }
}
