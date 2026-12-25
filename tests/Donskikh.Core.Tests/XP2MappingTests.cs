using Donskikh.Core.DJ;
using A = Donskikh.Core.DJ.ControllerAction;

namespace Donskikh.Core.Tests;

/// <summary>Раскладка Pioneer DDJ-XP2 — перенос Controller110Tests с Mac.</summary>
public class XP2MappingTests
{
    private static ControllerAction? Press(int status, int note) => XP2Mapping.Action(new MidiMessage((byte)status, (byte)note, 0x7F));

    [Fact]
    public void PadsHotCuesAndSavedLoopsOnAllDecks()
    {
        foreach (var channel in new[] { 0x97, 0x99, 0x9B, 0x9D })
        {
            Assert.Equal(new A.HotCue(0), Press(channel, 0x04));
            Assert.Equal(new A.HotCue(3), Press(channel, 0x07));
            Assert.Equal(new A.HotCue(4), Press(channel, 0x00));
            Assert.Equal(new A.HotCue(7), Press(channel, 0x03));
            Assert.Equal(new A.PreviousTrack(), Press(channel, 0x0C));
            Assert.Equal(new A.Play(), Press(channel, 0x0D));
            Assert.Equal(new A.Pause(), Press(channel, 0x0E));
            Assert.Equal(new A.NextTrack(), Press(channel, 0x0F));
            // Второй ряд — Beat Jump (Mac 1.1.12): назад, меньше, больше, вперёд; с SHIFT — сохранённые петли 1–4.
            Assert.Equal(new A.BeatJumpBack(), Press(channel, 0x08));
            Assert.Equal(new A.BeatJumpSmaller(), Press(channel, 0x09));
            Assert.Equal(new A.BeatJumpLarger(), Press(channel, 0x0A));
            Assert.Equal(new A.BeatJumpForward(), Press(channel, 0x0B));
            Assert.Equal(new A.DeleteHotCue(2), Press(channel + 1, 0x06));
            Assert.Equal(new A.SavedLoop(2), Press(channel + 1, 0x0A));
        }
    }

    [Fact]
    public void ReleaseIgnored()
    {
        Assert.Null(XP2Mapping.Action(new MidiMessage(0x97, 0x00, 0x00)));
        Assert.Null(XP2Mapping.Action(new MidiMessage(0x87, 0x00, 0x40)));
    }

    [Fact]
    public void BeatJumpAndBeatLoopPads()
    {
        Assert.Equal(new A.BeatJump(-1), Press(0x97, 0x20));
        Assert.Equal(new A.BeatJump(1), Press(0x97, 0x21));
        Assert.Equal(new A.BeatJump(-8), Press(0x97, 0x26));
        Assert.Equal(new A.BeatJump(8), Press(0x97, 0x27));
        Assert.Equal(new A.BeatJump(-4), Press(0x97, 0x28));
        Assert.Equal(new A.BeatJump(32), Press(0x97, 0x2F));
        Assert.Equal(new A.BeatLoop(0.25), Press(0x97, 0x60));
        Assert.Equal(new A.BeatLoop(32), Press(0x97, 0x67));
        Assert.Equal(new A.BeatLoop(4), Press(0x97, 0x6C));
        Assert.Null(Press(0x97, 0x10));
        Assert.Null(Press(0x97, 0x30));
    }

    [Fact]
    public void DeckButtonsOnEveryDeck()
    {
        foreach (var status in new[] { 0x90, 0x91, 0x92, 0x93 })
        {
            Assert.Equal(new A.AutoLoop(), Press(status, 0x14));
            Assert.Equal(new A.Reloop(), Press(status, 0x50));
            Assert.Equal(new A.LoopHalf(), Press(status, 0x12));
            Assert.Equal(new A.LoopDouble(), Press(status, 0x13));
            Assert.Equal(new A.LoopHalf(), Press(status, 0x10));
            Assert.Equal(new A.LoopDouble(), Press(status, 0x11));
            Assert.Equal(new A.LoopIn(), Press(status, 0x4C));
            Assert.Equal(new A.LoopOut(), Press(status, 0x4D));
            Assert.Equal(new A.ToggleAutomix(), Press(status, 0x58));
            Assert.Equal(new A.ToggleQuantize(), Press(status, 0x35));
            Assert.Equal(new A.ToggleMute(), Press(status, 0x68));
        }
        Assert.Null(Press(0x90, 0x1B));
        Assert.Null(Press(0x96, 0x40));
    }

    [Fact]
    public void FXLevelStripIsVolumeAndEncoderBrowses()
    {
        Assert.Equal(new A.Volume(1), XP2Mapping.Action(new MidiMessage(0xB4, 0x02, 127)));
        Assert.Equal(new A.Volume(0), XP2Mapping.Action(new MidiMessage(0xB4, 0x02, 0)));
        Assert.Equal(new A.Volume(64.0 / 127), XP2Mapping.Action(new MidiMessage(0xB5, 0x02, 64)));
        Assert.Null(XP2Mapping.Action(new MidiMessage(0xB4, 0x22, 10)));
        Assert.Equal(new A.Browse(1), XP2Mapping.Action(new MidiMessage(0xB6, 0x40, 0x01)));
        Assert.Equal(new A.Browse(-1), XP2Mapping.Action(new MidiMessage(0xB6, 0x40, 0x7F)));
        Assert.Equal(new A.Browse(3), XP2Mapping.Action(new MidiMessage(0xB6, 0x40, 0x03)));
        Assert.Equal(new A.PlaySelected(), Press(0x96, 0x41));
        Assert.Equal(new A.PlaySelected(), Press(0x96, 0x46));
        Assert.Equal(new A.PlaySelected(), Press(0x96, 0x47));
    }

