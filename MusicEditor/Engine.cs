using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Srui;
using Srui.Audio;

namespace Lightspeed.MusicEditor;

/// <summary>A note as the engine plays it: where it starts and how long
/// it lasts, in quarter notes from the start of what is played, its
/// pitch in semitones as MIDI counts keys (it may fall between them),
/// and how hard it is struck, 0 to 1.</summary>
public readonly record struct EngineNote(double Start, double Length, float Pitch, float Velocity);

/// <summary>A key of the MIDI keyboard going down, or coming up
/// (velocity 0): the beat that was being heard when it did.</summary>
public readonly record struct KeyEvent(double Beat, int Key, float Velocity, bool Playing);

/// <summary>What makes the sound: strips, buses and sends, the notes of
/// each track, and the transport. CalmDAW in the program; the tests
/// have one that writes down what it was asked. A strip is a number the
/// engine gives; 0 is the master.</summary>
public interface IEngine : IDisposable
{
    int AddStrip(bool bus);
    void RemoveStrip(int strip);
    void SetGain(int strip, float gain);
    void SetPan(int strip, float pan);
    void SetMute(int strip, bool mute);

    /// <summary>Whether a strip's effect is passed over.</summary>
    void SetBypass(int strip, bool bypass);

    /// <summary>Where a strip's output goes: a strip, or -1 for nowhere
    /// but its sends. Null, or why not.</summary>
    string? SetOutput(int strip, int to);

    /// <summary>A send to an input of another strip, 0 its main input
    /// and 1 to 3 its sidechains; a gain of 0 takes it away.</summary>
    string? SetSend(int strip, int to, int port, float gain);

    /// <summary>The strip played by hand, heard at once; -1 for none.</summary>
    void SetLive(int strip);
    void SetQuickMonitoring(bool on);

    /// <summary>A CLAP plugin as a strip's instrument or effect, with
    /// the state it was saved with. Null, or why it could not be.</summary>
    string? LoadPlugin(int strip, bool effect, string path, string id, byte[]? state);
    void ClearPlugin(int strip, bool effect);
    byte[]? PluginState(int strip, bool effect);
    void SetStripName(int strip, string name);

    /// <summary>An automation lane of a strip, in place of the one it
    /// had for that target; no points takes it away. The target is 0
    /// the fader, as a gain; 1 the pan; 2 the parameter
    /// <paramref name="param"/> of its instrument; 3 one of its
    /// effect's. A point's shape is how the lane gets from it to the
    /// next: 0 holding, 1 straight, 2 slowly at first, 3 slowly at the end.</summary>
    void SetLane(int strip, int target, uint param, IReadOnlyList<(double Beat, double Value, int Shape)> points);

    /// <summary>The parameter of that name among those a strip's plugin
    /// shows, with the least and most it goes to; null where it shows none.</summary>
    (uint Id, double Min, double Max)? FindParam(int strip, bool effect, string name);

    /// <summary>A parameter's value as its plugin words it, "1000 Hz".</summary>
    string? ParamText(int strip, bool effect, uint id, double value);

    /// <summary>The value a parameter has for words typed.</summary>
    double? ParseParam(int strip, bool effect, uint id, string text);
    double? ParamValue(int strip, bool effect, uint id);

    void SetNotes(int strip, IReadOnlyList<EngineNote> notes);
    void SetTempo(IReadOnlyList<(double Beat, double Bpm)> points);
    void SetBars(IReadOnlyList<(double Start, double Length)> bars);
    /// <summary>The metronome's clicks, each its beat and its kind: 0 a
    /// division of a beat, 1 a beat, 2 the first beat of a bar.</summary>
    void SetClicks(IReadOnlyList<(double Beat, int Kind)> clicks);
    void SetClickGain(float gain);

    void Play(double beat, double countIn);
    void Stop();
    bool Playing { get; }

