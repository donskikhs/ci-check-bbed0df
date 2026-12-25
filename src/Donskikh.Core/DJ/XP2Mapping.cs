namespace Donskikh.Core.DJ;

/// <summary>Сообщение MIDI 1.0 (три байта).</summary>
public readonly record struct MidiMessage(byte Status, byte Data1, byte Data2)
{
    public int Kind => Status & 0xF0;
    public int Channel => Status & 0x0F;
    /// <summary>Нажатие: нота с ненулевой скоростью (отпускание XP2 шлёт ту же ноту со скоростью 0).</summary>
    public bool IsPress => Kind == 0x90 && Data2 > 0;
}

/// <summary>Действие плеера, вызванное контроллером (как <c>ControllerAction</c> на Mac).</summary>
public abstract record ControllerAction
{
    public sealed record HotCue(int Slot) : ControllerAction;
    public sealed record DeleteHotCue(int Slot) : ControllerAction;
    public sealed record SavedLoop(int Slot) : ControllerAction;
    public sealed record DeleteSavedLoop(int Slot) : ControllerAction;
    /// <summary>Прыжок на Beats долей (знак — направление).</summary>
    public sealed record BeatJump(double Beats) : ControllerAction;
    /// <summary>Beat Jump на выбранный шаг (Mac 1.1.12: второй ряд пэдов HOT CUE).</summary>
    public sealed record BeatJumpBack : ControllerAction;
    public sealed record BeatJumpForward : ControllerAction;
    public sealed record BeatJumpSmaller : ControllerAction;
    public sealed record BeatJumpLarger : ControllerAction;
    /// <summary>Петля на Beats долей от текущего места.</summary>
    public sealed record BeatLoop(double Beats) : ControllerAction;
    /// <summary>«4 BEAT»: идёт петля — выйти, нет — петля на 4 доли.</summary>
    public sealed record AutoLoop : ControllerAction;
    public sealed record Reloop : ControllerAction;
    public sealed record LoopHalf : ControllerAction;
    public sealed record LoopDouble : ControllerAction;
    public sealed record LoopIn : ControllerAction;
    public sealed record LoopOut : ControllerAction;
    public sealed record ToggleAutomix : ControllerAction;
    public sealed record ToggleQuantize : ControllerAction;
    public sealed record ToggleMute : ControllerAction;
    /// <summary>Энкодер браузера: шаг по списку (+ вниз, − вверх).</summary>
    public sealed record Browse(int Steps) : ControllerAction;
    public sealed record PreviousTrack : ControllerAction;
    public sealed record Play : ControllerAction;
    public sealed record Pause : ControllerAction;
    public sealed record NextTrack : ControllerAction;
    /// <summary>Сенсорная полоса FX LEVEL: громкость 0…1.</summary>
    public sealed record Volume(double Value) : ControllerAction;
    /// <summary>Нажатие энкодера или LOAD: играть выбранный трек.</summary>
    public sealed record PlaySelected : ControllerAction;
}

/// <summary>
/// Раскладка Pioneer DDJ-XP2 — перенос <c>XP2Mapping.swift</c> (по таблице MIDI AlphaTheta, сверено с устройством
/// автора на Mac). Кнопки деки N — канал N−1; пэды деки N — канал 7+2(N−1), с SHIFT — следующий. Режим пэдов и
/// SHIFT учитывает сам контроллер (другая нота или канал). В плеере одна дорожка: все деки XP2 управляют текущим треком.
/// </summary>
public static class XP2Mapping
{
    /// <summary>Подстрока имени устройства (DDJ-XP2; XP1 — та же раскладка пэдов).</summary>
    public const string DeviceName = "DDJ-XP";
    public static readonly byte[] PadChannels = [7, 9, 11, 13];
    public static readonly double[] JumpBeats = [1, 2, 4, 8];
    public static readonly double[] LoopBeats = [0.25, 0.5, 1, 2, 4, 8, 16, 32];
    /// <summary>Верхний ряд пэдов HOT CUE: назад, играть, пауза, вперёд.</summary>
    public static readonly byte[] TransportNotes = [0x0C, 0x0D, 0x0E, 0x0F];
    /// <summary>Цвета пэдов управления: назад/вперёд — голубой, играть — зелёный, пауза — красный.</summary>
    public static readonly byte[] TransportColors = [17, 22, 41, 17];
    /// <summary>Второй ряд (ноты 8–11): Beat Jump назад, шаг меньше, шаг больше, вперёд (Mac 1.1.12).</summary>
    public static readonly byte[] BeatJumpNotes = [0x08, 0x09, 0x0A, 0x0B];
    /// <summary>Прыжки — белые (0x7F), шаг — оранжевый (33), как на Mac.</summary>
    public static readonly byte[] BeatJumpColors = [0x7F, 33, 33, 0x7F];

