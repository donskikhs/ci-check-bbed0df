using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// «Отчёт о проблеме» и «Предложить улучшение» — как на Mac: описание, контакт, галочка «названия файлов»;
/// «Отправить» — автору в Telegram, «Сохранить отчёт» — файлом в «Загрузки». Само ничего не уходит.
/// </summary>
public sealed class ReportWindow : Window
{
    private readonly bool _idea;
    private readonly Func<DiagnosticReport.Options, Task<string>> _render;
    private readonly Func<string, string, Task> _sendIdea;
    private readonly Func<DiagnosticReport.Options, string, Task> _sendReport;
    private readonly bool _afterCrash;
    private readonly TextBox _description = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 140 };
    private readonly TextBox _contact = new();
    private readonly CheckBox _names = new() { Content = L.T("Включить названия треков и пути к файлам") };
    private readonly Button _send = new() { Content = L.T("Отправить"), IsDefault = true };
    private readonly Button _save = new() { Content = L.T("Сохранить отчёт") };
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    /// <param name="render">Собрать текст отчёта.</param>
    /// <param name="sendReport">Отправить отчёт (параметры, текст).</param>
    /// <param name="sendIdea">Отправить пожелание (текст, контакт).</param>
    public ReportWindow(bool idea, bool afterCrash, Func<DiagnosticReport.Options, Task<string>> render,
        Func<DiagnosticReport.Options, string, Task> sendReport, Func<string, string, Task> sendIdea)
    {
        _idea = idea;
        _afterCrash = afterCrash;
        _render = render;
        _sendReport = sendReport;
        _sendIdea = sendIdea;
        Title = idea ? L.T("Пожелание") : L.T("Отчёт о проблеме");
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _send.Classes.Add("accent");
        _send.IsEnabled = ReportBot.IsConfigured;
        _send.Click += async (_, _) => await SendAsync();
        _save.Click += async (_, _) => await SaveAsync();
        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close();
        _contact.PlaceholderText = L.T("Как с вами связаться: @ник в Telegram или почта (необязательно)");
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        if (afterCrash)
            panel.Children.Add(Note(L.T("В прошлый раз плеер завершился неожиданно. Отчёт поможет найти и исправить ошибку."), true));
        panel.Children.Add(Note(idea
            ? L.T("Что улучшить или добавить в плеер? Пожелание уйдёт автору (без журнала и списка музыки).")
            : L.T("Плеер соберёт журнал работы и сведения о системе и отправит их автору. Посмотреть отчёт можно, сохранив его в файл.")));
        panel.Children.Add(new TextBlock { Text = idea ? L.T("Пожелание") : L.T("Что случилось? (необязательно)") });
        panel.Children.Add(_description);
        panel.Children.Add(_contact);
        if (!idea)
        {
            panel.Children.Add(_names);
            panel.Children.Add(Note(L.T("Без этой галочки названия и пути заменяются условными метками.")));
        }
        panel.Children.Add(_status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (!idea) buttons.Children.Add(_save);
        buttons.Children.Add(cancel);
        buttons.Children.Add(_send);
        panel.Children.Add(buttons);
        Content = panel;
        Opened += (_, _) => _description.Focus();
    }

    private static TextBlock Note(string text, bool strong = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = strong ? 13 : 12,
        Foreground = strong ? Brushes.Orange : Brushes.Gray,
    };

    private DiagnosticReport.Options Options() =>
        new(_description.Text ?? "", _contact.Text ?? "", _names.IsChecked == true, _afterCrash);

    private async Task SendAsync()
    {
        if (_idea && string.IsNullOrWhiteSpace(_description.Text))
        {
            _status.Text = L.T("Напишите пожелание.");
            return;
        }
        _send.IsEnabled = _save.IsEnabled = false;
        _status.Foreground = Brushes.Gray;
        _status.Text = L.T("Отправка…");
        try
        {
            ReportSender.CheckInterval(AppState.Load().ReportLastSentAt, DateTimeOffset.Now);
            if (_idea) await _sendIdea(_description.Text ?? "", _contact.Text ?? "");
            else await _sendReport(Options(), await _render(Options()));
            AppState.Update(s => s with { ReportLastSentAt = DateTimeOffset.Now });
            AppLog.Info(_idea ? "Пожелание отправлено автору" : "Отчёт о проблеме отправлен автору");
            await MessageWindow.Show(this, Title ?? "", _idea ? L.T("Пожелание отправлено автору. Спасибо!") : L.T("Отчёт отправлен автору. Спасибо!"));
            Close();
        }
        catch (Exception ex) when (ex is ReportSender.SendException or HttpRequestException or TaskCanceledException)
        {
            AppLog.Warn($"Не отправлено: {ex.Message}");
            _status.Foreground = Brushes.Orange;
            _status.Text = ex is ReportSender.SendException ? ex.Message
                : L.F("Не удалось отправить отчёт: {0} Сохраните его в файл и пришлите автору сами.", ex.Message);
            _send.IsEnabled = _save.IsEnabled = true;
        }
    }

    private async Task SaveAsync()
    {
        try
        {
            var path = DiagnosticReport.Save(await _render(Options()), UpdateService.DownloadsFolder());
            AppLog.Info("Сохранён отчёт о проблеме");
            _status.Foreground = Brushes.Gray;
            _status.Text = L.F("Отчёт сохранён: {0}", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Foreground = Brushes.Orange;
            _status.Text = L.F("Не удалось сохранить отчёт: {0}", ex.Message);
        }
    }
}
