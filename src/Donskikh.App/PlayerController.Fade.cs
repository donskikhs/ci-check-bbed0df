using System.Globalization;
using Donskikh.Core;
using Donskikh.Core.Mixing;

namespace Donskikh.App;

/// <summary>
/// Кнопка «Фейд» (просьба тестера 28.12.2026): играющий трек плавно затихает и останавливается, как по «Остановить», — следующий
/// не вступает. Повторное нажатие, пока трек затихает, возвращает звук.
/// </summary>
public sealed partial class PlayerController
{
    private const string KeyFadeSeconds = "win.fadeSeconds", KeyFadeKind = "win.fadeKind";
    private int _fadeSeconds = FadeCurves.DefaultSeconds;
    private FadeKind _fadeKind;

    public bool IsFading => _service.FadeProgress != null;

    public int FadeSeconds
    {
        get => _fadeSeconds;
        set
        {
            if (_fadeSeconds == value || !FadeCurves.SecondsOptions.Contains(value)) return;
            _fadeSeconds = value;
            Persist(KeyFadeSeconds, value.ToString(CultureInfo.InvariantCulture));
            Changed?.Invoke();
        }
    }

    public FadeKind FadeKind
    {
        get => _fadeKind;
        set
        {
            if (_fadeKind == value) return;
            _fadeKind = value;
            Persist(KeyFadeKind, value.ToString());
            Changed?.Invoke();
        }
    }

    private void LoadFadeSettings(string? seconds, string? kind)
    {
        if (int.TryParse(seconds, CultureInfo.InvariantCulture, out var s) && FadeCurves.SecondsOptions.Contains(s)) _fadeSeconds = s;
        if (Enum.TryParse<FadeKind>(kind, out var k) && Enum.IsDefined(k)) _fadeKind = k;
    }

    /// <summary>Заглушить плавно; уже затихает — вернуть звук; не играет — ничего.</summary>
    public void ToggleFade()
    {
        using var uiStep = UiSteps.Enter("Фейд");
        if (IsFading) { CancelFade(); return; }
        if (!IsPlaying) return;
        // Подготовленный переход и заранее открытый следующий трек больше не нужны; идущее сведение затихает целиком.
        _manualAfterTransition = null;
        if (_service.TransitionProgress == null) CancelPreparedMix();
        var beat = LoadedTrack is { Analysis.Bpm: > 0 and var bpm } ? 60 / bpm : 0;
        _service.StartFade(_fadeKind, _fadeSeconds, beat);
        PrepareNext();
        AppLog.Info($"Фейд: {_fadeKind}, {_fadeSeconds} с");
        Changed?.Invoke();
    }

    private void CancelFade()
    {
        if (!IsFading) return;
        _service.CancelFade();
        AppLog.Info("Фейд отменён");
        PrepareNext();
        Changed?.Invoke();
    }

    /// <summary>Продолжить после паузы. Пауза была посреди фейда — он забыт, и следующий трек снова открывается заранее.</summary>
    private void ResumeSound()
    {
        var faded = IsFading;
        _service.Play();
        if (faded) PrepareNext();
    }

    private void OnFadeReached()
    {
        // Пока сообщение шло, фейд могли отменить или включить другой трек.
        if (_disposed || _service.FadeProgress is not >= 1) return;
        Stop();
    }
}