    public static ControllerAction? Action(MidiMessage m)
    {
        switch (m.Kind)
        {
            case 0xB0:
                // Полоса FX LEVEL: старший байт CC 0x02 на канале 5 (левая) или 6 (правая) — громкость.
                if (m.Channel is 4 or 5 && m.Data1 == 0x02) return new ControllerAction.Volume(m.Data2 / 127.0);
                // Энкодер браузера: 1…63 — вперёд, 65…127 — назад.
                if (m.Channel != 6 || m.Data1 != 0x40) return null;
                int value = m.Data2;
                if (value is 0 or 64) return null;
                return new ControllerAction.Browse(value < 64 ? value : value - 128);
            case 0x90:
                return m.IsPress ? NoteAction(m.Channel, m.Data1) : null;
            default:
                return null;
        }
    }

    private static ControllerAction? NoteAction(int channel, byte note)
    {
        if (channel <= 3) return DeckButton(note);
        if (channel == 6) return note is 0x41 or >= 0x46 and <= 0x49 ? new ControllerAction.PlaySelected() : null;
        if (PadChannels.Contains((byte)channel)) return Pad(note, shift: false);
        if (channel > 0 && PadChannels.Contains((byte)(channel - 1))) return Pad(note, shift: true);
        return null;
    }

    private static ControllerAction? DeckButton(byte note) => note switch
    {
        0x14 => new ControllerAction.AutoLoop(),
        0x50 => new ControllerAction.Reloop(),
        0x10 or 0x12 => new ControllerAction.LoopHalf(),
        0x11 or 0x13 => new ControllerAction.LoopDouble(),
        0x4C => new ControllerAction.LoopIn(),
        0x4D => new ControllerAction.LoopOut(),
        0x58 => new ControllerAction.ToggleAutomix(),
        0x35 => new ControllerAction.ToggleQuantize(),
        0x68 => new ControllerAction.ToggleMute(),
        _ => null,
    };

    /// <summary>
    /// Пэды — сетка 4×4, ноты снизу вверх (0–3 нижний ряд … 12–15 верхний). Метки читаются сверху вниз: в паре рядов
    /// верхний — 1–4, нижний — 5–8; переход нота ↔ позиция — смена рядов в паре.
    /// </summary>
    public static int HotCuePosition(byte note) => (note & 0x0F) ^ 4;
    public static byte HotCueNote(int position) => (byte)((position & 0x0F) ^ 4);

    private static ControllerAction? Pad(byte note, bool shift)
    {
        var index = note & 0x0F;
        switch (note & 0xF0)
        {
            case 0x00: // HOT CUE: верхний ряд — управление, второй — Beat Jump (с SHIFT — сохранённые петли 1–4), нижние два — метки 1–8
                var transport = Array.IndexOf(TransportNotes, (byte)(note & 0x0F));
                if (transport >= 0)
                    return transport switch
                    {
                        0 => new ControllerAction.PreviousTrack(), 1 => new ControllerAction.Play(),
                        2 => new ControllerAction.Pause(), _ => new ControllerAction.NextTrack(),
                    };
                if (index is >= 8 and <= 11)
                    return shift ? new ControllerAction.SavedLoop(index - 8) : (index - 8) switch
                    {
                        0 => new ControllerAction.BeatJumpBack(), 1 => new ControllerAction.BeatJumpSmaller(),
                        2 => new ControllerAction.BeatJumpLarger(), _ => new ControllerAction.BeatJumpForward(),
                    };
                var position = HotCuePosition(note);
                return shift ? new ControllerAction.DeleteHotCue(position) : new ControllerAction.HotCue(position);
            case 0x20: // BEAT JUMP
                if (shift) return null;
                var size = JumpBeats[index % 8 / 2] * (index < 8 ? 1 : 4);
                return new ControllerAction.BeatJump(index % 2 == 0 ? -size : size);
            case 0x60: // BEAT LOOP (SHIFT + BEAT JUMP)
                return shift ? null : new ControllerAction.BeatLoop(LoopBeats[index % 8]);
            default:
                return null;
        }
    }

