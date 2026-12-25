using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Окна подтверждения дона — перенос <c>DonorSheet</c> (Mac 1.1.10–1.1.12). Плеер работает и без подтверждения;
/// подтверждённым донам приходят обновления. Без входа в ВК из плеера: бот присылает код, ключ привязывается к компьютеру.
/// </summary>
public sealed class DonorWindow : Window
{
    public enum Mode { Welcome, Confirm, Update, Tester }

    private readonly DonorLicense _donor;
    private readonly Mode _mode;
    private readonly string _version;
    private readonly HttpClient _http;
    private readonly Func<string, string, Task> _sendKeyRequest;
    private readonly StackPanel _body = new() { Spacing = 12 };
    private readonly TextBox _code = new() { Width = 180, FontFamily = new FontFamily("Consolas, Menlo, monospace"), FontSize = 15 };
    private readonly TextBlock _message = new() { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap, FontSize = 12, TextAlignment = TextAlignment.Center };
    private bool _codeEntry;
    private bool _keyRequest;
    private bool _requestSent;

    /// <param name="acceptedFromLink">Окно открыто из-за ссылки или файла ключа: итог их приёма (false — не подошёл).</param>
    public DonorWindow(DonorLicense donor, Mode mode, HttpClient http, Func<string, string, Task> sendKeyRequest,
        string version = "", bool? acceptedFromLink = null)
    {
        _donor = donor;
        _mode = mode;
        _version = version;
        _http = http;
        _sendKeyRequest = sendKeyRequest;
        Title = L.T("Подтвердить, что вы дон");
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        Content = new Border { Padding = new Thickness(24), Child = _body };
        _codeEntry = mode is Mode.Confirm or Mode.Tester;
        if (acceptedFromLink == false)
        {
            _message.Text = L.T("Ключ не подошёл. Напишите боту сообщества «ключ» — он пришлёт код.");
            _codeEntry = true;
        }
        _code.PlaceholderText = L.T("Код из 6 знаков");
        _code.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) await CheckAsync(); };
        Build();
    }

    private static TextBlock Text(string text, double size = 13, bool bold = false, IBrush? color = null)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        };
        // Цвет — только если задан: Foreground = null делал заголовки невидимыми (снимок облака 01.12).
        if (color != null) block.Foreground = color;
        return block;
    }

    private static Button Link(string text, Action action)
    {
        var b = new Button { Content = text, Background = Brushes.Transparent, BorderThickness = new Thickness(0), FontSize = 12, Padding = new Thickness(4, 2) };
        b.Classes.Add("link");
        b.Click += (_, _) => action();
        return b;
    }

    private void Open(string url) => _ = Launcher.LaunchUriAsync(new Uri(url));

    private void Build()
    {
        // Поле кода и сообщение переживают пересборку окна — сначала их отцепить от прежних панелей.
        (_code.Parent as Panel)?.Children.Remove(_code);
        (_message.Parent as Panel)?.Children.Remove(_message);
        _body.Children.Clear();
        if (_donor.IsConfirmed)
        {
            _body.Children.Add(Text(L.T("Спасибо! Вы — дон сообщества"), 15, true));
            _body.Children.Add(Text(L.T("Подтверждение сохранено на этом компьютере. Обновления плеера будут приходить сами."), 13, color: Brushes.Gray));
            var done = new Button { Content = L.T("Готово"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Center };
            done.Classes.Add("accent");
            done.Click += (_, _) => Close();
            _body.Children.Add(done);
            return;
        }
        var (title, text) = _mode switch
        {
            Mode.Welcome => (L.T("DONSKIKH Media Player — плеер сообщества"),
                L.T("Плеер сделан для сообщества «ДОНСКИХ. DONSKIKH. ОТБИВКИ» и живёт его поддержкой. Это не подписка на плеер: он работает всегда и без интернета — и без подтверждения, и если вы перестанете быть доном. Подписка — на сообщество: доны получают обновления плеера, музыкальные паки и отбивки. Если вы уже дон — подтвердите, и обновления будут приходить сами.")),
            Mode.Tester => (L.T("Тестовая версия — только для донов"),
                L.T("Это закрытая проверка плеера для донов сообщества. Подтвердите, что вы дон: напишите боту сообщества «ключ» — он пришлёт код из 6 знаков. Подтвердить нужно один раз: ключ будет работать только на этом компьютере.")),
            Mode.Update => (L.F("Версия {0} — для донов", _version),
                L.F("Ваша версия {0} продолжает работать как раньше и не отключится. Обновления получают доны сообщества — подтвердите, если вы дон, или станьте им.", UpdateService.Version)),
            _ => (L.T("Подтвердить, что вы дон"),
                L.T("Напишите боту сообщества «ключ» — он пришлёт код из 6 знаков. Введите его здесь: ключ будет работать только на этом компьютере.")),
        };
        _body.Children.Add(Text(title, 15, true));
        _body.Children.Add(Text(text, 13, color: Brushes.Gray));
        if (_codeEntry)
        {
            var confirm = new Button { Content = L.T("Подтвердить") };
            confirm.Click += async (_, _) => await CheckAsync();
            _body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Children = { _code, confirm } });
            _body.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center,
                // Файл «Ключ дона» больше не предлагается: ключ без привязки к компьютеру не принимается (0.17.0).
                Children = { Link(L.T("Написать боту"), () => Open(DonorLicense.BotChatUrl)) },
            });
        }
        if (!string.IsNullOrEmpty(_message.Text)) _body.Children.Add(_message);
        var later = new Button { Content = _mode == Mode.Tester ? L.T("Выйти") : L.T("Позже"), IsCancel = true };
        later.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, Children = { later } };
        if (!_codeEntry)
        {
            var iam = new Button { Content = L.T("Я дон — подтвердить") };
            iam.Click += (_, _) => { _codeEntry = true; Build(); };
            buttons.Children.Add(iam);
        }
        var donut = new Button { Content = L.T("Стать доном") };
        donut.Classes.Add("accent");
        donut.Click += (_, _) => Open(AuthorChannel.DonutUrl);
        buttons.Children.Add(donut);
        _body.Children.Add(buttons);
        AddKeyRequest();
    }

    /// <summary>Для тех, у кого нет ВКонтакте или кто не может оплатить: заявка автору, он пришлёт код.</summary>
    private void AddKeyRequest()
    {
        if (!ReportBot.IsConfigured) return;
        if (_requestSent)
        {
            _body.Children.Add(Text(L.T("Заявка отправлена. Автор пришлёт код по вашему контакту — введите его здесь: «Я дон — подтвердить»."), 12, color: Brushes.Gray));
            return;
        }
        if (!_keyRequest)
        {
            _body.Children.Add(new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { Link(L.T("Нет ВКонтакте или не можете оплатить? Попросить ключ"), () => { _keyRequest = true; Build(); }) },
            });
            return;
        }
        var contact = new TextBox { PlaceholderText = L.T("Telegram, почта или телефон") };
        var note = new TextBox { PlaceholderText = L.T("Пара слов автору (необязательно)") };
        var error = new TextBlock { Foreground = Brushes.OrangeRed, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var send = new Button { Content = L.T("Отправить заявку"), IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Center };
        contact.TextChanged += (_, _) => send.IsEnabled = DonorLicense.IsUsableContact(contact.Text ?? "");
        send.Click += async (_, _) =>
        {
            send.IsEnabled = false;
            try
            {
                ReportSender.CheckInterval(AppState.Load().ReportLastSentAt, DateTimeOffset.Now);
                await _sendKeyRequest(contact.Text ?? "", note.Text ?? "");
                AppState.Update(s => s with { ReportLastSentAt = DateTimeOffset.Now });
                AppLog.Info("Заявка на ключ дона отправлена автору");
                _requestSent = true;
                Build();
            }
            catch (Exception ex) when (ex is ReportSender.SendException or HttpRequestException or TaskCanceledException)
            {
                error.Text = L.F("Не удалось отправить: {0}", ex.Message);
                send.IsEnabled = true;
            }
        };
        _body.Children.Add(new Separator());
        _body.Children.Add(Text(L.T("Напишите, как с вами связаться, — автор пришлёт код."), 12, color: Brushes.Gray));
        _body.Children.Add(contact);
        _body.Children.Add(note);
        _body.Children.Add(error);
        _body.Children.Add(send);
    }

    internal async Task CheckAsync()
    {
        _message.Text = "";
        var result = await _donor.ConfirmCodeAsync(_code.Text ?? "", _http);
        _message.Text = result switch
        {
            DonorLicense.ConfirmResult.Confirmed => "",
            DonorLicense.ConfirmResult.BadCode => L.T("Код — 6 латинских букв и цифр, например K7Q2MZ."),
            DonorLicense.ConfirmResult.NotFound => L.T("Такого кода нет или он устарел. Напишите боту сообщества «ключ» — он пришлёт новый."),
            DonorLicense.ConfirmResult.Network => L.T("Нет связи с ботом. Если включён VPN — выключите его на минуту и нажмите «Подтвердить» ещё раз."),
            _ => L.T("Бот прислал ключ, который не подошёл. Напишите автору."),
        };
        Build();
    }
}