    /// <summary>The beat being heard.</summary>
    double Beat { get; }

    void NoteOn(int strip, uint id, float pitch, float velocity);
    void NoteOff(int strip, uint id, float pitch);

    /// <summary>What the engine needs done on the app's thread, every
    /// few milliseconds. True when a plugin's own state changed, as
    /// when its patch was edited.</summary>
    bool Tick();

    /// <summary>Renders to a WAV file. Called from a worker; returns
    /// when the file is written. Null, or why it was not.</summary>
    string? Bounce(string path, double from, double to, double tail);

    IReadOnlyList<string> MidiInputs();

    /// <summary>Opens a MIDI input by name, the first where the name is
    /// empty. Null, or why not.</summary>
    string? OpenMidi(string name);
    void CloseMidi();
    IReadOnlyList<KeyEvent> TakeKeys();
}

/// <summary>CalmDAW, the native engine, heard through the shell's sound
/// device: SRUI is handed the engine's own read function, so nothing of
/// this program runs on the audio thread.</summary>
public sealed unsafe class CalmDawEngine : IEngine
{
    private const string Lib = "calmdaw";

    /// <summary>CalmDAW's library as cargo names it, carried beside the
    /// assembly: calmdaw.dll on Windows, libcalmdaw.dylib on the Mac.</summary>
    public static string LibraryFileName =>
        OperatingSystem.IsWindows() ? "calmdaw.dll" : OperatingSystem.IsMacOS() ? "libcalmdaw.dylib" : "libcalmdaw.so";
    private static IntPtr _library;
    private static readonly object Loading = new();

    private readonly SoundManager? _audio;
    private IntPtr _daw;
    private Sound? _sound;