    /// <summary>Что должно гореть на контроллере.</summary>
    public sealed record LightState(IReadOnlyDictionary<int, byte> HotCues, IReadOnlyDictionary<int, byte> SavedLoops,
        bool IsLooping, bool Automix, bool Quantize, bool Muted)
    {
        public static readonly LightState Off = new(new Dictionary<int, byte>(), new Dictionary<int, byte>(), false, false, false, false);
    }

    /// <summary>Сообщения подсветки: пэды HOT CUE всех четырёх дек и кнопки всех дек.</summary>
    public static List<MidiMessage> Lights(LightState state)
    {
        var result = new List<MidiMessage>();
        byte On(bool v) => (byte)(v ? 0x7F : 0x00);
        foreach (var channel in PadChannels)
        {
            for (var slot = 0; slot < 8; slot++)
                result.Add(new MidiMessage((byte)(0x90 | channel), HotCueNote(slot), state.HotCues.GetValueOrDefault(slot)));
            for (var i = 0; i < BeatJumpNotes.Length; i++)
                result.Add(new MidiMessage((byte)(0x90 | channel), BeatJumpNotes[i], BeatJumpColors[i]));
            for (var i = 0; i < TransportNotes.Length; i++)
                result.Add(new MidiMessage((byte)(0x90 | channel), TransportNotes[i], TransportColors[i]));
        }
        for (byte deck = 0; deck <= 3; deck++)
        {
            result.Add(new MidiMessage((byte)(0x90 | deck), 0x14, On(state.IsLooping)));
            result.Add(new MidiMessage((byte)(0x90 | deck), 0x50, On(state.IsLooping)));
            result.Add(new MidiMessage((byte)(0x90 | deck), 0x58, On(state.Automix)));
            result.Add(new MidiMessage((byte)(0x90 | deck), 0x35, On(state.Quantize)));
            result.Add(new MidiMessage((byte)(0x90 | deck), 0x68, On(state.Muted)));
        }
        return result;
    }

    /// <summary>Цвет пэда XP2 (1…64 — круг оттенков, сверено на устройстве автора) по цвету метки «RRGGBB»; серый — 0x7F.</summary>
    public static byte PadColor(string hex)
    {
        if (hex.Length != 6 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var value)) return 0x7F;
        double r = ((value >> 16) & 0xFF) / 255.0, g = ((value >> 8) & 0xFF) / 255.0, b = (value & 0xFF) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min;
        if (delta <= 0.08) return 0x7F;
        double hue = max == r ? 60 * ((g - b) / delta % 6) : max == g ? 60 * ((b - r) / delta + 2) : 60 * ((r - g) / delta + 4);
        if (hue < 0) hue += 360;
        (double Value, double Hue)[] anchors = [(1, 240), (9, 200), (17, 180), (25, 90), (33, 30), (41, 0), (49, -60), (57, -90), (65, -120)];
        var h = hue > 240 ? hue - 360 : hue;
        for (var i = 0; i + 1 < anchors.Length; i++)
        {
            var (lower, upper) = (anchors[i], anchors[i + 1]);
            if (h <= lower.Hue && h >= upper.Hue)
            {
                var t = (lower.Hue - h) / (lower.Hue - upper.Hue);
                var v = (int)Math.Round(lower.Value + t * (upper.Value - lower.Value), MidpointRounding.AwayFromZero);
                return (byte)Math.Clamp(v == 65 ? 1 : v, 1, 64);
            }
        }
        return 1;
    }

    /// <summary>Только изменившиеся сообщения (по адресу статус+нота); previous == null — все.</summary>
    public static List<MidiMessage> Changes(IReadOnlyList<MidiMessage>? previous, IReadOnlyList<MidiMessage> current)
    {
        if (previous == null) return [.. current];
        var old = new Dictionary<int, byte>();
        foreach (var m in previous) old[m.Status << 8 | m.Data1] = m.Data2;
        return current.Where(m => !old.TryGetValue(m.Status << 8 | m.Data1, out var v) || v != m.Data2).ToList();
    }
}
