using Donskikh.Core.DJ;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace Donskikh.App;

/// <summary>Вызовы системы MIDI (Windows — WinMM): любой из них может застрять в драйвере устройства, поэтому зовёт их только поток <see cref="ControllerService"/>.</summary>
internal interface IMidiDriver
{
    IReadOnlyList<string> Inputs();
    /// <summary>Открыть вход и слушать; <c>Dispose</c> — закрыть.</summary>
    IDisposable Listen(string name, Action<MidiMessage> received);
    /// <summary>Выход, в имени которого есть <paramref name="part"/>; null — нет такого.</summary>
    IMidiOutput? OpenOutput(string part);
}

internal interface IMidiOutput : IDisposable
{
    void Send(IEnumerable<MidiMessage> messages);
}

/// <summary>Настоящие устройства — библиотека DryWetMIDI.</summary>
internal sealed class SystemMidiDriver : IMidiDriver
{
    public IReadOnlyList<string> Inputs() => InputDevice.GetAll().Select(d => d.Name).Distinct().ToList();

    public IDisposable Listen(string name, Action<MidiMessage> received)
    {
        var input = InputDevice.GetByName(name);
        input.EventReceived += (_, e) => { if (Convert(e.Event) is { } m) received(m); };
        try { input.StartEventsListening(); }
        catch (Exception) { input.Dispose(); throw; }
        return new Input(input);
    }

    public IMidiOutput? OpenOutput(string part)
    {
        var name = OutputDevice.GetAll().Select(d => d.Name).FirstOrDefault(n => n.Contains(part, StringComparison.OrdinalIgnoreCase));
        if (name == null) return null;
        var output = OutputDevice.GetByName(name);
        output.PrepareForEventsSending();
        return new Output(output);
    }

    private static MidiMessage? Convert(MidiEvent e) => e switch
    {
        NoteOnEvent on => new MidiMessage((byte)(0x90 | on.Channel), on.NoteNumber, on.Velocity),
        NoteOffEvent off => new MidiMessage((byte)(0x90 | off.Channel), off.NoteNumber, 0),
        ControlChangeEvent cc => new MidiMessage((byte)(0xB0 | cc.Channel), cc.ControlNumber, cc.ControlValue),
        _ => null,
    };

    private sealed class Input(InputDevice device) : IDisposable
    {
        public void Dispose()
        {
            try { device.StopEventsListening(); } finally { device.Dispose(); }
        }
    }

    private sealed class Output(OutputDevice device) : IMidiOutput
    {
        public void Send(IEnumerable<MidiMessage> messages)
        {
            foreach (var m in messages)
                device.SendEvent(new NoteOnEvent((SevenBitNumber)m.Data1, (SevenBitNumber)m.Data2) { Channel = (FourBitNumber)(m.Status & 0x0F) });
        }

        public void Dispose() => device.Dispose();
    }
}