    [StructLayout(LayoutKind.Sequential)]
    private struct CNote
    {
        public double Start, Length;
        public float Pitch, Velocity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CPair
    {
        public double First, Second;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CClick
    {
        public double Beat;
        public int Kind;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CPoint
    {
        public double Beat, Value;
        public int Shape;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CKey
    {
        public double Beat;
        public int Key;
        public float Velocity;
        public int Playing;
    }

    [DllImport(Lib)] private static extern IntPtr calmdaw_new(double sampleRate);
    [DllImport(Lib)] private static extern void calmdaw_free(IntPtr daw);
    [DllImport(Lib)] private static extern IntPtr calmdaw_last_error(IntPtr daw);
    [DllImport(Lib)] private static extern int calmdaw_strip_add(IntPtr daw, int kind);
    [DllImport(Lib)] private static extern int calmdaw_strip_remove(IntPtr daw, int strip);
    [DllImport(Lib)] private static extern int calmdaw_strip_output(IntPtr daw, int strip, int to);
    [DllImport(Lib)] private static extern int calmdaw_strip_send(IntPtr daw, int strip, int to, int port, float gain);
    [DllImport(Lib)] private static extern int calmdaw_strip_gain(IntPtr daw, int strip, float gain);
    [DllImport(Lib)] private static extern int calmdaw_strip_pan(IntPtr daw, int strip, float pan);
    [DllImport(Lib)] private static extern int calmdaw_strip_mute(IntPtr daw, int strip, int mute);
    [DllImport(Lib)] private static extern int calmdaw_strip_bypass(IntPtr daw, int strip, int bypass);
    [DllImport(Lib)] private static extern int calmdaw_set_live(IntPtr daw, int strip);
    [DllImport(Lib)] private static extern void calmdaw_set_quick_monitoring(IntPtr daw, int on);
    [DllImport(Lib)] private static extern int calmdaw_plugin_load(IntPtr daw, int strip, int slot, byte* path, byte* id, byte* state, nuint length);
    [DllImport(Lib)] private static extern int calmdaw_plugin_clear(IntPtr daw, int strip, int slot);
    [DllImport(Lib)] private static extern int calmdaw_plugin_state(IntPtr daw, int strip, int slot, byte** bytes, nuint* length);
    [DllImport(Lib)] private static extern void calmdaw_bytes_free(byte* bytes, nuint length);
    [DllImport(Lib)] private static extern void calmdaw_strip_name(IntPtr daw, int strip, byte* name);
    [DllImport(Lib)] private static extern int calmdaw_tick(IntPtr daw);
    [DllImport(Lib)] private static extern int calmdaw_strip_lane(IntPtr daw, int strip, int target, uint param, CPoint* points, nuint count);
    [DllImport(Lib)] private static extern int calmdaw_param_named(IntPtr daw, int strip, int slot, byte* name, uint* id, double* min, double* max);
    [DllImport(Lib)] private static extern int calmdaw_param_text(IntPtr daw, int strip, int slot, uint id, double value, byte* text, nuint room);
    [DllImport(Lib)] private static extern int calmdaw_param_parse(IntPtr daw, int strip, int slot, uint id, byte* text, double* value);
    [DllImport(Lib)] private static extern int calmdaw_param_value(IntPtr daw, int strip, int slot, uint id, double* value);
    [DllImport(Lib)] private static extern int calmdaw_set_notes(IntPtr daw, int strip, CNote* notes, nuint count);
    [DllImport(Lib)] private static extern void calmdaw_set_tempo(IntPtr daw, CPair* points, nuint count);
    [DllImport(Lib)] private static extern void calmdaw_set_bars(IntPtr daw, CPair* bars, nuint count);
    [DllImport(Lib)] private static extern void calmdaw_set_clicks(IntPtr daw, CClick* clicks, nuint count);
    [DllImport(Lib)] private static extern void calmdaw_click_gain(IntPtr daw, float gain);
    [DllImport(Lib)] private static extern void calmdaw_play(IntPtr daw, double beat, double countIn);
    [DllImport(Lib)] private static extern void calmdaw_stop(IntPtr daw);
    [DllImport(Lib)] private static extern int calmdaw_playing(IntPtr daw);
    [DllImport(Lib)] private static extern double calmdaw_beat(IntPtr daw);
    [DllImport(Lib)] private static extern int calmdaw_note_on(IntPtr daw, int strip, uint id, float pitch, float velocity);
    [DllImport(Lib)] private static extern int calmdaw_note_off(IntPtr daw, int strip, uint id, float pitch);
    [DllImport(Lib)] private static extern void calmdaw_set_output_latency(IntPtr daw, uint frames);
    [DllImport(Lib)] private static extern int calmdaw_bounce(IntPtr daw, byte* path, double from, double to, double tail);
    [DllImport(Lib)] private static extern int calmdaw_midi_inputs(IntPtr daw, byte* names, nuint room);
    [DllImport(Lib)] private static extern int calmdaw_midi_open(IntPtr daw, byte* name);
    [DllImport(Lib)] private static extern void calmdaw_midi_close(IntPtr daw);
    [DllImport(Lib)] private static extern int calmdaw_midi_keys(IntPtr daw, CKey* keys, nuint room);

    /// <summary>The library sits beside this assembly, and is loaded
    /// from there once and kept for the life of the process: the sound
    /// device calls into it, so it is never unloaded.</summary>
    private static void EnsureLoaded()
    {
        lock (Loading)
        {
            if (_library != IntPtr.Zero)
                return;
            var assembly = typeof(CalmDawEngine).Assembly;
            var folder = Path.GetDirectoryName(assembly.Location) ?? AppContext.BaseDirectory;
            _library = NativeLibrary.Load(Path.Combine(folder, LibraryFileName));
            NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == Lib ? _library : IntPtr.Zero);
        }
    }

    /// <summary>The engine, heard through the app's sound device. Throws
    /// where the library or the device cannot be had; the caller then
    /// goes without sound.</summary>
    public CalmDawEngine(SruiApp app)
    {
        EnsureLoaded();
        _audio = app.Audio;
        _daw = calmdaw_new(_audio.SampleRate);
        if (_daw == IntPtr.Zero)
            throw new InvalidOperationException("The sound engine did not start.");
        Hear();
    }

    /// <summary>The engine with no device: nothing is heard, and
    /// <see cref="Bounce"/> writes what would be. For tests, which have
    /// no sound card to ask.</summary>
    internal CalmDawEngine(double sampleRate)
    {
        EnsureLoaded();
        _daw = calmdaw_new(sampleRate);
        if (_daw == IntPtr.Zero)
            throw new InvalidOperationException("The sound engine did not start.");
    }

    /// <summary>Gives the device the engine's sound. A sound fed this way
    /// is dropped when the device is rebuilt, as on a change of buffer
    /// size, and is given again from <see cref="Tick"/>.</summary>
    private void Hear()
    {
        if (_audio is null)
            return;
        _sound?.Dispose();
        _sound = _audio.CreateSound();
        var source = new NativeAudioSource(2, _audio.SampleRate,
            NativeLibrary.GetExport(_library, "calmdaw_read"), NativeLibrary.GetExport(_library, "calmdaw_seek"), _daw);
        _sound.LoadPull(source);
        _sound.Play();
        // What the device holds ahead of the speakers: about two of its periods.
        calmdaw_set_output_latency(_daw, _audio.DevicePeriodFrames * 2);
    }

    private string Error() => Marshal.PtrToStringUTF8(calmdaw_last_error(_daw)) ?? "";

    private string? Done(int status) => status == 0 ? null : Error();

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    public int AddStrip(bool bus) => calmdaw_strip_add(_daw, bus ? 2 : 1);

    public void RemoveStrip(int strip) => calmdaw_strip_remove(_daw, strip);

    public void SetGain(int strip, float gain) => calmdaw_strip_gain(_daw, strip, gain);

    public void SetPan(int strip, float pan) => calmdaw_strip_pan(_daw, strip, pan);

    public void SetMute(int strip, bool mute) => calmdaw_strip_mute(_daw, strip, mute ? 1 : 0);

    public void SetBypass(int strip, bool bypass) => calmdaw_strip_bypass(_daw, strip, bypass ? 1 : 0);

    public string? SetOutput(int strip, int to) => Done(calmdaw_strip_output(_daw, strip, to));

    public string? SetSend(int strip, int to, int port, float gain) => Done(calmdaw_strip_send(_daw, strip, to, port, gain));

    public void SetLive(int strip) => calmdaw_set_live(_daw, strip);

    public void SetQuickMonitoring(bool on) => calmdaw_set_quick_monitoring(_daw, on ? 1 : 0);

    public string? LoadPlugin(int strip, bool effect, string path, string id, byte[]? state)
    {
        fixed (byte* p = Utf8(path), i = Utf8(id), s = state)
            return Done(calmdaw_plugin_load(_daw, strip, effect ? 1 : 0, p, i, s, (nuint)(state?.Length ?? 0)));
    }

    public void ClearPlugin(int strip, bool effect) => calmdaw_plugin_clear(_daw, strip, effect ? 1 : 0);

    public byte[]? PluginState(int strip, bool effect)
    {
        byte* bytes;
        nuint length;
        if (calmdaw_plugin_state(_daw, strip, effect ? 1 : 0, &bytes, &length) != 0)
            return null;
        var state = new ReadOnlySpan<byte>(bytes, (int)length).ToArray();
        calmdaw_bytes_free(bytes, length);
        return state;
    }

    public void SetStripName(int strip, string name)
    {
        fixed (byte* n = Utf8(name))
            calmdaw_strip_name(_daw, strip, n);
    }

    public void SetLane(int strip, int target, uint param, IReadOnlyList<(double Beat, double Value, int Shape)> points)
    {
        var raw = points.Select(p => new CPoint { Beat = p.Beat, Value = p.Value, Shape = p.Shape }).ToArray();
        fixed (CPoint* p = raw)
            calmdaw_strip_lane(_daw, strip, target, param, p, (nuint)raw.Length);
    }

    public (uint Id, double Min, double Max)? FindParam(int strip, bool effect, string name)
    {
        uint id;
        double min, max;
        fixed (byte* n = Utf8(name))
            return calmdaw_param_named(_daw, strip, effect ? 1 : 0, n, &id, &min, &max) == 0 ? (id, min, max) : null;
    }

    public string? ParamText(int strip, bool effect, uint id, double value)
    {
        var text = stackalloc byte[256];
        return calmdaw_param_text(_daw, strip, effect ? 1 : 0, id, value, text, 256) == 0
            ? Marshal.PtrToStringUTF8((IntPtr)text) : null;
    }

    public double? ParseParam(int strip, bool effect, uint id, string text)
    {
        double value;
        fixed (byte* t = Utf8(text))
            return calmdaw_param_parse(_daw, strip, effect ? 1 : 0, id, t, &value) == 0 ? value : null;
    }

    public double? ParamValue(int strip, bool effect, uint id)
    {
        double value;
        return calmdaw_param_value(_daw, strip, effect ? 1 : 0, id, &value) == 0 ? value : null;
    }

    public void SetNotes(int strip, IReadOnlyList<EngineNote> notes)
    {
        var raw = new CNote[notes.Count];
        for (var i = 0; i < raw.Length; i++)
            raw[i] = new CNote { Start = notes[i].Start, Length = notes[i].Length, Pitch = notes[i].Pitch, Velocity = notes[i].Velocity };
        fixed (CNote* n = raw)
            calmdaw_set_notes(_daw, strip, n, (nuint)raw.Length);
    }

    public void SetTempo(IReadOnlyList<(double Beat, double Bpm)> points)
    {
        var raw = points.Select(p => new CPair { First = p.Beat, Second = p.Bpm }).ToArray();
        fixed (CPair* p = raw)
            calmdaw_set_tempo(_daw, p, (nuint)raw.Length);
    }

    public void SetBars(IReadOnlyList<(double Start, double Length)> bars)
    {
        var raw = bars.Select(b => new CPair { First = b.Start, Second = b.Length }).ToArray();
        fixed (CPair* p = raw)
            calmdaw_set_bars(_daw, p, (nuint)raw.Length);
    }

    public void SetClicks(IReadOnlyList<(double Beat, int Kind)> clicks)
    {
        var raw = clicks.Select(c => new CClick { Beat = c.Beat, Kind = c.Kind }).ToArray();
        fixed (CClick* p = raw)
            calmdaw_set_clicks(_daw, p, (nuint)raw.Length);
    }

    public void SetClickGain(float gain) => calmdaw_click_gain(_daw, gain);

    public void Play(double beat, double countIn) => calmdaw_play(_daw, beat, countIn);

    public void Stop() => calmdaw_stop(_daw);

    public bool Playing => calmdaw_playing(_daw) != 0;

    public double Beat => calmdaw_beat(_daw);

    public void NoteOn(int strip, uint id, float pitch, float velocity) => calmdaw_note_on(_daw, strip, id, pitch, velocity);

    public void NoteOff(int strip, uint id, float pitch) => calmdaw_note_off(_daw, strip, id, pitch);

    public bool Tick()
    {
        if (_sound is { IsLoaded: false })
            Hear();
        return calmdaw_tick(_daw) != 0;
    }

    public string? Bounce(string path, double from, double to, double tail)
    {
        fixed (byte* p = Utf8(path))
            return calmdaw_bounce(_daw, p, from, to, tail) == 0 ? null : "the file could not be written";
    }

    public IReadOnlyList<string> MidiInputs()
    {
        var names = new byte[8192];
        fixed (byte* n = names)
        {
            if (calmdaw_midi_inputs(_daw, n, (nuint)names.Length) == 0)
                return Array.Empty<string>();
            return (Marshal.PtrToStringUTF8((IntPtr)n) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    public string? OpenMidi(string name)
    {
        fixed (byte* n = Utf8(name))
            return Done(calmdaw_midi_open(_daw, n));
    }

    public void CloseMidi() => calmdaw_midi_close(_daw);

    public IReadOnlyList<KeyEvent> TakeKeys()
    {
        var raw = stackalloc CKey[256];
        var count = calmdaw_midi_keys(_daw, raw, 256);
        if (count == 0)
            return Array.Empty<KeyEvent>();
        var keys = new KeyEvent[count];
        for (var i = 0; i < count; i++)
            keys[i] = new KeyEvent(raw[i].Beat, raw[i].Key, raw[i].Velocity, raw[i].Playing != 0);
        return keys;
    }

    /// <summary>The sound goes first, so the device has stopped asking
    /// before the engine it asks is gone.</summary>
    public void Dispose()
    {
        _sound?.Dispose();
        _sound = null;
        if (_daw != IntPtr.Zero)
            calmdaw_free(_daw);
        _daw = IntPtr.Zero;
    }
}

/// <summary>An engine that makes no sound, for a machine where CalmDAW
/// cannot be loaded: the editor still edits.</summary>
public sealed class SilentEngine : IEngine
{
    private int _next = 1;

    /// <summary>Why there is no sound, until it has been said.</summary>
    public string? Why { get; set; }

    public int AddStrip(bool bus) => _next++;
    public void RemoveStrip(int strip) { }
    public void SetGain(int strip, float gain) { }
    public void SetPan(int strip, float pan) { }
    public void SetMute(int strip, bool mute) { }
    public void SetBypass(int strip, bool bypass) { }
    public string? SetOutput(int strip, int to) => null;
    public string? SetSend(int strip, int to, int port, float gain) => null;
    public void SetLive(int strip) { }
    public void SetQuickMonitoring(bool on) { }
    public string? LoadPlugin(int strip, bool effect, string path, string id, byte[]? state) => "There is no sound engine.";
    public void ClearPlugin(int strip, bool effect) { }
    public byte[]? PluginState(int strip, bool effect) => null;
    public void SetStripName(int strip, string name) { }
    public void SetLane(int strip, int target, uint param, IReadOnlyList<(double Beat, double Value, int Shape)> points) { }
    public (uint Id, double Min, double Max)? FindParam(int strip, bool effect, string name) => null;
    public string? ParamText(int strip, bool effect, uint id, double value) => null;
    public double? ParseParam(int strip, bool effect, uint id, string text) => null;
    public double? ParamValue(int strip, bool effect, uint id) => null;
    public void SetNotes(int strip, IReadOnlyList<EngineNote> notes) { }
    public void SetTempo(IReadOnlyList<(double Beat, double Bpm)> points) { }
    public void SetBars(IReadOnlyList<(double Start, double Length)> bars) { }
    public void SetClicks(IReadOnlyList<(double Beat, int Kind)> clicks) { }
    public void SetClickGain(float gain) { }
    public void Play(double beat, double countIn) { }
    public void Stop() { }
    public bool Playing => false;
    public double Beat => 0;
    public void NoteOn(int strip, uint id, float pitch, float velocity) { }
    public void NoteOff(int strip, uint id, float pitch) { }
    public bool Tick() => false;
    public string? Bounce(string path, double from, double to, double tail) => "There is no sound engine.";
    public IReadOnlyList<string> MidiInputs() => Array.Empty<string>();
    public string? OpenMidi(string name) => "There is no sound engine.";
    public void CloseMidi() { }
    public IReadOnlyList<KeyEvent> TakeKeys() => Array.Empty<KeyEvent>();
    public void Dispose() { }
}