    [Fact]
    public void LightsAndChanges()
    {
        var state = new XP2Mapping.LightState(new Dictionary<int, byte> { [0] = 41, [6] = 25 }, new Dictionary<int, byte> { [1] = 17 }, true, true, false, false);
        var lights = XP2Mapping.Lights(state);
        Assert.Contains(new MidiMessage(0x97, 0x04, 41), lights);
        Assert.Contains(new MidiMessage(0x99, 0x02, 25), lights);
        Assert.Contains(new MidiMessage(0x97, 0x05, 0x00), lights);
        Assert.Contains(new MidiMessage(0x97, 0x08, 0x7F), lights); // прыжки — белые
        Assert.Contains(new MidiMessage(0x97, 0x09, 33), lights);   // шаг — оранжевый
        Assert.Contains(new MidiMessage(0x97, 0x0D, 22), lights);
        Assert.Contains(new MidiMessage(0x99, 0x0E, 41), lights);
        for (var p = 0; p < 8; p++) Assert.Equal(p, XP2Mapping.HotCuePosition(XP2Mapping.HotCueNote(p)));
        Assert.Contains(new MidiMessage(0x90, 0x58, 0x7F), lights);
        Assert.Equal(lights.Count, XP2Mapping.Changes(null, lights).Count);
        Assert.Empty(XP2Mapping.Changes(lights, lights));
        var fewer = XP2Mapping.Lights(state with { HotCues = new Dictionary<int, byte> { [0] = 41 } });
        Assert.Equal(4, XP2Mapping.Changes(lights, fewer).Count);
    }

    [Fact]
    public void PadColorsFollowDeviceHueWheel()
    {
        Assert.Equal(1, XP2Mapping.PadColor("0000FF"));
        Assert.Equal(17, XP2Mapping.PadColor("00FFFF"));
        Assert.Equal(33, XP2Mapping.PadColor("FF8000"));
        Assert.Equal(41, XP2Mapping.PadColor("FF0000"));
        Assert.Equal(49, XP2Mapping.PadColor("FF00FF"));
        Assert.Equal(57, XP2Mapping.PadColor("8000FF"));
        Assert.Equal(41, XP2Mapping.PadColor("CC0000"));
        Assert.Equal(22, XP2Mapping.PadColor("00CC00"));
        Assert.Equal([41, 32, 1, 29, 22, 49, 17, 54], CuePoint.DefaultColors.Select(XP2Mapping.PadColor).Select(b => (int)b));
        Assert.Equal(0x7F, XP2Mapping.PadColor("808080"));
        Assert.Equal(0x7F, XP2Mapping.PadColor("zz"));
    }
}

/// <summary>Свои назначения MIDI — перенос Mac 1.1.12–1.1.13 (MIDIUserMapping, Codex 61.4).</summary>
public sealed class UserMidiMappingTests
{
    [Fact]
    public void MacJsonRoundTripKeepsUnknownActions()
    {
        const string mac = """{"bindings":{"playPause":{"device":"Launchpad","sourceID":12,"kind":144,"channel":0,"number":36},"futureAction":{"device":"X","kind":176,"channel":1,"number":7}}}""";
        var map = UserMidiMapping.FromJson(mac);
        Assert.Equal(new MidiBinding("Launchpad", 0x90, 0, 36), map.Bindings[AssignableAction.PlayPause]);
        var again = map.ToJson();
        Assert.Contains("futureAction", again);
        Assert.Contains("\"playPause\"", again);
        Assert.Equal(map.Bindings[AssignableAction.PlayPause], UserMidiMapping.FromJson(again).Bindings[AssignableAction.PlayPause]);
        Assert.Empty(UserMidiMapping.FromJson("не json").Bindings);
    }

    [Fact]
    public void AssignMovesControlAndActionsFollowMessages()
    {
        var map = new UserMidiMapping();
        var pad = new MidiBinding("Pad", 0x90, 0, 36);
        map.Assign(pad, AssignableAction.HotCue1);
        map.Assign(pad, AssignableAction.HotCue2);
        Assert.False(map.Bindings.ContainsKey(AssignableAction.HotCue1));
        var press = new MidiMessage(0x90, 36, 100);
        Assert.Equal(AssignableAction.HotCue2, map.Match(press, "Pad")!.Value.Action);
        Assert.Null(map.Match(press, "Другой"));
        Assert.Equal(new ControllerAction.HotCue(1), AssignableAction.HotCue2.ToControllerAction(press));
        Assert.Null(AssignableAction.HotCue2.ToControllerAction(new MidiMessage(0x90, 36, 0)));        // отпускание
        Assert.Equal(new ControllerAction.Volume(1), AssignableAction.Volume.ToControllerAction(new MidiMessage(0xB0, 7, 127)));
        Assert.Equal(new ControllerAction.Browse(-2), AssignableAction.Browse.ToControllerAction(new MidiMessage(0xB0, 9, 126)));
        Assert.Equal(new ControllerAction.Browse(3), AssignableAction.Browse.ToControllerAction(new MidiMessage(0xB0, 9, 3)));
        Assert.Null(AssignableAction.Browse.ToControllerAction(new MidiMessage(0xB0, 9, 64)));
        Assert.Equal(new ControllerAction.BeatJumpLarger(), AssignableAction.BeatJumpLarger.ToControllerAction(new MidiMessage(0xB0, 1, 100)));
        Assert.Equal(33, Enum.GetValues<AssignableAction>().Length); // те же 33, что у Mac
    }
}
