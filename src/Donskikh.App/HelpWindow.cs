using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Donskikh.App;

/// <summary>Справка с поиском — как <c>HelpView</c> на Mac, с сочетаниями клавиш Windows (F1).</summary>
public sealed class HelpWindow : Window
{
    internal static readonly (string Title, string Text)[] Topics =
    [
        ("Начало работы", "«Добавить папку» (+ у раздела «Папки») — выберите папку с музыкой. Плеер просканирует вложенные папки и прочитает теги. Файлы не копируются и не изменяются. Файлы и папки можно просто перетащить в окно из Проводника."),
        ("Открыть из Проводника", "Двойной щелчок по аудиофайлу (если плеер выбран основным) или «Открыть с помощью» — файл добавится в медиатеку и заиграет. Для папки в меню Проводника есть «Добавить в DONSKIKH Media Player»."),
        ("Плейлисты", "Перетащите треки или файлы из Проводника на плейлист. В обычном плейлисте порядок меняется перетаскиванием, работают Ctrl+C, Ctrl+X и Ctrl+V. Скопированные треки вставляются и в Проводник, Telegram, почту — файлами."),
        ("Умные плейлисты", "Задайте правила по названию, исполнителю, BPM, тональности, рейтингу, истории и анализу. Состав обновляется сам."),
        ("Закреплённые", "Щёлкните папку или плейлист правой кнопкой → «Закрепить вверху» — он появится в разделе «Закреплённые». Порядок — «Выше» и «Ниже»."),
        ("Обзор и альбомы", "«Обзор» — сводка медиатеки и недавно добавленные. «Альбомы» — сетка обложек: щелчок открывает альбом списком, двойной щелчок — играет."),
        ("Метки, петли и Beat Jump", "Панель над плеером: 1–8 — метки (hot cue). Щелчок по пустой ячейке — метка в текущем месте, по занятой — переход к ней (или клавиши 1–8); Shift+щелчок — удалить. «Нач.», «Кон.» и «Петля» — своя петля; 1–32 — петля на столько долей; стрелки — Beat Jump. Скрыть или показать панель — меню DJ → «Метки и петли». Метки на увеличенной волне и границы трека — правый щелчок по треку → «Границы и метки…»."),
        ("Две деки и автосведение", "Кнопка AUTO (Ctrl+Alt+A) включает автосведение: следующий трек готовится во второй деке и вступает переходом. Режим и длина перехода — в настройках автосведения (⋯)."),
        ("Эквалайзер и ReplayGain", "30-полосный эквалайзер — кнопка с ползунками. Пресеты можно сохранить, импортировать и экспортировать (файлы совместимы с Mac-версией). ReplayGain выравнивает громкость треков и не меняет файлы."),
        ("Звук", "Кнопка громкости: баланс и устройство вывода. У многоканальной карты можно выбрать пару каналов (1–2, 3–4…)."),
        ("Режимы воспроизведения", "«Меню» → «Не переходить к следующему треку»: доиграв трек, плеер остановится. Повтор и перемешивание — кнопки рядом с «Играть»."),
        ("Резервные копии и перенос", "Плеер раз в сутки сохраняет копию медиатеки; восстановить — «Меню» → «Резервные копии медиатеки…». Перенос на другой компьютер — «Меню» → «Перенос на другой компьютер». Музыка на диске не копируется: если там папка лежит по другому пути — правой кнопкой по папке → «Указать новое место папки…»."),
        ("Горячие клавиши", "Пробел — играть/пауза, Ctrl+→ / Ctrl+← — следующий/предыдущий, Ctrl+F — поиск, Enter — играть выбранный, Ctrl+Alt+A — автосведение, F1 — справка. Глобальные сочетания (работают в любой программе) — «Меню» → «Горячие клавиши…»."),
        ("Если файл не найден", "Подключите диск или верните файл, затем «Проверить папку». Плеер не удаляет отсутствующие записи сам — они собраны в разделе «Не найдены на диске»."),
        ("Статистика и история", "История записывает фактическое прослушивание. В статистике — периоды, время и часто включаемые треки; историю можно выгрузить в CSV."),
    ];

    private readonly StackPanel _list = new() { Spacing = 14 };
    private readonly TextBox _search = new() { PlaceholderText = L.T("Поиск по справке") };

    public HelpWindow()
    {
        Title = L.T("Справка DONSKIKH Media Player");
        Width = 720;
        Height = 600;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Background") ?? Brushes.Black;
        _search.TextChanged += (_, _) => Fill();
        var root = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(_search, Dock.Top);
        _search.Margin = new Thickness(0, 0, 0, 16);
        root.Children.Add(_search);
        root.Children.Add(new ScrollViewer { Content = _list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Content = root;
        Fill();
        Opened += (_, _) => _search.Focus();
    }

    internal int ShownTopics => _list.Children.Count;

    internal string Query { set => _search.Text = value; }

    /// <summary>Темы, где есть все слова запроса (в заголовке или тексте, без учёта регистра).</summary>
    internal static IEnumerable<(string Title, string Text)> Filter(string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Topics.Select(t => (L.T(t.Title), L.T(t.Text)))
            .Where(t => words.All(w => (t.Item1 + " " + t.Item2).Contains(w, StringComparison.CurrentCultureIgnoreCase)));
    }

    private void Fill()
    {
        _list.Children.Clear();
        var secondary = (IBrush?)Application.Current?.FindResource("TextSecondary") ?? Brushes.Gray;
        foreach (var (title, text) in Filter(_search.Text))
        {
            _list.Children.Add(new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = secondary },
                },
            });
        }
        if (_list.Children.Count == 0)
            _list.Children.Add(new TextBlock { Text = L.T("Ничего не найдено"), Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Center });
    }
}
