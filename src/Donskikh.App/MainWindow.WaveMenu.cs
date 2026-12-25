using Avalonia.Controls;
using Donskikh.Core;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>Правый щелчок по волне в нижней панели: поставить метку здесь, перейти к метке, удалить метку.</summary>
public partial class MainWindow
{
    private void SetupWaveMenu() => Waveform.CueMenuRequested += ShowWaveMenu;

    /// <summary>Пункты меню для места на волне (0–1); пусто, если трек не загружен.</summary>
    internal ContextMenu? BuildWaveMenu(double fraction)
    {
        if (_player is not { } player || player.TrackTimeAt(fraction) is not { } time) return null;
        var menu = new ContextMenu();
        var set = new MenuItem { Header = L.T("Поставить метку здесь") };
        for (var slot = 0; slot < CuePoint.SlotCount; slot++)
        {
            var s = slot;
            var busy = player.Cue(CueKind.Hot, slot) != null;
            var item = new MenuItem { Header = busy ? L.F("{0} — переставить", slot + 1) : (slot + 1).ToString() };
            item.Click += (_, _) => player.SetHotCue(s, time);
            set.Items.Add(item);
        }
        menu.Items.Add(set);
        var hot = player.Cues.Where(c => c.Kind == CueKind.Hot).OrderBy(c => c.Slot).ToList();
        if (hot.Count > 0)
        {
            var go = new MenuItem { Header = L.T("Перейти к метке") };
            var delete = new MenuItem { Header = L.T("Удалить метку") };
            foreach (var cue in hot)
            {
                var s = cue.Slot;
                var title = string.IsNullOrWhiteSpace(cue.Name) ? (s + 1).ToString() : $"{s + 1} — {cue.Name}";
                var goItem = new MenuItem { Header = title };
                goItem.Click += (_, _) => player.JumpToHotCue(s);
                go.Items.Add(goItem);
                var delItem = new MenuItem { Header = title };
                delItem.Click += (_, _) => player.DeleteCue(CueKind.Hot, s);
                delete.Items.Add(delItem);
            }
            menu.Items.Add(go);
            menu.Items.Add(new Separator());
            menu.Items.Add(delete);
        }
        return menu;
    }

    private void ShowWaveMenu(double fraction)
    {
        if (BuildWaveMenu(fraction) is not { } menu) return;
        menu.Open(Waveform);
    }
}
