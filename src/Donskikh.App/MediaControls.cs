using Donskikh.Core;
namespace Donskikh.App;

/// <summary>
/// Системная панель медиа Windows (SMTC) — как «Сейчас играет» на Mac (<c>NowPlayingService</c>): название,
/// исполнитель и обложка во всплывающей панели громкости и на экране блокировки; медиаклавиши клавиатуры и
/// наушников приходят сюда. Работает в сборке для Windows 10+; на других системах ничего не делает.
/// </summary>
public sealed class MediaControls : IDisposable
{
    public enum Button { Play, Pause, Next, Previous, Stop }

#if WINDOWS
    private readonly Windows.Media.Playback.MediaPlayer? _player;
    private readonly Windows.Media.SystemMediaTransportControls? _smtc;
#endif

    public MediaControls(Action<Button> onButton)
    {
#if WINDOWS
        try
        {
            // У настольной программы нет своего окна UWP: панель берётся у системного проигрывателя без звука,
            // его собственные кнопки выключены — команды приходят к нам.
            _player = new Windows.Media.Playback.MediaPlayer();
            _player.CommandManager.IsEnabled = false;
            _smtc = _player.SystemMediaTransportControls;
            _smtc.IsPlayEnabled = _smtc.IsPauseEnabled = _smtc.IsNextEnabled = _smtc.IsPreviousEnabled = _smtc.IsStopEnabled = true;
            _smtc.ButtonPressed += (_, e) =>
            {
                Button? button = e.Button switch
                {
                    Windows.Media.SystemMediaTransportControlsButton.Play => Button.Play,
                    Windows.Media.SystemMediaTransportControlsButton.Pause => Button.Pause,
                    Windows.Media.SystemMediaTransportControlsButton.Next => Button.Next,
                    Windows.Media.SystemMediaTransportControlsButton.Previous => Button.Previous,
                    Windows.Media.SystemMediaTransportControlsButton.Stop => Button.Stop,
                    _ => null,
                };
                if (button is { } b) onButton(b);
            };
            Core.AppLog.Info("Системная панель медиа (SMTC) подключена");
        }
        catch (Exception ex) { Core.AppLog.Warn($"Системная панель медиа недоступна: {ex.Message}"); }
#endif
    }

    /// <summary>Включены ли медиаклавиши и панель (настройка «Медиаклавиши»).</summary>
    public bool IsEnabled
    {
        set
        {
#if WINDOWS
            if (_smtc != null) _smtc.IsEnabled = value;
#endif
        }
    }

    /// <summary>Что играет сейчас; <paramref name="artwork"/> — байты обложки (JPEG/PNG) или null.</summary>
    public void Update(string? title, string? artist, string? album, byte[]? artwork, bool playing, bool loaded)
    {
        using var uiStep = UiSteps.Enter("Системная панель медиа");
#if WINDOWS
        if (_smtc == null) return;
        try
        {
            _smtc.PlaybackStatus = !loaded ? Windows.Media.MediaPlaybackStatus.Stopped
                : playing ? Windows.Media.MediaPlaybackStatus.Playing : Windows.Media.MediaPlaybackStatus.Paused;
            var updater = _smtc.DisplayUpdater;
            updater.Type = Windows.Media.MediaPlaybackType.Music;
            updater.MusicProperties.Title = title ?? "";
            updater.MusicProperties.Artist = artist ?? "";
            updater.MusicProperties.AlbumTitle = album ?? "";
            if (artwork is { Length: > 0 })
            {
                var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                using (var writer = new Windows.Storage.Streams.DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(artwork);
                    writer.StoreAsync().AsTask().Wait(1000);
                    writer.DetachStream();
                }
                updater.Thumbnail = Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(stream);
            }
            else updater.Thumbnail = null;
            updater.Update();
        }
        catch (Exception ex) { Core.AppLog.Warn($"Системная панель медиа: {ex.Message}"); }
#endif
    }

    public void Dispose()
    {
#if WINDOWS
        _player?.Dispose();
#endif
    }
}
