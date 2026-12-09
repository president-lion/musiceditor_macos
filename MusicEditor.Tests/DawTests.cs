using Lightspeed.MusicEditor;
using Srui;
using Xunit;

namespace MusicEditor.Tests;

/// <summary>The mixer, the keyboard, and the mix kept in a file, as they
/// are heard, with an engine that writes down what it was asked.</summary>
public sealed class DawTests : IDisposable
{
    private readonly RecordingEngine _engine = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "musiceditor-tests-" + Guid.NewGuid().ToString("N"));

    public DawTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ShellTestUi Start(string? argument = null)
    {
        var ui = new ShellTestUi(MusicEditorProgram.Create(_engine.For));
        // CalmSynth's plugin is a file that must be there; here, any file.
        var plugin = Path.Combine(_folder, "CalmSynth.clap");
        File.WriteAllText(plugin, "");
        ui.Shell.Settings.Get("musiceditor", MusicEditorJsonContext.Default.MusicEditorSettings).PluginPath = plugin;
        ui.Spawn(MusicEditorProgram.ProgramName, argument);
        return ui;
    }

    private static void Keys(ShellTestUi ui, params string[] combos)
    {
        foreach (var combo in combos)
            ui.Press(combo);
    }

    private static void Command(ShellTestUi ui, string name)
    {
        ui.Press("ctrl+shift+p");
        ui.Type(name);
        ui.Press("enter");
    }

    [Fact]
    public void ATrackHasAStripWhoseNotesFollowTheScore()
    {
        using var ui = Start();
        Assert.Equal(new[] { false }, _engine.Strips.Values);
        var strip = _engine.Strips.Keys.Single();
        Assert.Equal(strip, _engine.Live);
        Keys(ui, "c", "d");
        ui.Wait(10);
        // In quarter notes, as the engine has them.
        Assert.Equal(new[] { (0.0, 60f), (1.0, 62f) }, _engine.NotesOf(strip).Select(n => (n.Start, n.Pitch)));
        // A second instrument is a second strip, and the one played by hand.
        ui.Press("ctrl+t");
        ui.Wait(10);
        Assert.Equal(2, _engine.Strips.Count);
        Assert.NotEqual(strip, _engine.Live);
        // A voice is the same instrument: no strip of its own.
        ui.Press("ctrl+shift+t");
        ui.Wait(10);
        Assert.Equal(2, _engine.Strips.Count);
        // Undo takes the part away, and its strip with it.
        Keys(ui, "ctrl+z", "ctrl+z");
        ui.Wait(10);
        Assert.Single(_engine.Strips);
    }

    [Fact]
    public void TheFaderPanAndMuteAreSaidAndSet()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        ui.Press("alt+-");
        ui.Expect("minus 1 dB");
        ui.Press("alt+-");
        ui.Expect("minus 2 dB");
        Assert.Contains($"gain {strip} 0.794", _engine.Asked);
        ui.Press("alt+,");
        ui.Expect("10% left");
        ui.Press("f5");
        ui.Expect("Muted");
        Assert.Contains($"mute {strip} True", _engine.Asked);
        ui.Press("alt+i");
        ui.Expect("Track 1: minus 2 dB, 10% left, muted, Acoustic Grand Piano");
        ui.Press("f5");
        ui.Expect("Unmuted");
        // The mix is something to save.
        Assert.StartsWith("*", ui.Host.Apps.Last().Name);
    }

    [Fact]
    public void SoloSilencesTheOtherTracks()
    {
        using var ui = Start();
        ui.Press("ctrl+t");
        ui.Wait(10);
        var strips = _engine.Strips.Keys.OrderBy(k => k).ToList();
        _engine.Asked.Clear();
        ui.Press("f6");
        ui.Expect("Soloed");
        Assert.Contains($"mute {strips[0]} True", _engine.Asked);
        Assert.Contains($"mute {strips[1]} False", _engine.Asked);
    }

    [Fact]
    public void EveryTrackIsACalmSynthAndItsInstrumentIsItsName()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        // A new track has the instrument every track starts with: a CalmSynth, with the patch built in.
        Assert.Equal((Mixer.InstrumentId, Mixer.DefaultState), _engine.Plugins[(strip, false)]);
        // Which instrument it is is its name, in the score and in print.
        ui.Press("ctrl+i");
        ui.Expect("Instrument list Acoustic Grand Piano 1 of 128 no filter");
        ui.Type("violin");
        ui.Press("enter");
        ui.Expect("Violin");
        Assert.Contains("<instrument-name>Violin</instrument-name>", MusicXml.Write(Score.New() is var score
            && (score.Tracks[0].Program = 40) == 40 ? score : score));
        ui.Press("f7");
        ui.Expect("Track 1 has no effect");
        ui.Press("ctrl+shift+e");
        ui.Expect("Effect on Track 1");
        Assert.Equal(Mixer.EffectId, _engine.Plugins[(strip, true)].Id);
        ui.Press("f7");
        ui.Expect("Bypassed");
        Assert.Contains($"bypass {strip} True", _engine.Asked);
        ui.Press("alt+i");
        ui.Expect("Track 1: 0 dB, centre, Violin, effect bypassed");
        ui.Press("f7");
        ui.Expect("Effect on");
        Assert.Equal($"bypass {strip} False", _engine.Asked.Last(a => a.StartsWith("bypass")));
    }

    [Fact]
    public void AnInstrumentIsKeptOnlyOnceItsPatchIsChanged()
    {
        var path = Path.Combine(_folder, "plain.musicxml");
        File.WriteAllText(path, MusicXml.Write(Score.New()));
        using var ui = Start(path);
        var strip = _engine.Strips.Keys.Single();
        // Untouched, the instrument is no reason for a compressed file.
        ui.Press("c");
        ui.Press("ctrl+s");
        ui.Expect("Saved plain.musicxml");
        // Its patch changed, it is.
        var changed = Mixer.DefaultState.ToArray();
        changed[^3] ^= 1;
        _engine.Plugins[(strip, false)] = (Mixer.InstrumentId, changed);
        ui.Press("d");
        ui.Press("ctrl+s");
        ui.Expect("Saved plain.musicxml without its mix: a plain MusicXML file holds only the score. Save As an m x l file to keep both.");
        // And a step of undo from before then still means that instrument.
        ui.Press("ctrl+z");
        ui.Wait(10);
        Assert.Equal(changed, _engine.Plugins[(strip, false)].State);
    }

    [Fact]
    public void ABusIsInTheTrackListAndTakesSends()
    {
        using var ui = Start();
        var track = _engine.Strips.Keys.Single();
        ui.Press("ctrl+b");
        ui.Expect("Bus 1");
        var bus = _engine.Strips.Single(s => s.Value).Key;
        Command(ui, "Send");
        ui.Expect("Send to list Bus 1");
        Keys(ui, "tab", "down");
        ui.Expect("Sidechain 1");
        ui.Press("tab");
        ui.Type("-6");
        ui.Press("enter");
        ui.Expect("Track 1 sends to Bus 1 sidechain 1 at minus 6 dB", "timeline bar 1, empty, 4 beats");
        Assert.Contains($"send {track} {bus} 1 0.501", _engine.Asked);
        // The bus is in the list, after the tracks and before the master.
        ui.Press("tab");
        ui.Expect("Tracks list Track 1");
        ui.Press("down");
        ui.Expect("Bus 1, bus");
        // There, the mixer's commands are the bus's.
        ui.Press("alt+-");
        ui.Expect("minus 1 dB");
        Assert.Contains($"gain {bus} 0.891", _engine.Asked);
        ui.Press("down");
        ui.Expect("Master");
        ui.Press("alt+i");
        ui.Expect("Master: 0 dB, centre");
    }

    [Fact]
    public void TheMixIsKeptInACompressedFileAndComesBack()
    {
        var path = Path.Combine(_folder, "song.mxl");
        // A mix put together by hand, as the program would have made it.
        var score = Score.New();
        score.Place(score.Tracks[0], new Pos(0, Fraction.Zero), new Fraction(1, 4), new[] { new Pitch(0, 0, 4) });
        var mix = new Mix();
        mix.Parts[0] = new StripSetting
        {
            Db = -3,
            Pan = 0.5,
            Instrument = new PluginSetting { Id = Mixer.InstrumentId, StateFile = "part1-instrument.clapstate" },
            Sends = { new SendSetting { Bus = 1, Port = 0, Db = -12 } },
        };
        mix.Buses.Add(new BusSetting { Id = 1, Name = "Room", Effect = new PluginSetting { Id = Mixer.EffectId, StateFile = "bus1-effect.clapstate" } });
        var files = new Dictionary<string, byte[]>
        {
            [Mixer.MixFile] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(mix, MixJsonContext.Default.Mix),
            ["part1-instrument.clapstate"] = new byte[] { 9, 8, 7 },
            ["bus1-effect.clapstate"] = new byte[] { 6, 5 },
        };
        MusicXml.WriteCompressed(path, MusicXml.Write(score), files);

        // Another program reads the score and passes the rest over.
        Assert.Equal("0:C 4 quarter", string.Join(" ", MusicXml.ReadFile(path).Tracks[0].Measures[0]
            .Select(e => $"{e.Offset}:{Words.Element(e, Names.American)}")));

        using var ui = Start(path);
        var track = _engine.Strips.Single(s => !s.Value).Key;
        var bus = _engine.Strips.Single(s => s.Value).Key;
        // Each plugin came back with its state.
        Assert.Equal(new byte[] { 9, 8, 7 }, _engine.Plugins[(track, false)].State);
        Assert.Equal(new byte[] { 6, 5 }, _engine.Plugins[(bus, true)].State);
        Assert.Contains($"gain {track} 0.708", _engine.Asked);
        Assert.Contains($"send {track} {bus} 0 0.251", _engine.Asked);
        ui.Press("alt+i");
        ui.Expect("Track 1: minus 3 dB, 50% right, Acoustic Grand Piano, sends to Room at minus 12 dB");
        // Saved, it is the same again, the states read from the plugins.
        ui.Press("alt+=");
        ui.Press("ctrl+s");
        ui.Expect("Saved song.mxl");
        // MUSICEDITOR_MXL keeps the file, for trying in another program.
        if (Environment.GetEnvironmentVariable("MUSICEDITOR_MXL") is { Length: > 0 } keep)
            File.Copy(path, keep, overwrite: true);
        MusicXml.ReadFile(path, out var extras);
        var saved = Mixer.Read(extras);
        Assert.Equal(-2, saved.Parts[0].Db);
        Assert.Equal(new byte[] { 9, 8, 7 }, saved.Parts[0].Instrument!.State);
        Assert.Equal("Room", saved.Buses.Single().Name);
        Assert.Equal(new byte[] { 6, 5 }, saved.Buses.Single().Effect!.State);
    }

    [Fact]
    public void APlainFileKeepsTheScoreAndSaysTheMixIsNotInIt()
    {
        var path = Path.Combine(_folder, "plain.musicxml");
        File.WriteAllText(path, MusicXml.Write(Score.New()));
        using var ui = Start(path);
        ui.Press("alt+-");
        ui.Press("ctrl+s");
        ui.Expect("Saved plain.musicxml without its mix: a plain MusicXML file holds only the score. Save As an m x l file to keep both.");
    }

    [Fact]
    public void TheMetronomeClicksEveryBeatAndCountsABarInWhenRecording()
    {
        var score = Score.New();
        score.Bars[0].Time = new TimeSig(6, 8);
        score.EnsureBars(2);
        var performance = Playback.Perform(score);
        const int division = Performance.Division, beat = Performance.Beat, bar = Performance.Bar;
        // Six eight is two beats a bar, each a dotted quarter.
        var (clicks, countIn) = performance.Clicks(score, 0, countIn: true);
        Assert.Equal(3, countIn);
        Assert.Equal(new[] { (-3.0, bar), (-1.5, beat), (0.0, bar), (1.5, beat), (3.0, bar), (4.5, beat) }, clicks);
        var (plain, none) = performance.Clicks(score, 3, countIn: false);
        Assert.Equal(0, none);
        Assert.Equal(new[] { (3.0, bar), (4.5, beat) }, plain);
        // With its divisions, every eighth, the ones between the beats quieter.
        var (tapped, _) = performance.Clicks(score, 3, countIn: false, divisions: true);
        Assert.Equal(new[] { (3.0, bar), (3.5, division), (4.0, division), (4.5, beat), (5.0, division), (5.5, division) }, tapped);
        // Simple time has no divisions to tap: four four is as it was.
        var simple = Score.New();
        Assert.Equal(new[] { (0.0, bar), (1.0, beat), (2.0, beat), (3.0, beat) },
            Playback.Perform(simple).Clicks(simple, 0, countIn: false, divisions: true).Clicks);
    }

    [Fact]
    public void TheMetronomeIsOffWhenRecordingOrOnAndHasItsOwnLevel()
    {
        _engine.Keyboard = true;
        using var ui = Start();
        // Three decibels under the engine's own to begin with.
        Assert.Contains("click 0.708", _engine.Asked);
        Keys(ui, "c", "ctrl+home");
        // Recording only, as it starts: playing does not click.
        ui.Press("space");
        Assert.Empty(_engine.Clicks);
        ui.Press("space");
        ui.Press("ctrl+shift+m");
        ui.Expect("Metronome on");
        ui.Press("space");
        Assert.Equal(new[] { (0.0, 2), (1.0, 1), (2.0, 1), (3.0, 1) }, _engine.Clicks);
        ui.Press("space");
        ui.Press("ctrl+shift+m");
        ui.Expect("Metronome off");
        // Off, a recording starts at once, with nothing counted in.
        _engine.Asked.Clear();
        ui.Press("f9");
        Assert.Empty(_engine.Clicks);
        Assert.Contains("play 0 0", _engine.Asked);
        ui.Press("f9");
        ui.Press("ctrl+shift+m");
        ui.Expect("Metronome when recording");
        ui.Press("alt+shift+m");
        ui.Expect("Volume slider -3 dB");
        ui.Press("down");
        ui.Expect("-4 dB");
        Assert.Contains("click 0.631", _engine.Asked);
        Keys(ui, "tab");
        ui.Expect("Tap division for compound or unusual time signature check box not checked");
        ui.Press("space");
        ui.Expect("checked");
        ui.Press("escape");
    }

    [Fact]
    public void ATakeIsBroughtToTheGridAndWhatOverlapsGoesToAnotherVoice()
    {
        var score = Score.New();
        var performance = Playback.Perform(score);
        var sixteenth = new Fraction(1, 16);
        // A melody played a little loosely over a held bass note: C runs
        // into D, as legato playing does.
        var keys = new[]
        {
            new KeyEvent(0.02, 48, 0.5f, true), // the bass, held two beats
            new KeyEvent(0.04, 60, 0.8f, true),
            new KeyEvent(1.03, 62, 0.6f, true),
            new KeyEvent(1.10, 60, 0, true), // let go just after D began
            new KeyEvent(1.97, 62, 0, true),
            new KeyEvent(2.01, 48, 0, true),
        };
        var held = Recorder.Pair(keys, 4);
        var written = Recorder.Quantise(held, score, performance, sixteenth);
        Assert.Equal(new[]
        {
            (new Pos(0, Fraction.Zero), new Fraction(1, 2), 48),
            (new Pos(0, Fraction.Zero), new Fraction(1, 4), 60),
            (new Pos(0, new Fraction(1, 4)), new Fraction(1, 4), 62),
        }, written.Select(w => (w.Start, w.Length, w.Key)));
        var outcome = Recorder.Write(score, score.Tracks[0], written);
        Assert.Equal(new Recorder.Outcome(3, 1, 0), outcome);
        string Lane(Track t) => string.Join(" ", t.Measures[0].Select(e => $"{e.Offset}:{Words.Element(e, Names.American)}"));
        Assert.Equal("0:C 3 half", Lane(score.Tracks[0]));
        Assert.Equal("0:C 4 quarter 1/4:D 4 quarter", Lane(score.Tracks[1]));
        Assert.Equal("Track 1, voice 2", score.Tracks[1].Name);
        // How hard each was struck is kept, and is how it plays.
        Assert.Equal(102, score.Tracks[1].Measures[0][0].Notes[0].Velocity);
        Assert.Equal(102 / 127f, Playback.Perform(score).Notes.First(n => n.Pitch == 60).Velocity, 4);
        // And goes to the file and comes back.
        var read = MusicXml.Read(MusicXml.Write(score));
        Assert.Equal(102, read.Tracks[1].Measures[0][0].Notes[0].Velocity);
    }

    [Fact]
    public void ATakeThatRunsPastTheEndMakesItsBars()
    {
        // One bar of three four; the take's notes fall in the second and third.
        var score = Score.New();
        score.Bars[0].Time = new TimeSig(3, 4);
        var held = new[] { new Recorder.Held(4.0, 5.0, 60, 0.7f), new Recorder.Held(8.02, 8.98, 62, 0.7f) };
        var written = Recorder.Quantise(held, score, Playback.Perform(score), new Fraction(1, 4));
        Assert.Equal(new[] { new Pos(1, new Fraction(1, 4)), new Pos(2, new Fraction(1, 2)) }, written.Select(w => w.Start));
        Assert.Equal(new Recorder.Outcome(2, 0, 0), Recorder.Write(score, score.Tracks[0], written));
        Assert.Equal(3, score.Bars.Count);
        Assert.Equal("D 4 quarter", Words.Element(score.Tracks[0].Measures[2][0], Names.American));
    }

    [Fact]
    public void NotesStruckTogetherAreAChord()
    {
        var score = Score.New();
        var held = new[]
        {
            new Recorder.Held(0.00, 1.02, 60, 0.7f),
            new Recorder.Held(0.03, 0.90, 64, 0.7f),
            new Recorder.Held(0.01, 1.20, 67, 0.7f),
        };
        var written = Recorder.Quantise(held, score, Playback.Perform(score), new Fraction(1, 8));
        var outcome = Recorder.Write(score, score.Tracks[0], written);
        Assert.Equal(new Recorder.Outcome(3, 0, 0), outcome);
        Assert.Equal("C 4, E 4, G 4 quarter", Words.Element(score.Tracks[0].Measures[0][0], Names.American));
    }

    [Fact]
    public void RecordWritesDownWhatTheKeyboardPlayed()
    {
        _engine.Keyboard = true;
        using var ui = Start();
        ui.Press("f9");
        ui.ExpectNoSpeech();
        // A bar is counted in: four clicks before the beat it starts from.
        Assert.Equal(new[] { -4.0, -3.0, -2.0, -1.0 }, _engine.Clicks.Take(4).Select(c => c.Beat));
        // And they carry on past the one bar there is, for the take to run into.
        Assert.Contains((8.0, Performance.Bar), _engine.Clicks);
        Assert.Contains((9.0, Performance.Beat), _engine.Clicks);
        Assert.Contains("play 0 4", _engine.Asked);
        ui.Wait(2100);
        // Two quarter notes, the first beginning as the count-in ends.
        _engine.Keys.Add(new KeyEvent(0.0, 60, 0.8f, true));
        _engine.Keys.Add(new KeyEvent(0.95, 60, 0, true));
        _engine.Keys.Add(new KeyEvent(1.0, 64, 0.8f, true));
        _engine.Keys.Add(new KeyEvent(2.0, 64, 0, true));
        ui.Wait(1500);
        ui.Press("f9");
        ui.Expect("Recorded 2 notes");
        // The cursor is where the take began.
        ui.Press("right");
        ui.Expect("E 4 quarter");
        // The take is one change.
        ui.Press("ctrl+z");
        ui.Expect("Undid record", "bar 1, empty, 4 beats");
    }

    [Fact]
    public void TheMixerIsADialogOfSliders()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        ui.Press("alt+p");
        ui.Expect("Track 1 Volume slider 0 dB");
        // Space plays from a slider, as from the timeline.
        Keys(ui, "escape", "c", "ctrl+home", "alt+p");
        _engine.Asked.Clear();
        ui.Press("space");
        Assert.Contains("play 0 0", _engine.Asked);
        ui.Press("space");
        Assert.False(_engine.Playing);
        ui.Press("down");
        ui.Expect("-1 dB");
        Assert.Contains($"gain {strip} 0.891", _engine.Asked);
        Keys(ui, "tab", "tab", "right");
        ui.Expect("5%");
        Assert.Contains($"pan {strip} 0.05", _engine.Asked);
        Keys(ui, "tab", "tab", "space");
        ui.Expect("checked");
        Assert.Contains($"mute {strip} True", _engine.Asked);
        ui.Press("escape");
        ui.Expect("timeline C 4 quarter");
        ui.Press("alt+i");
        ui.Expect("Track 1: minus 1 dB, 5% right, muted, Acoustic Grand Piano");
    }

    [Fact]
    public void TheComputersKeyboardPlaysAndIsRecorded()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        ui.Press("alt+b");
        ui.Expect("Keyboard with help");
        _engine.TakeNotesOn();
        // Z is C of the octave, and Q the C above; a key sounds while it is held.
        ui.Down(KeyCombo.Plain(Key.Char('z')));
        ui.Up(KeyCombo.Plain(Key.Char('z')));
        ui.Down(KeyCombo.Plain(Key.Char('q')));
        ui.Up(KeyCombo.Plain(Key.Char('q')));
        Assert.Equal(new[] { 60, 72 }, _engine.TakeNotesOn());
        ui.Press("right");
        ui.Expect("C 5");
        ui.Press("left");
        ui.Expect("C 4");
        // The centre note, the note Z plays, is a slider a Tab on, which takes a note typed.
        ui.Press("tab");
        ui.Expect("Centre note slider C 4");
        ui.Press("up");
        ui.Expect("C sharp 4");
        ui.Press("e");
        ui.Expect("E 4");
        ui.Press("shift+f");
        ui.Expect("F sharp 4");
        ui.Press("pagedown");
        ui.Expect("F sharp 3");
        ui.Press("c");
        ui.Expect("C 4");
        ui.Press("d");
        ui.Expect("D 4");
        ui.Press("shift+tab");
        ui.Down(KeyCombo.Plain(Key.Char('z')));
        ui.Up(KeyCombo.Plain(Key.Char('z')));
        Assert.Equal(new[] { 62 }, _engine.TakeNotesOn());
        Keys(ui, "tab", "c", "shift+tab");
        ui.Press("down");
        ui.Expect("Velocity 70%");
        // With no MIDI keyboard it is what Record writes down.
        ui.Press("f9");
        ui.Wait(2500);
        ui.Down(KeyCombo.Plain(Key.Char('c')));
        ui.Wait(450);
        ui.Up(KeyCombo.Plain(Key.Char('c')));
        ui.Wait(100);
        ui.Press("f9");
        ui.Expect("Recorded 1 note");
        // The note, an E struck on the second beat, is in the score: the
        // cursor is where the take began, a beat of empty space before it.
        ui.Press("escape");
        ui.Expect("timeline bar 1, empty, 1 beat");
        ui.Press("right");
        ui.Expect("E 4 quarter");
    }

    [Fact]
    public void QBringsNotesToTheGrid()
    {
        using var ui = Start();
        // Two sixteenths, then a quarter grid: both round to the beat, a quarter long, and are one chord.
        Keys(ui, "6", "c", "d", "4");
        ui.Press("q");
        ui.Expect("Quantized 2 notes");
        ui.Press("ctrl+home");
        ui.Expect("C 4, D 4 quarter");
        ui.Press("q");
        ui.Expect("Already on the grid");
        ui.Press("ctrl+z");
        ui.Expect("Undid quantize", "bar 1, empty, 3 and a half beats");
    }

    [Fact]
    public void HMovesNotesOffTheBeatInHowTheyArePlayedAndQPutsThemBack()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        Keys(ui, "c", "d", "e");
        ui.Press("h");
        ui.Expect("Timing slider 12 milliseconds");
        ui.Press("enter");
        ui.Expect("Humanized 3 notes", "empty, 1 beat");
        ui.Wait(10);
        var played = _engine.NotesOf(strip);
        Assert.Equal(3, played.Count);
        // Twelve milliseconds at 120 is 0.024 of a beat; eight either way of mezzo forte.
        Assert.All(played.Zip(new[] { 0.0, 1.0, 2.0 }), p => Assert.InRange(Math.Abs(p.First.Start - p.Second), 0, 0.0241));
        Assert.Contains(played, p => p.Start != Math.Round(p.Start));
        Assert.All(played, p => Assert.InRange(p.Velocity * 127, 71.9, 88.1));
        // The notation is as it was.
        ui.Press("ctrl+home");
        ui.Expect("C 4 quarter");
        // A note moved keeps how it is played.
        var before = played.Select(p => p.Velocity).OrderBy(v => v).ToList();
        ui.Press("p");
        ui.Wait(10);
        Assert.Equal(before, _engine.NotesOf(strip).Select(p => p.Velocity).OrderBy(v => v).ToList());
        // Quantize plays them where they are written again, struck as they
        // were: the C, moved a beat on, is now a chord with the D.
        ui.Press("q");
        ui.Expect("Quantized 3 notes");
        ui.Wait(10);
        Assert.Equal(new[] { 1.0, 1.0, 2.0 }, _engine.NotesOf(strip).Select(p => p.Start));
        Assert.Equal(before, _engine.NotesOf(strip).Select(p => p.Velocity).OrderBy(v => v).ToList());
        // It goes to the file and comes back.
        var score = Score.New();
        score.Place(score.Tracks[0], new Pos(0, Fraction.Zero), new Fraction(1, 4), new[] { new Pitch(0, 0, 4) });
        score.Tracks[0].Measures[0][0].Notes[0].Late = -0.0125;
        var file = MusicXml.Write(score);
        Assert.Contains("attack=\"-0.0125\"", file);
        Assert.Equal(-0.0125, MusicXml.Read(file).Tracks[0].Measures[0][0].Notes[0].Late, 6);
    }

    [Fact]
    public void TheMixIsUndoneWithTheScore()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        ui.Press("c");
        // Three steps of the fader are one thing to undo, and nothing under
        // the cursor is read again for a step that changed only the mix.
        Keys(ui, "alt+-", "alt+-", "alt+-");
        ui.Press("f5");
        ui.Press("ctrl+z");
        ui.Expect("Undid mute");
        ui.Press("ctrl+z");
        ui.Expect("Undid volume of Track 1");
        Assert.Equal($"gain {strip} 1", _engine.Asked.Last(a => a.StartsWith("gain")));
        ui.Press("alt+i");
        ui.Expect("Track 1: 0 dB, centre, Acoustic Grand Piano");
        ui.Press("ctrl+y");
        ui.Expect("Redid volume of Track 1");
        ui.Press("alt+i");
        ui.Expect("Track 1: minus 3 dB, centre, Acoustic Grand Piano");
        // The note typed before any of it is still a step further back.
        Keys(ui, "ctrl+z");
        ui.Press("ctrl+z");
        ui.Expect("Undid note", "bar 1, empty, 4 beats");
    }

    [Fact]
    public void ABusAndAnEffectComeBackWithUndo()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        ui.Press("ctrl+shift+e");
        // The patch as it is when the effect is taken off.
        _engine.Plugins[(strip, true)] = (Mixer.EffectId, new byte[] { 4, 5, 6 });
        ui.Press("ctrl+b");
        ui.Expect("Bus 1");
        Assert.Equal(2, _engine.Strips.Count);
        ui.Press("ctrl+z");
        ui.Expect("Undid new bus");
        ui.Wait(10);
        Assert.Single(_engine.Strips);
        ui.Press("ctrl+z");
        ui.Expect("Undid effect");
        Assert.False(_engine.Plugins.ContainsKey((strip, true)));
        // Redone, the effect is made again from its patch as it was.
        ui.Press("ctrl+y");
        ui.Expect("Redid effect");
        Assert.Equal(new byte[] { 4, 5, 6 }, _engine.Plugins[(strip, true)].State);
        ui.Press("ctrl+y");
        ui.Wait(10);
        Assert.Equal(2, _engine.Strips.Count);
        ui.Press("tab");
        ui.Expect("Tracks list Track 1");
        Keys(ui, "down");
        ui.Expect("Bus 1, bus");
    }

    [Fact]
    public void TheFaderHasALaneOfPointsBesideItInTheMixer()
    {
        using var ui = Start();
        var strip = _engine.Strips.Keys.Single();
        Keys(ui, "1", "c", "c", "ctrl+home");
        ui.Press("alt+p");
        ui.Press("tab");
        ui.Expect("Volume automation bar 1 beat 1, no points");
        // Enter puts a point where the cursor is, asking its value.
        ui.Press("enter");
        ui.Expect("edit selected 0 dB");
        ui.Type("-6");
        ui.Press("enter");
        ui.Expect("Volume automation bar 1 beat 1, minus 6 dB, linear");
        // Down is a grid unit later: a whole note, so the next bar.
        ui.Press("down");
        ui.Expect("bar 2 beat 1, minus 6 dB, no point");
        ui.Press("enter");
        ui.Type("minus 12 dB");
        ui.Press("enter");
        ui.Expect("Volume automation bar 2 beat 1, minus 12 dB, linear");
        ui.Wait(10);
        Assert.Equal(new[] { (0.0, 0.501, 1), (4.0, 0.251, 1) },
            _engine.Lanes[(strip, 0, 0u)].Select(p => (p.Beat, Math.Round(p.Value, 3), p.Shape)));
        // Left and Right go from point to point; Shift with Up and Down turn its shape, Control nudge its value.
        ui.Press("left");
        ui.Expect("bar 1 beat 1, minus 6 dB, linear");
        ui.Press("shift+down");
        ui.Expect("slow start");
        ui.Press("ctrl+up");
        ui.Expect("minus 5 dB");
        ui.Press("right");
        ui.Expect("bar 2 beat 1, minus 12 dB, linear");
        ui.Press("right");
        ui.Expect("Last point");
        // The digits set the grid here too, and P moves a point by it.
        ui.Press("4");
        ui.Expect("quarter");
        ui.Press("p");
        ui.Expect("bar 2 beat 2");
        ui.Press("ctrl+a");
        ui.Expect("2 points selected");
        ui.Press("ctrl+c");
        ui.Expect("Copied 2 points");
        ui.Press("delete");
        ui.Expect("2 points deleted");
        ui.Wait(10);
        Assert.False(_engine.Lanes.ContainsKey((strip, 0, 0u)));
        ui.Press("ctrl+v");
        ui.Expect("Pasted 2 points");
        ui.Press("escape");
        ui.Expect("timeline inside C 4 whole, 1 beat in");
        // Every change was a step of undo.
        ui.Press("ctrl+z");
        ui.Expect("Undid automation");
    }

    [Fact]
    public void APointBelongsToItsBarAndIsPlayedEachTimeTheBarIs()
    {
        var score = Score.New();
        score.EnsureBars(2);
        score.Bars[0].RepeatEnd = 2;
        var mixer = new Mixer(_engine, () => "");
        mixer.Reconcile(score);
        var strip = mixer.StripOfPart(0)!.Value;
        mixer.Setting(StripRef.Part(0)).Lanes.Add(new LaneSetting
        {
            Target = LaneSetting.Pan,
            Points = { new LanePoint { Bar = 0, Num = 1, Den = 4, Value = -1, Shape = 0 }, new LanePoint { Bar = 1, Value = 1 } },
        });
        _engine.Params["filter cutoff"] = 9;
        mixer.Setting(StripRef.Part(0)).Lanes.Add(new LaneSetting
        {
            Target = LaneSetting.Instrument, Name = "filter cutoff", Points = { new LanePoint { Bar = 1, Value = 0.25 } },
        });
        mixer.Setting(StripRef.Part(0)).Lanes.Add(new LaneSetting
        {
            Target = LaneSetting.Effect, Name = "gone", Points = { new LanePoint { Bar = 0, Value = 0.5 } },
        });
        mixer.SyncLanes(Playback.Perform(score));
        // The first bar is played twice, then the second.
        Assert.Equal(new[] { (1.0, -1.0, 0), (5.0, -1.0, 0), (8.0, 1.0, 1) }, _engine.Lanes[(strip, 1, 0u)]);
        // A plugin's parameter is found by its name; one it no longer shows is not played, and is kept.
        Assert.Equal(new[] { (8.0, 0.25, 1) }, _engine.Lanes[(strip, 2, 9u)]);
        Assert.Equal(3, _engine.Lanes.Count + 1);
        Assert.Equal(3, mixer.Setting(StripRef.Part(0)).Lanes.Count);
        // A lane goes to the file with the mix, and comes back.
        var back = Mixer.Read(mixer.Save(score));
        Assert.Equal(new[] { (0, 0.25, -1.0, 0), (1, 0.0, 1.0, 1) },
            back.Parts[0].Lanes[0].Points.Select(p => (p.Bar, p.Offset.ToDouble(), p.Value, p.Shape)));
        // Taken away, the engine's goes too.
        mixer.Setting(StripRef.Part(0)).Lanes.Clear();
        mixer.SyncLanes(Playback.Perform(score));
        Assert.Empty(_engine.Lanes);
    }

    [Fact]
    public void ProjectSettingsAreTheFirstBars()
    {
        using var ui = Start();
        ui.Press("alt+enter");
        ui.Expect("Tempo edit selected 120");
        ui.Press("ctrl+a");
        ui.Type("90");
        ui.Press("tab");
        ui.Press("ctrl+a");
        ui.Type("3/4");
        ui.Press("tab");
        ui.Expect("Key list C Major, A Minor");
        ui.Press("down");
        ui.Expect("G Major, E Minor");
        ui.Press("enter");
        ui.Expect("tempo 90, 3 4 time, G Major, E Minor");
        ui.Press("ctrl+shift+j");
        ui.Expect("bar 1 beat 1 0%. G major, E minor, 3 4 time, tempo 90");
    }

    [Fact]
    public void RecordingWithNoKeyboardSaysSo()
    {
        using var ui = Start();
        ui.Press("f9");
        ui.Expect("No MIDI keyboard was found");
    }

    [Fact]
    public void InStepModeAKeyOfTheKeyboardIsANoteTyped()
    {
        _engine.Keyboard = true;
        using var ui = Start();
        ui.Press("f8");
        ui.Expect("Step entry: each key of the keyboard is a note typed");
        _engine.Keys.Add(new KeyEvent(0, 61, 0.8f, false));
        ui.Wait(10);
        ui.Expect("C sharp 4");
        // With Shift held, the next keys join one chord.
        ui.Down(KeyCombo.Plain(Key.Shift));
        _engine.Keys.Add(new KeyEvent(0, 64, 0.8f, false));
        ui.Wait(10);
        ui.Expect("E 4");
        _engine.Keys.Add(new KeyEvent(0, 67, 0.8f, false));
        ui.Wait(10);
        ui.Expect("G 4");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Keys(ui, "home", "right");
        ui.Expect("E 4, G 4 quarter");
        ui.Press("f8");
        ui.Expect("Live: the keyboard plays, and Record writes down what it played");
    }

    /// <summary>The whole way through CalmDAW itself, with no device: the
    /// score's notes go to the native engine, which renders them with
    /// its saw to a file. Passes having done nothing on a machine where
    /// the library has not been built.</summary>
    [Fact]
    public void TheNativeEngineRendersTheScoreToAFile()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, CalmDawEngine.LibraryFileName)))
            return;
        var score = Score.New();
        score.Place(score.Tracks[0], new Pos(0, Fraction.Zero), new Fraction(1, 4), new[] { new Pitch(0, 0, 4), new Pitch(2, 0, 4) });
        score.Place(score.Tracks[0], new Pos(0, new Fraction(1, 4)), new Fraction(1, 4), new[] { new Pitch(4, 0, 4) });
        using var engine = new CalmDawEngine(48000.0);
        var mixer = new Mixer(engine, () => "");
        mixer.Reconcile(score);
        var playback = new Playback(engine, () => 0);
        playback.Sync(score, mixer.StripOfPart);
        var bus = mixer.AddBus("Room");
        mixer.Setting(StripRef.Part(0)).Sends.Add(new SendSetting { Bus = bus.Id, Db = -6 });
        mixer.Reconcile(score);
        mixer.Changed(StripRef.Part(0), routing: true);

        var path = Path.Combine(_folder, "out.wav");
        Assert.Null(engine.Bounce(path, 0, playback.Performance.Length, 0.5));
        var bytes = File.ReadAllBytes(path);
        // Four beats at 120 and half a second: 2.5 s of two channels of 32-bit floats.
        Assert.Equal(44 + 120_000 * 8, bytes.Length);
        var samples = new float[(bytes.Length - 44) / 4];
        Buffer.BlockCopy(bytes, 44, samples, 0, samples.Length * 4);
        float Loudest(int fromFrame, int toFrame) => samples.Skip(fromFrame * 2).Take((toFrame - fromFrame) * 2).Max(Math.Abs);
        Assert.InRange(Loudest(0, 24_000), 0.01f, 1f);      // the chord
        Assert.InRange(Loudest(24_000, 48_000), 0.01f, 1f); // the note after it
        Assert.True(Loudest(100_000, 120_000) < 1e-3f, "silent by the end");
        // The engine refuses what would have a strip hear itself, and says why.
        Assert.Equal("a strip cannot hear itself", engine.SetSend(mixer.StripOf(StripRef.Bus(bus.Id))!.Value, mixer.StripOfPart(0)!.Value, 0, 1));
        Assert.Null(engine.PluginState(mixer.StripOfPart(0)!.Value, effect: false));
    }

    /// <summary>The engine heard through this machine's sound device, with
    /// the master turned right down so nothing is heard: the device asks
    /// the native library for sound, and the song moves on. Only where
    /// MUSICEDITOR_DEVICE is set, since a test machine may have no device;
    /// SRUI's native libraries (its native\out folder) must then be on the
    /// path, as the headless suite carries none of them.</summary>
    [Fact]
    public void TheDeviceDrivesTheEngine()
    {
        if (Environment.GetEnvironmentVariable("MUSICEDITOR_DEVICE") is null)
            return;
        var app = SruiApp.Headless();
        using var engine = new CalmDawEngine(app);
        engine.SetGain(0, 0);
        var strip = engine.AddStrip(bus: false);
        engine.SetNotes(strip, new[] { new EngineNote(0, 1, 60, 0.8f) });
        engine.Play(0, 0);
        var before = engine.Beat;
        Thread.Sleep(500);
        engine.Tick();
        var after = engine.Beat;
        engine.Stop();
        // Half a second at 120 is a beat, less what the device holds.
        Assert.InRange(after - before, 0.7, 1.2);
    }

    /// <summary>CalmSynth's controller built in, the whole way through:
    /// the real engine with no device, the real plugin, and its patch
    /// tree reached over the controller's own socket. Passes having done
    /// nothing where the library or the plugin has not been built.</summary>
    [Fact]
    public void CalmSynthsTreeIsATabAway()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, CalmDawEngine.LibraryFileName))
            || !Mixer.PluginExists(Path.Combine(AppContext.BaseDirectory, "clap", "CalmSynth.clap")))
            return;
        using var ui = new ShellTestUi(MusicEditorProgram.Create(_ => new CalmDawEngine(48000.0)));
        ui.Spawn(MusicEditorProgram.ProgramName);
        // The plugin connects from a thread of its own, in its own time.
        void LetItConnect()
        {
            for (var i = 0; i < 100; i++)
            {
                Thread.Sleep(20);
                ui.Wait(25);
            }
        }
        LetItConnect();
        // Past the track list is the instrument's patch.
        ui.Press("tab");
        ui.Expect("Tracks list Track 1");
        ui.Press("tab");
        Assert.StartsWith("Instrument tree view ", ui.Spoken().Single());
        ui.Press("down");
        var line = ui.Spoken().Single();
        // A Tab on from the trees is the automation of the line the tree is on.
        // On a line that cannot be automated there is nothing after the tree.
        ui.Press("tab");
        ui.Expect("timeline bar 1, empty, 4 beats");
        // The mixer has the tree too, after its controls, on the line it was left on.
        ui.Press("alt+p");
        ui.Expect("Track 1 Volume slider 0 dB");
        Keys(ui, "tab", "tab", "tab", "tab", "tab", "tab");
        ui.Expect($"Instrument tree view {line}");
        ui.Press("tab");
        ui.Expect("Close button");
        // And it is back in the window once the dialog has gone.
        ui.Press("escape");
        ui.Wait(10);
        Keys(ui, "tab", "tab");
        ui.Expect($"Instrument tree view {line}");
        // An effect is a second tree after it.
        ui.Press("ctrl+shift+e");
        ui.Expect("Effect on Track 1");
        LetItConnect();
        ui.Press("tab");
        Assert.StartsWith("Effect tree view ", ui.Spoken().Single());
    }

    /// <summary>The instrument every track starts with, in the real
    /// plugin: the patch built in loads, plays the score to a file, and
    /// counts as untouched. Passes having done nothing where the
    /// library or the plugin has not been built.</summary>
    [Fact]
    public void TheInstrumentEveryTrackStartsWithPlaysInCalmSynth()
    {
        var plugin = Path.Combine(AppContext.BaseDirectory, "clap", "CalmSynth.clap");
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, CalmDawEngine.LibraryFileName)) || !Mixer.PluginExists(plugin))
            return;
        var score = Score.New();
        score.Place(score.Tracks[0], new Pos(0, Fraction.Zero), new Fraction(1, 2), new[] { new Pitch(0, 0, 4), new Pitch(4, 0, 4) });
        using var engine = new CalmDawEngine(48000.0);
        var mixer = new Mixer(engine, () => plugin);
        mixer.Reconcile(score);
        Assert.Empty(mixer.Problems);
        var playback = new Playback(engine, () => 0);
        playback.Sync(score, mixer.StripOfPart);
        var path = Path.Combine(_folder, "saw.wav");
        Assert.Null(engine.Bounce(path, 0, playback.Performance.Length, 1));
        var bytes = File.ReadAllBytes(path);
        var samples = new float[(bytes.Length - 44) / 4];
        Buffer.BlockCopy(bytes, 44, samples, 0, samples.Length * 4);
        // Two notes of the saw patch: well above silence, well under full scale.
        Assert.InRange(samples.Take(48_000 * 2).Max(Math.Abs), 0.03f, 0.9f);
        Assert.True(samples.Skip(samples.Length - 9_600).Max(Math.Abs) < 0.01f, "died away by the end");
        // Nobody has changed its patch, so there is nothing of it to keep.
        Assert.False(mixer.HasSomethingToKeep(score));
        Assert.Empty(mixer.Save(score));
        // Its filter's cutoff is a parameter the plugin shows its host, worded in hertz,
        // and a lane of it is played without complaint.
        var strip = mixer.StripOfPart(0)!.Value;
        var cutoff = engine.FindParam(strip, effect: false, "filter cutoff");
        Assert.NotNull(cutoff);
        var worded = engine.ParamText(strip, false, cutoff.Value.Id, 0.5)!;
        Assert.EndsWith("Hz", worded);
        Assert.Equal(0.5, engine.ParseParam(strip, false, cutoff.Value.Id, worded)!.Value, 3);
        mixer.Setting(StripRef.Part(0)).Lanes.Add(new LaneSetting
        {
            Target = LaneSetting.Instrument, Name = "filter cutoff",
            Points = { new LanePoint { Bar = 0, Value = 0.0 }, new LanePoint { Bar = 0, Num = 1, Den = 2, Value = 0.3 } },
        });
        mixer.SyncLanes(playback.Performance);
        Assert.Null(engine.Bounce(Path.Combine(_folder, "swept.wav"), 0, playback.Performance.Length, 1));
        mixer.Setting(StripRef.Part(0)).Lanes.Clear();
        mixer.SyncLanes(playback.Performance);
    }
}
