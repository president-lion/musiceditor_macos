using System.Diagnostics;
using System.Text.Json.Serialization;
using Lightspeed.Core;
using Lightspeed.Files;
using Srui;
using EmbeddedController = Lightspeed.CalmSynth.EmbeddedController;

// The loader reads this one attribute rather than scanning every type.
[assembly: ProgramAssembly(typeof(Lightspeed.MusicEditor.MusicEditorEntry))]

namespace Lightspeed.MusicEditor;

/// <summary>Music Editor - notation written by ear: a track list and a
/// timeline, MusicXML files, sound through CalmDAW, print through MuseScore.</summary>
public sealed class MusicEditorEntry : IProgramEntry
{
    /// <inheritdoc/>
    public IEnumerable<ProgramDefinition> Programs(ProgramServices services) =>
        new[] { MusicEditorProgram.Create(index: services.Index) };
}

public static class MusicEditorProgram
{
    public const string ProgramName = "Music Editor";
    public const string Extension = "mxl";
    public const string PlainExtension = "musicxml";

    /// <summary>The registration. Tests call this directly and hand the
    /// result to <c>ShellTestUi</c>.</summary>
    /// <param name="engine">What makes the sound; CalmDAW when null, and
    /// silence where CalmDAW cannot be loaded.</param>
    /// <param name="index">The shell's index, which the file dialogs
    /// browse; without it there is no Open or Save As.</param>
    /// <param name="render">Turns a MusicXML file into the file named,
    /// returning null or why it could not; MuseScore when null.</param>
    public static ProgramDefinition Create(Func<SruiApp, IEngine>? engine = null, FileIndexService? index = null,
        Func<string, string, string, string?>? render = null) => new()
    {
        Name = ProgramName,
        Tagline = "Write music in notation by ear",
        SettingsKey = "musiceditor",
        Capabilities = new Capability[]
        {
            new Capability.OpensFiles(Extension, PlainExtension),
            new Capability.DeclaresSettings(DeclareSettings),
        },
        Build = context => _ = new Instance(context, engine ?? StartEngine, index, render ?? MuseScore.Render),
    };

    /// <summary>CalmDAW, or silence with the reason kept to be said.</summary>
    private static IEngine StartEngine(SruiApp app)
    {
        try
        {
            return new CalmDawEngine(app);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                                      or InvalidOperationException or Srui.Audio.AudioException)
        {
            return new SilentEngine { Why = e.Message };
        }
    }

    private static IReadOnlyList<SettingDescriptor> DeclareSettings(Shell shell)
    {
        var s = shell.Settings.Get("musiceditor", MusicEditorJsonContext.Default.MusicEditorSettings);
        return new SettingDescriptor[]
        {
            new SettingDescriptor.Choice(
                "Note value names",
                "Whether a note is a quarter or a crotchet.",
                Options: () => new[] { "Whole, half, quarter", "Semibreve, minim, crotchet" },
                Get: () => s.BritishNames ? 1 : 0,
                Set: i =>
                {
                    s.BritishNames = i == 1;
                    return null;
                })
            {
                Keywords = new[] { "music", "crotchet", "quaver", "quarter", "names", "british", "american" },
            },
            new SettingDescriptor.Toggle(
                "Play notes as the cursor moves",
                "Landing on a note or chord in the timeline sounds it.",
                Get: () => s.SoundMoves,
                Set: v =>
                {
                    s.SoundMoves = v;
                    return null;
                })
            {
                Keywords = new[] { "music", "audition", "sound", "cursor" },
            },
            new SettingDescriptor.Text(
                "MuseScore program",
                "The MuseScore 4 program that prints scores. Blank looks in the usual place.",
                Get: () => s.MuseScorePath,
                Set: v =>
                {
                    s.MuseScorePath = v.Trim();
                    return null;
                })
            {
                Keywords = new[] { "music", "musescore", "print", "pdf" },
            },
            new SettingDescriptor.Text(
                "MIDI keyboard",
                "The name of the MIDI input to play and record from. Blank takes the first there is.",
                Get: () => s.MidiInput,
                Set: v =>
                {
                    s.MidiInput = v.Trim();
                    return null;
                })
            {
                Keywords = new[] { "music", "midi", "keyboard", "record", "input" },
            },
            new SettingDescriptor.Text(
                "CalmSynth plugin",
                "The CalmSynth.clap file instruments and effects are made from. Blank looks where CalmSynth puts it.",
                Get: () => s.PluginPath,
                Set: v =>
                {
                    s.PluginPath = v.Trim().Trim('"');
                    return null;
                })
            {
                Keywords = new[] { "music", "calmsynth", "clap", "plugin", "instrument", "effect" },
            },
        };
    }

    private static readonly string[] MajorKeyNames =
        { "C Flat", "G Flat", "D Flat", "A Flat", "E Flat", "B Flat", "F", "C", "G", "D", "A", "E", "B", "F Sharp", "C Sharp" };

    private static readonly string[] MinorKeyNames =
        { "A Flat", "E Flat", "B Flat", "F", "C", "G", "D", "A", "E", "B", "F Sharp", "C Sharp", "G Sharp", "D Sharp", "A Sharp" };

    private static readonly (int Beats, int Unit)[] CommonTimes =
        { (4, 4), (3, 4), (2, 4), (2, 2), (6, 8), (9, 8), (12, 8), (5, 4), (3, 8) };

    /// <summary>One running instance: one score.</summary>
    private sealed class Instance
    {
        private readonly ProgramContext _context;
        private readonly SruiApp _app;
        private readonly MusicEditorSettings _settings;
        private readonly FileDialogs? _dialogs;
        private readonly Func<string, string, string, string?> _render;
        private readonly Session _session = new();
        private readonly IEngine _engine;
        private readonly Mixer _mixer;
        private readonly Playback _playback;
        private readonly TimelineView _timeline;
        private readonly ListBox _tracks;
        private string? _path;
        private long _savedVersion;
        private long _savedMix;
        private long _syncedVersion = -1;
        private int _liveStrip = -1;
        private bool _recording;
        private Pos _recordFrom;
        private double _recordFromBeat;
        private readonly List<KeyEvent> _take = new();
        private Task<string?>? _bouncing;
        private string _bouncingName = "";
        private Task<string?>? _rendering;
        private string _renderingName = "";

        public Instance(ProgramContext context, Func<SruiApp, IEngine> engine, FileIndexService? index,
            Func<string, string, string, string?> render)
        {
            _context = context;
            _app = context.App;
            _engine = engine(_app);
            _render = render;
            _settings = context.Settings(MusicEditorJsonContext.Default.MusicEditorSettings);
            _dialogs = index is null ? null : new FileDialogs(_app, index, context.Shell.Bindings);
            // The plugin is the one that travels with the controller built
            // in, so the two are one build; else where CalmSynth installs it.
            _mixer = new Mixer(_engine, () => _settings.PluginPath.Length > 0 ? _settings.PluginPath
                : EmbeddedController.PluginPath ?? Mixer.UsualPluginPath);
            // The mix is undone with the score: each step of undo keeps the
            // mix as it was, and puts it back with the score it was kept with.
            _session.Keep = () => _mixer.Mix.Clone();
            _session.PutBack = kept =>
            {
                if (kept is Mix mix)
                    _mixer.Restore(mix, _session.Score);
            };
            _tagPrefix = $"musiceditor{Environment.ProcessId:x}-{Interlocked.Increment(ref _instancesMade)}";
            // The controller is built in only where there is a real engine
            // for its instances to live in.
            if (_engine is CalmDawEngine)
            {
                var socket = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CalmSynth", $"{_tagPrefix}.sock");
                _controller = new EmbeddedController(context, index, socket, "musiceditor-calmsynth");
                _mixer.BeforeLoad = (strip, effect) => _controller.Expect(Tag(strip, effect));
            }
            _playback = new Playback(_engine, () => _app.PreciseNow.TotalMilliseconds) {
                Metronome = (MetronomeMode)Math.Clamp(_settings.MetronomeMode, 0, 2),
                ClickDivisions = _settings.MetronomeDivisions,
            };
            _engine.SetClickGain(Mixer.Gain(_settings.MetronomeDb));
            _session.Names = _settings.BritishNames ? Names.British : Names.American;
            _savedVersion = _session.Version;

            _timeline = new TimelineView(_app, _session, context.Shell.Bindings)
            {
                Sound = Audition,
                SoundsMoves = () => _settings.SoundMoves,
                TogglePlay = () => TogglePlay(fromStart: false),
                Playhead = () => _playback.Playhead(_session.Score),
                Jump = AskJump,
                AskGrid = AskGrid,
                AskHumanize = AskHumanize,
                ScoreChanged = OnScoreChanged,
            };
            _tracks = new ListBox(_app, "Tracks", TrackNames());
            _tracks.Changed += () =>
            {
                // A bus or the master is chosen for the mixer's sake, and
                // leaves the timeline on its track.
                if (_tracks.SelectedIndex == _session.TrackIndex || _tracks.SelectedIndex < 0
                    || _tracks.SelectedIndex >= _session.Score.Tracks.Count)
                    return;
                _session.TrackIndex = _tracks.SelectedIndex;
                _timeline.Reset();
            };
            _timeline.Focus();

            _app.StartTicker(5).Tick += Pulse;
            context.Hosted.Closed += () =>
            {
                _playback.Stop();
                _engine.Dispose();
            };
            // The keyboard is one program's at a time; whichever score was
            // opened first has it until it closes.
            context.Hosted.Activated += OpenKeyboard;
            OpenKeyboard();
            Sync();
            context.CloseGuard = OnCloseRequested;
            BuildCommands();
            if (context.Argument is { Length: > 0 } path)
                Load(path);
            UpdateTaskName();
        }

        // -- CalmSynth's trees --

        private static int _instancesMade;
        private readonly string _tagPrefix;
        private readonly EmbeddedController? _controller;

        /// <summary>The dialog the trees are in while one that shows them
        /// is open, and the strip they are then of.</summary>
        private IWidgetContainer? _treeHome;
        private StripRef? _treeStrip;

        /// <summary>The strip whose trees are shown in the window: the one
        /// last chosen from the timeline or the track list, so that going
        /// into a tree does not change whose it is.</summary>
        private StripRef _treeTarget = StripRef.Master;
        private IWidgetContainer? _treesIn;
        private readonly List<string> _treesShown = new();

        /// <summary>Which strip's plugin each tree shown is of, and the
        /// tree the player was last in: the automation lane beside the
        /// trees is of the parameter that tree's cursor is on.</summary>
        private readonly Dictionary<string, (StripRef Strip, bool Effect)> _treeOf = new();
        private string? _lastTree;
        private EnvelopeView? _envelope;

        /// <summary>What an instance of CalmSynth on a strip calls itself
        /// to the controller built in, which is how its tree is found.</summary>
        private string Tag(StripRef strip, bool effect) => $"{_tagPrefix}-{strip.Kind}{strip.Id}-{(effect ? "e" : "i")}";

        /// <summary>Keeps the patch trees shown those of the strip the
        /// user is on: its instrument's, then its effect's, each once its
        /// instance has connected, a Tab on from the track list; or in the
        /// dialog that has them while it is open. A tree that stays is not
        /// touched, so the cursor in it stays where it is.</summary>
        private void PlaceTrees()
        {
            if (_controller is null)
                return;
            if (_treeStrip is null && (_timeline.IsFocused || _tracks.IsFocused))
                _treeTarget = Target();
            var strip = _treeStrip ?? _treeTarget;
            var home = _treeHome ?? _app;
            var wanted = new List<(string Tag, string Name)>();
            // A strip that has gone, as a bus deleted, has no trees.
            if (_mixer.StripOf(strip) is not null)
            {
                var setting = _mixer.Setting(strip);
                if (strip.IsPart)
                    wanted.Add((Tag(strip, false), "Instrument"));
                if (setting.Effect is not null)
                    wanted.Add((Tag(strip, true), "Effect"));
                foreach (var (tag, name) in wanted)
                    _treeOf[tag] = (strip, name == "Effect");
                wanted.RemoveAll(w => !_controller.Has(w.Tag));
            }
            foreach (var gone in _treesShown.Where(t => wanted.All(w => w.Tag != t)).ToList())
            {
                _controller.Hide(gone);
                _treesShown.Remove(gone);
            }
            // Somewhere new: every tree is made there, each from where it was.
            if (!ReferenceEquals(home, _treesIn))
            {
                if (_treeHome is null && _app.HasOpenDialog)
                    return;
                _treesShown.Clear();
                _treesIn = home;
            }
            // A widget made in the window while a dialog is open is made in
            // the dialog's layer, and goes when it closes: the window's trees
            // wait until there is none.
            if (_treeHome is null && _app.HasOpenDialog)
                return;
            var shown = false;
            foreach (var (tag, name) in wanted.Where(w => !_treesShown.Contains(w.Tag)))
                if (_controller.Show(tag, home, name) is not null)
                {
                    _treesShown.Add(tag);
                    shown = true;
                }
            foreach (var tag in _treesShown)
                if (_controller.Focused(tag))
                    _lastTree = tag;
            if (_lastTree is null || !_treesShown.Contains(_lastTree))
                _lastTree = _treesShown.FirstOrDefault();
            // The lane of what the tree's cursor is on is a Tab on from the
            // trees, in the window, and there only while that line is one
            // that can be automated: made again after the trees whenever
            // one of them is, so that it stays after them. One the player
            // is in is left until they leave it.
            var automatable = _treeHome is null && _treesShown.Count > 0 && ParameterLane() is not null;
            if (!automatable && _envelope is { IsFocused: false })
            {
                _envelope.Remove();
                _envelope = null;
            }
            else if (automatable && (shown || _envelope is null) && !_app.HasOpenDialog)
            {
                _envelope?.Remove();
                _envelope = new EnvelopeView(_app, _session, _timeline, ParameterLane);
            }
        }

        // -- Automation --

        private void LaneChanged()
        {
            _mixer.SyncLanes(_playback.Performance);
            _mixer.Touch();
            UpdateTaskName();
        }

        private LaneSetting? LaneOf(StripRef strip, int target, string name, bool make)
        {
            var lanes = _mixer.Setting(strip).Lanes;
            var lane = lanes.FirstOrDefault(l => l.Target == target && l.Name == name);
            if (lane is null && make)
                lanes.Add(lane = new LaneSetting { Target = target, Name = name });
            return lane;
        }

        /// <summary>A number at the start of what was typed, as "-6 dB" or "30".</summary>
        private static double? Number(string text)
        {
            var end = 0;
            while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] is '-' or '.' or '+'))
                end++;
            return double.TryParse(text[..end], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
        }

        /// <summary>The lane of a strip's fader, in dB, or of its pan.</summary>
        private LaneBinding FaderLane(StripRef strip, bool pan) => new()
        {
            Name = pan ? "Pan" : "Volume",
            Lane = make => LaneOf(strip, pan ? LaneSetting.Pan : LaneSetting.Gain, "", make),
            Say = pan ? Mixer.PanName : Mixer.Db,
            Parse = text => pan
                ? text.StartsWith("cent", StringComparison.OrdinalIgnoreCase) ? 0
                    : Number(text) is { } percent
                        ? (text.Contains("left", StringComparison.OrdinalIgnoreCase) ? -Math.Abs(percent) : percent) / 100 : null
                : text.StartsWith("off", StringComparison.OrdinalIgnoreCase) ? -90
                    : text.StartsWith("minus", StringComparison.OrdinalIgnoreCase) && Number(text[5..].Trim()) is { } under ? -under
                    : text.StartsWith("plus", StringComparison.OrdinalIgnoreCase) ? Number(text[4..].Trim()) : Number(text),
            Current = () => pan ? _mixer.Setting(strip).Pan : _mixer.Setting(strip).Db,
            Min = pan ? -1 : -90,
            Max = pan ? 1 : 12,
            Step = pan ? 0.05 : 1,
            Remember = what => _session.Remember(what, aside: true),
            Changed = LaneChanged,
            Ask = Ask,
        };

        /// <summary>The lane of the parameter the cursor of the tree last
        /// in is on, found among its plugin's by name; null on a line the
        /// plugin gives its host no parameter for.</summary>
        private LaneBinding? ParameterLane()
        {
            if (_controller is null || _lastTree is not { } tag || !_treeOf.TryGetValue(tag, out var of)
                || _controller.Parameter(tag) is not { } name || _mixer.StripOf(of.Strip) is not { } strip
                || _engine.FindParam(strip, of.Effect, name) is not var (id, min, max))
                return null;
            return new LaneBinding
            {
                Name = name,
                Lane = make => LaneOf(of.Strip, of.Effect ? LaneSetting.Effect : LaneSetting.Instrument, name, make),
                Say = value => _engine.ParamText(strip, of.Effect, id, value)
                    ?? value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                Parse = text => _engine.ParseParam(strip, of.Effect, id, text),
                Current = () => _engine.ParamValue(strip, of.Effect, id) ?? min,
                Min = min,
                Max = max,
                Step = (max - min) / 100,
                Remember = what => _session.Remember(what, aside: true),
                Changed = LaneChanged,
                Ask = Ask,
            };
        }

        /// <summary>Puts a strip's trees in a dialog for as long as it is
        /// open; <see cref="ReleaseTrees"/> puts them back.</summary>
        private void HoldTrees(IWidgetContainer dialog, StripRef strip)
        {
            _treeHome = dialog;
            _treeStrip = strip;
            PlaceTrees();
        }

        /// <summary>Takes the trees out of the dialog, which is about to
        /// close; the next tick, with it gone, puts them back in the window.</summary>
        private void ReleaseTrees()
        {
            _treeHome = null;
            _treeStrip = null;
            if (_controller is not null)
                foreach (var tag in _treesShown)
                    _controller.Hide(tag);
            _treesShown.Clear();
            _treesIn = null;
        }

        private void OpenKeyboard()
        {
            if (!_keyboardOpen)
                _keyboardOpen = _engine.OpenMidi(_settings.MidiInput) is null;
        }

        private bool _keyboardOpen;

        /// <summary>Makes the engine's strips and notes those of the
        /// score, and the strip played by hand the current track's.</summary>
        private void Sync()
        {
            _syncedVersion = _session.Version;
            _mixer.Reconcile(_session.Score);
            _playback.Sync(_session.Score, _mixer.StripOfPart);
            _mixer.SyncLanes(_playback.Performance);
            var live = _mixer.StripOfPart(_session.Track.Part) ?? -1;
            if (live != _liveStrip)
                _engine.SetLive(_liveStrip = live);
            if (_mixer.Problems.Count > 0)
            {
                _app.Announce(_mixer.Problems[0]);
                _mixer.Problems.Clear();
            }
        }

        private void Pulse()
        {
            // A plugin's own state changing, as its patch being edited in
            // CalmSynth, is a change to save.
            if (_engine.Tick())
            {
                _mixer.Touch();
                UpdateTaskName();
            }
            if (_session.Version != _syncedVersion
                || (_mixer.StripOfPart(_session.Track.Part) ?? -1) != _liveStrip)
                Sync();
            PlaceTrees();
            _envelope?.Refresh();
            var wasPlaying = _playback.Playing;
            _playback.Tick();
            HearKeys();
            if (wasPlaying && !_playback.Playing && _recording)
                EndTake();
            if (_engine is SilentEngine { Why: { } why } silent)
            {
                silent.Why = null;
                _app.Announce($"No sound: {why}");
            }
            if (_bouncing is { IsCompleted: true } bounced)
            {
                _bouncing = null;
                var trouble = bounced.IsFaulted ? bounced.Exception?.GetBaseException().Message : bounced.Result;
                _app.Announce(trouble is null ? $"Exported {_bouncingName}" : $"Couldn't export {_bouncingName}: {trouble}");
            }
            // The names follow the setting, which the Settings screen can
            // change while this is open.
            _session.Names = _settings.BritishNames ? Names.British : Names.American;
            if (_rendering is { IsCompleted: true } done)
            {
                _rendering = null;
                var problem = done.IsFaulted ? done.Exception?.GetBaseException().Message : done.Result;
                _app.Announce(problem is null ? $"Exported {_renderingName}" : $"Couldn't export {_renderingName}: {problem}");
            }
        }

        /// <summary>The list beside the timeline: the score's tracks, then
        /// the buses, then the master.</summary>
        private IReadOnlyList<string> TrackNames() => _session.Score.Tracks.Select(t => t.Name)
            .Concat(_mixer.Mix.Buses.Select(b => $"{b.Name}, bus")).Append("Master").ToList();

        /// <summary>The strip the mixer's commands act on: in the track
        /// list, the one chosen there; in the timeline, its track's.</summary>
        private StripRef Target()
        {
            var tracks = _session.Score.Tracks.Count;
            var row = _tracks.SelectedIndex;
            if (_tracks.IsFocused && row >= tracks)
                return row - tracks < _mixer.Mix.Buses.Count ? StripRef.Bus(_mixer.Mix.Buses[row - tracks].Id) : StripRef.Master;
            return StripRef.Part(_session.Track.Part);
        }

        private string StripName(StripRef strip) => strip.Kind switch
        {
            'b' => _mixer.Mix.Buses.First(b => b.Id == strip.Id).Name,
            'm' => "Master",
            _ => _session.Score.Tracks.First(t => t.Part == strip.Id) is var t && t.PartName.Length > 0 ? t.PartName : t.Name,
        };

        /// <summary>The track list follows the score: after tracks come,
        /// go, or are renamed, and after an undo.</summary>
        private void SyncTracks()
        {
            var names = TrackNames();
            // A bus or the master stays chosen while the list is where the
            // user is; otherwise the list follows the timeline's track.
            var onStrip = _tracks.IsFocused && _tracks.SelectedIndex >= _session.Score.Tracks.Count
                && _tracks.SelectedItem?.Value is { } chosen ? names.ToList().IndexOf(chosen) : -1;
            _tracks.SetItems(names);
            _session.TrackIndex = Math.Clamp(_session.TrackIndex, 0, _session.Score.Tracks.Count - 1);
            _tracks.SelectedIndex = onStrip >= 0 ? onStrip : _session.TrackIndex;
        }

        private void OnScoreChanged()
        {
            if (!TrackNames().SequenceEqual(_tracks.Items.Select(i => i.Value ?? "")))
                SyncTracks();
            UpdateTaskName();
        }

        private void Audition(IReadOnlyList<Pitch> pitches)
        {
            if (_session.Version != _syncedVersion)
                Sync();
            if (_mixer.StripOfPart(_session.Track.Part) is { } strip)
                _playback.Audition(pitches, strip);
        }

        private void TogglePlay(bool fromStart)
        {
            if (_playback.Playing)
            {
                _playback.Stop();
                if (_recording)
                    EndTake();
                return;
            }
            Sync();
            if (!_playback.Play(_session.Score, fromStart ? new Pos(0, Fraction.Zero) : _session.Pos))
                _app.Announce("Nothing to play from here");
        }

        // -- The keyboard --

        /// <summary>What the MIDI keyboard played since the last look.
        /// Recording, it is kept for the take; stopped, in step mode,
        /// each key is a note typed.</summary>
        private void HearKeys()
        {
            // The keys of the MIDI keyboard, and of the one played from the
            // computer's, which are stamped here as they are pressed.
            IReadOnlyList<KeyEvent> keys = _engine.TakeKeys();
            if (_computerKeys.Count > 0)
            {
                keys = keys.Concat(_computerKeys).OrderBy(k => k.Beat).ToList();
                _computerKeys.Clear();
            }
            if (keys.Count == 0)
                return;
            if (_recording)
            {
                _take.AddRange(keys.Where(k => k.Beat >= _recordFromBeat - 0.25));
                return;
            }
            if (!_settings.KeyboardSteps || _playback.Playing || !_timeline.IsFocused)
                return;
            foreach (var key in keys.Where(k => k.Velocity > 0))
                _timeline.EnterKey(key.Key);
        }

        /// <summary>Starts a take from the cursor, after a bar counted
        /// in; or ends the one under way.</summary>
        private void Record()
        {
            if (_recording)
            {
                _playback.Stop();
                EndTake();
                return;
            }
            if (_playback.Playing)
                _playback.Stop();
            if (!_keyboardOpen && !_computerKeyboard)
            {
                OpenKeyboard();
                if (!_keyboardOpen)
                {
                    _app.Announce("No MIDI keyboard was found");
                    return;
                }
            }
            // The take is one change, begun here: recording at the double
            // barline makes its bar.
            _session.Remember("record");
            _session.Score.EnsureBars(_session.Pos.Bar + 1);
            Sync();
            _engine.TakeKeys();
            _computerKeys.Clear();
            _take.Clear();
            _recordFrom = _session.Pos;
            _recordFromBeat = _playback.Performance.BeatOf(_recordFrom) ?? 0;
            _recording = _playback.Play(_session.Score, _recordFrom, recording: true);
            if (!_recording)
                _session.Revert();
        }

        /// <summary>Writes the take into the score as one change, or takes
        /// the change back where nothing was played.</summary>
        private void EndTake()
        {
            _recording = false;
            _take.AddRange(_engine.TakeKeys());
            _take.AddRange(_computerKeys);
            _computerKeys.Clear();
            var end = _take.Count == 0 ? _recordFromBeat : Math.Max(_take.Max(k => k.Beat), _recordFromBeat);
            var held = Recorder.Pair(_take.Where(k => k.Beat >= _recordFromBeat - 0.25)
                .Select(k => k with { Beat = Math.Max(k.Beat, _recordFromBeat) }), end);
            _take.Clear();
            if (held.Count == 0)
            {
                _session.Revert();
                _app.Announce("Nothing recorded");
                SyncTracks();
                _timeline.Reset();
                _app.Quiet();
                return;
            }
            var score = _session.Score;
            var written = Recorder.Quantise(held, score, _playback.Performance, _timeline.CurrentDuration);
            var outcome = Recorder.Write(score, _session.Track, written);
            _session.Pos = _recordFrom;
            var said = $"Recorded {outcome.Notes} {(outcome.Notes == 1 ? "note" : "notes")}";
            if (outcome.Voices > 0)
                said += $", {outcome.Voices} {(outcome.Voices == 1 ? "voice" : "voices")} added";
            if (outcome.Dropped > 0)
                said += $", {outcome.Dropped} left out";
            _app.Announce(said);
            SyncTracks();
            _timeline.Reset();
            _app.Quiet();
            UpdateTaskName();
        }

        // -- Files --

        private bool Dirty => _session.Version != _savedVersion || _mixer.Version != _savedMix;

        private string DocumentName => _path is null ? "Untitled" : Path.GetFileName(_path);

        private void UpdateTaskName() =>
            _context.Hosted.Name = $"{(Dirty ? "*" : "")}{DocumentName}, {ProgramName}";

        private void Load(string path)
        {
            Score score;
            Dictionary<string, byte[]> extras;
            try
            {
                score = MusicXml.ReadFile(path, out extras);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or Unreadable)
            {
                _app.ShowMessage(e is Unreadable ? e.Message : $"Couldn't open {Path.GetFileName(path)}: {e.Message}");
                return;
            }
            _playback.Stop();
            _recording = false;
            _session.Load(score);
            _mixer.Load(Mixer.Read(extras));
            Sync();
            _path = path;
            _savedVersion = _session.Version;
            _savedMix = _mixer.Version;
            _settings.LastFolder = Path.GetDirectoryName(path) ?? "";
            SyncTracks();
            _timeline.Reset();
            UpdateTaskName();
            _context.Shell.Recency.Touch(path, isDirectory: false);
        }

        /// <summary>The score as it is saved: empty measures at the end
        /// are not part of the piece.</summary>
        private Score ForFile()
        {
            var copy = _session.Score.Clone();
            copy.TrimEnd();
            return copy;
        }

        private void SaveTo(string path, Action? afterSave)
        {
            // A compressed file carries the mix and the plugins' patches
            // beside the score; a plain one is the score alone.
            var compressed = Path.GetExtension(path).Equals(".mxl", StringComparison.OrdinalIgnoreCase);
            var score = ForFile();
            try
            {
                if (compressed)
                    MusicXml.WriteCompressed(path, MusicXml.Write(score), _mixer.Save(score));
                else
                    File.WriteAllText(path, MusicXml.Write(score));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _app.ShowMessage($"Couldn't save {Path.GetFileName(path)}: {e.Message}");
                return;
            }
            if (!compressed && _mixer.HasSomethingToKeep(score))
            {
                // The mix is not in the file, and still wants saving.
                _path = path;
                _savedVersion = _session.Version;
                UpdateTaskName();
                _app.Announce($"Saved {DocumentName} without its mix: a plain MusicXML file holds only the score. Save As an m x l file to keep both.");
                afterSave?.Invoke();
                return;
            }
            _path = path;
            _savedVersion = _session.Version;
            _savedMix = _mixer.Version;
            _settings.LastFolder = Path.GetDirectoryName(path) ?? "";
            UpdateTaskName();
            _context.Shell.Recency.Touch(path, isDirectory: false);
            _app.Announce($"Saved {DocumentName}");
            afterSave?.Invoke();
        }

        private string StartFolder() => FileDialogs.StartFolder(
            _path is null ? null : Path.GetDirectoryName(_path), _settings.LastFolder, FileDialogs.Documents);

        private void Save(Action? afterSave = null)
        {
            if (_path is { } path)
                SaveTo(path, afterSave);
            else
                SaveAs(afterSave);
        }

        private void SaveAs(Action? afterSave = null)
        {
            if (_dialogs is null)
                return;
            _dialogs.PushSaveFile(StartFolder(), _path is null ? "" : DocumentName, picked =>
            {
                if (picked is null)
                    return;
                if (!Path.GetFileName(picked).Contains('.'))
                    picked += "." + Extension;
                SaveTo(picked, afterSave);
            });
        }

        private void Open()
        {
            if (_dialogs is null)
                return;
            void PushDialog() => _dialogs.PushOpenFile(StartFolder(), picked =>
            {
                if (picked is not null)
                    Load(picked);
            });
            if (Dirty)
                _app.Confirm($"Discard unsaved changes to {DocumentName}?", PushDialog);
            else
                PushDialog();
        }

        private void NewScore()
        {
            void Make()
            {
                _playback.Stop();
                _recording = false;
                _session.Load(Score.New());
                _mixer.Load(new Mix());
                Sync();
                _path = null;
                _savedVersion = _session.Version;
                _savedMix = _mixer.Version;
                SyncTracks();
                _timeline.Reset();
                UpdateTaskName();
            }
            if (Dirty)
                _app.Confirm($"Discard unsaved changes to {DocumentName}?", Make);
            else
                Make();
        }

        private bool OnCloseRequested()
        {
            if (!Dirty)
                return true;
            var dialog = _app.OpenDialog();
            _ = new Label(dialog, $"{DocumentName} has unsaved changes.");
            var save = new Button(dialog, "Save");
            var discard = new Button(dialog, "Don't Save");
            var cancel = new Button(dialog, "Cancel");
            save.Activated += () =>
            {
                Save(afterSave: () => _context.Hosted.Close());
                dialog.Close();
            };
            discard.Activated += () =>
            {
                _savedVersion = _session.Version;
                _savedMix = _mixer.Version;
                _context.Hosted.Close();
                dialog.Close();
            };
            cancel.Activated += dialog.Close;
            _app.SetPrimary(save);
            _app.SetCancel(cancel);
            dialog.AnnounceOpened();
            return false;
        }

        /// <summary>Print: the score goes to MuseScore as a file with its
        /// empty space written as rests, and MuseScore lays it out.</summary>
        private void ExportPdf()
        {
            if (_dialogs is null)
                return;
            if (_rendering is not null)
            {
                _app.Announce("Still exporting");
                return;
            }
            var suggested = Path.GetFileNameWithoutExtension(_path ?? "Untitled") + ".pdf";
            _dialogs.PushSaveFile(StartFolder(), suggested, picked =>
            {
                if (picked is null)
                    return;
                if (!Path.GetFileName(picked).Contains('.'))
                    picked += ".pdf";
                var xml = MusicXml.Write(ForFile(), fillGaps: true);
                var program = _settings.MuseScorePath;
                var render = _render;
                var target = picked;
                _renderingName = Path.GetFileName(picked);
                _app.Announce($"Exporting {_renderingName}");
                // The worker holds strings and the renderer, nothing of
                // this instance.
                _rendering = Task.Run(() => render(program, xml, target));
            });
        }

        // -- Dialogs --

        /// <summary>A box with what is there now in it, and OK: the box is
        /// the whole prompt. <paramref name="take"/> returns null, or what
        /// is wrong, which is said and leaves the dialog open.</summary>
        private void Ask(string current, Func<string, string?> take)
        {
            var dialog = _app.OpenDialog();
            var box = new EditBox(dialog, "") { Text = current };
            var ok = new Button(dialog, "OK");
            ok.Activated += () =>
            {
                if (take(box.Text.Trim()) is { } problem)
                {
                    _app.Announce(problem);
                    return;
                }
                dialog.Close();
            };
            _app.SetPrimary(ok);
            box.Focus();
            dialog.AnnounceOpened();
        }

        private void AskJump()
        {
            var pos = _session.Pos;
            var time = _session.Score.TimeAt(pos.Bar);
            var beat = pos.Offset / time.Beat + Fraction.One;
            var current = beat.IsWhole
                ? $"{pos.Bar + 1}.{beat.Num}"
                : $"{pos.Bar + 1} {beat.ToDouble().ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";
            Ask(current, text =>
            {
                var split = text.IndexOfAny(new[] { ' ', '.', ':' });
                var measureText = split < 0 ? text : text[..split];
                var beatText = split < 0 ? "1" : text[(split + 1)..].Trim();
                if (!int.TryParse(measureText, out var measure) || measure < 1 || ParseDecimal(beatText) is not { } beats
                    || beats < Fraction.One)
                    return "Type a bar, or a bar and a beat, like 5 or 5.3";
                var bar = measure - 1;
                var offset = (beats - Fraction.One) * _session.Score.TimeAt(bar).Beat;
                return _timeline.JumpTo(bar, offset) ? null : "There is no such place";
            });
        }

        /// <summary>The grid, typed as a fraction of a whole note: two
        /// numbers with anything between them, or one for one over it.</summary>
        private void AskGrid() => Ask(_timeline.GridText, text =>
        {
            var numbers = text.Split(new[] { ' ', '/', ':', ',', '.', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (numbers.Length is < 1 or > 2 || numbers.Any(n => n.Length > 4 || !n.All(char.IsAsciiDigit)))
                return "Type a length as a fraction of a whole note, like 1/8";
            var top = numbers.Length == 2 ? long.Parse(numbers[0]) : 1;
            var bottom = long.Parse(numbers[^1]);
            if (top == 0 || bottom == 0)
                return "Type a length as a fraction of a whole note, like 1/8";
            if (_timeline.SetGrid(new Fraction(top, bottom)) is { } problem)
                return problem;
            _app.Announce(_timeline.GridName);
            return null;
        });

        /// <summary>What the piece starts with: its tempo, its time
        /// signature and its key, which are the first bar's.</summary>
        private void ProjectSettings()
        {
            var score = _session.Score;
            var dialog = _app.OpenDialog();
            var tempo = new EditBox(dialog, "Tempo")
            {
                Text = score.TempoAt(0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
            };
            var time = new EditBox(dialog, "Time signature") { Text = $"{score.TimeAt(0).Beats}/{score.TimeAt(0).Unit}" };
            var keys = Enumerable.Range(-7, 15).Select(f => $"{MajorKeyNames[f + 7]} Major, {MinorKeyNames[f + 7]} Minor").ToList();
            var key = new ListBox(dialog, "Key", keys);
            key.SelectedIndex = Math.Clamp(score.KeyAt(0).Fifths + 7, 0, 14);
            var ok = new Button(dialog, "OK");
            var cancel = new Button(dialog, "Cancel");
            ok.Activated += () =>
            {
                if (!double.TryParse(tempo.Text.Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var bpm) || bpm < 10 || bpm > 400)
                {
                    _app.Announce("Type the tempo in quarter notes a minute, from 10 to 400");
                    return;
                }
                var parts = time.Text.Split(new[] { '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 || !int.TryParse(parts[0], out var beats) || !int.TryParse(parts[1], out var unit)
                    || beats < 1 || beats > 32 || unit is not (1 or 2 or 4 or 8 or 16 or 32))
                {
                    _app.Announce("Type a time signature like 3/4");
                    return;
                }
                var signature = new TimeSig(beats, unit);
                if (signature != score.TimeAt(0) && score.TimeWouldCut(0, signature))
                {
                    _app.Announce($"{Words.Time(signature)} would cut notes off. Shorten or delete what is past its end first.");
                    return;
                }
                var fifths = Math.Max(0, key.SelectedIndex) - 7;
                dialog.Close();
                Change("project settings", $"{Words.Tempo(bpm)}, {Words.Time(signature)}, {keys[fifths + 7]}", () =>
                {
                    var first = _session.Score.Bars[0];
                    first.Tempo = bpm;
                    first.Time = signature;
                    if (_session.Score.KeyAt(0).Fifths != fifths)
                        first.Key = new KeySig(fifths, false, Paired: true);
                    if (_session.Pos.Bar == 0 && _session.Pos.Offset >= signature.Length)
                        _session.Pos = new Pos(0, Fraction.Zero);
                });
            };
            cancel.Activated += dialog.Close;
            _app.SetPrimary(ok);
            _app.SetCancel(cancel);
            tempo.Focus();
            dialog.AnnounceOpened();
        }

        /// <summary>How much to humanize by, as two sliders, kept for
        /// the next time: nothing in either leaves that side alone.</summary>
        private void AskHumanize()
        {
            var dialog = _app.OpenDialog();
            var timing = new Slider(dialog, "Timing", _settings.HumanizeMilliseconds, 0, 60, 1, 5, " milliseconds");
            var velocity = new Slider(dialog, "Velocity", _settings.HumanizeVelocity, 0, 40, 1, 5);
            var ok = new Button(dialog, "OK");
            var cancel = new Button(dialog, "Cancel");
            ok.Activated += () =>
            {
                _settings.HumanizeMilliseconds = timing.Number;
                _settings.HumanizeVelocity = (int)velocity.Number;
                dialog.Close();
                _timeline.Humanize(timing.Number, (int)velocity.Number);
            };
            cancel.Activated += dialog.Close;
            _app.SetPrimary(ok);
            _app.SetCancel(cancel);
            timing.Focus();
            dialog.AnnounceOpened();
        }

        /// <summary>A decimal as an exact fraction: 2.5 is 5 over 2.</summary>
        private static Fraction? ParseDecimal(string text)
        {
            var point = text.IndexOf('.');
            var digits = point < 0 ? text : text.Remove(point, 1);
            if (digits.Length == 0 || digits.Length > 9 || !digits.All(char.IsAsciiDigit))
                return null;
            var places = point < 0 ? 0 : text.Length - point - 1;
            return new Fraction(long.Parse(digits), (long)Math.Pow(10, places));
        }

        // -- Events and tracks --

        /// <summary>A change to the score from a command: kept for undo,
        /// said, and the timeline read again where it now differs.</summary>
        private void Change(string what, string said, Action change)
        {
            _session.Remember(what);
            change();
            _app.Announce(said);
            SyncTracks();
            _timeline.Reset();
            _app.Quiet();
            UpdateTaskName();
        }

        private int EventBar()
        {
            var bar = _session.Pos.Bar;
            _session.Score.EnsureBars(bar + 1);
            return bar;
        }

        private void SetKey(KeySig key) =>
            Change("key", Words.Key(key), () => _session.Score.Bars[EventBar()].Key = key);

        private void SetTime(TimeSig time)
        {
            var bar = _session.Pos.Bar;
            if (_session.Score.TimeWouldCut(bar, time))
            {
                _app.Announce($"{Words.Time(time)} would cut notes off. Shorten or delete what is past its end first.");
                return;
            }
            Change("time signature", Words.Time(time), () =>
            {
                _session.Score.Bars[EventBar()].Time = time;
                if (_session.Pos.Offset >= time.Length)
                    _session.Pos = new Pos(bar, Fraction.Zero);
            });
        }

        private void AskTime()
        {
            var now = _session.Score.TimeAt(_session.Pos.Bar);
            Ask($"{now.Beats}/{now.Unit}", text =>
            {
                var parts = text.Split(new[] { '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2 || !int.TryParse(parts[0], out var beats) || !int.TryParse(parts[1], out var unit)
                    || beats < 1 || beats > 32 || unit is not (1 or 2 or 4 or 8 or 16 or 32))
                    return "Type a time signature like 3/4";
                SetTime(new TimeSig(beats, unit));
                return null;
            });
        }

        private void AskTempo()
        {
            var now = _session.Score.TempoAt(_session.Pos.Bar);
            Ask(now.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), text =>
            {
                if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var tempo) || tempo < 10 || tempo > 400)
                    return "Type quarter notes a minute, from 10 to 400";
                Change("tempo", Words.Tempo(tempo), () => _session.Score.Bars[EventBar()].Tempo = tempo);
                return null;
            });
        }

        private void SetClef(Clef clef)
        {
            var track = _session.Track;
            Change("clef", Words.ClefName(clef), () =>
            {
                foreach (var other in _session.Score.Tracks.Where(t => t.Part == track.Part && t.Staff == track.Staff))
                    other.Clef = clef;
            });
        }

        private Track AddTrack(Track track, int index)
        {
            var score = _session.Score;
            while (track.Measures.Count < score.Bars.Count)
                track.Measures.Add(new List<Element>());
            score.Tracks.Insert(index, track);
            _session.TrackIndex = index;
            return track;
        }

        private void NewTrack()
        {
            var score = _session.Score;
            var name = $"Track {score.Tracks.Select(t => t.Part).Distinct().Count() + 1}";
            Change("new track", name, () => AddTrack(new Track
            {
                Name = name,
                PartName = name,
                Part = score.Tracks.Max(t => t.Part) + 1,
            }, score.Tracks.Count));
        }

        private void NewVoice()
        {
            var score = _session.Score;
            var current = _session.Track;
            var siblings = score.Tracks.Where(t => t.Part == current.Part).ToList();
            var voice = siblings.Max(t => t.Voice) + 1;
            var partName = current.PartName.Length > 0 ? current.PartName : current.Name;
            var name = $"{partName}, voice {siblings.Count(t => t.Staff == current.Staff) + 1}";
            Change("new voice", name, () => AddTrack(new Track
            {
                Name = name,
                PartName = partName,
                Part = current.Part,
                Staff = current.Staff,
                Voice = voice,
                Clef = current.Clef,
                Program = current.Program,
            }, score.Tracks.IndexOf(siblings[^1]) + 1));
        }

        private void RenameTrack()
        {
            if (Target() is { IsBus: true } strip)
            {
                var bus = _mixer.Mix.Buses.First(b => b.Id == strip.Id);
                Ask(bus.Name, text =>
                {
                    if (text.Length == 0)
                        return "Type a name";
                    _session.Remember("rename", aside: true);
                    // The bus as the mix has it now: a step of undo may have put another in its place.
                    _mixer.Mix.Buses.First(b => b.Id == strip.Id).Name = text;
                    _mixer.Touch();
                    _app.Announce(text);
                    AfterMix();
                    return null;
                });
                return;
            }
            if (Target().IsMaster)
            {
                _app.Announce("The master keeps its name");
                return;
            }
            var track = _session.Track;
            Ask(track.Name, text =>
            {
                if (text.Length == 0)
                    return "Type a name";
                Change("rename", text, () =>
                {
                    // The only track of its part names the part too.
                    if (_session.Score.Tracks.Count(t => t.Part == track.Part) == 1)
                        track.PartName = text;
                    track.Name = text;
                });
                return null;
            });
        }

        private void DeleteTrack()
        {
            if (Target() is { IsBus: true } strip)
            {
                var name = StripName(strip);
                _app.Confirm($"Delete the bus {name}?", () =>
                {
                    _session.Remember("delete bus", aside: true);
                    _mixer.RemoveBus(strip.Id);
                    _app.Announce($"Deleted {name}");
                    AfterMix();
                });
                return;
            }
            if (Target().IsMaster)
            {
                _app.Announce("The master cannot be deleted");
                return;
            }
            var score = _session.Score;
            if (score.Tracks.Count == 1)
            {
                _app.Announce("A score keeps one track");
                return;
            }
            var track = _session.Track;
            void Remove() => Change("delete track", $"Deleted {track.Name}", () =>
            {
                score.Tracks.Remove(track);
                _session.TrackIndex = Math.Min(_session.TrackIndex, score.Tracks.Count - 1);
            });
            if (track.Measures.Any(m => m.Count > 0))
                _app.Confirm($"Delete {track.Name} and everything in it?", Remove);
            else
                Remove();
        }

        // -- The mixer --

        /// <summary>After the mix changed: the engine's strips, the list
        /// beside the timeline, and the name that says there is
        /// something to save.</summary>
        private void AfterMix()
        {
            _mixer.Reconcile(_session.Score);
            _playback.Sync(_session.Score, _mixer.StripOfPart);
            SyncTracks();
            _app.Quiet();
            UpdateTaskName();
        }

        /// <summary>The strip's settings as a dialog of sliders, each
        /// heard as it moves: its level, pan, mute and solo, and the level
        /// of each of its sends. A level at the bottom of its slider is off.</summary>
        private void OpenMixer()
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            const double Bottom = -60;
            var dialog = _app.OpenDialog();
            _ = new Label(dialog, StripName(strip));
            var volume = new Slider(dialog, "Volume", Math.Max(setting.Db, Bottom), Bottom, 12, 1, 6, " dB");
            volume.Changed += () =>
            {
                _session.RememberOnce($"volume of {StripName(strip)}", aside: true);
                setting.Db = volume.Number <= Bottom ? -90 : volume.Number;
                _mixer.Changed(strip);
                UpdateTaskName();
            };
            // Space plays from a slider, as it does from the timeline; on a
            // check box it is the box's own.
            void Plays(Slider slider) =>
                slider.BindKey(KeyCombo.Plain(Key.Space), KeyPhase.Press, () => TogglePlay(fromStart: false));
            Plays(volume);
            // Each with its automation a Tab on.
            _ = new EnvelopeView(dialog, _session, _timeline, () => FaderLane(strip, pan: false));
            var pan = new Slider(dialog, "Pan", setting.Pan * 100, -100, 100, 5, 25, "%");
            pan.Changed += () =>
            {
                _session.RememberOnce($"pan of {StripName(strip)}", aside: true);
                setting.Pan = pan.Number / 100;
                _mixer.Changed(strip);
                UpdateTaskName();
            };
            Plays(pan);
            _ = new EnvelopeView(dialog, _session, _timeline, () => FaderLane(strip, pan: true));
            var mute = new CheckBox(dialog, "Mute", setting.Mute);
            mute.Changed += () =>
            {
                _session.Remember(mute.Checked ? "mute" : "unmute", aside: true);
                setting.Mute = mute.Checked;
                _mixer.Changed(strip);
                UpdateTaskName();
            };
            if (strip.IsPart)
            {
                var solo = new CheckBox(dialog, "Solo", setting.Solo);
                solo.Changed += () =>
                {
                    _session.Remember(solo.Checked ? "solo" : "unsolo", aside: true);
                    setting.Solo = solo.Checked;
                    _mixer.Changed(strip);
                    UpdateTaskName();
                };
            }
            if (setting.Effect is not null)
            {
                var bypass = new CheckBox(dialog, "Bypass effect", setting.Bypass);
                bypass.Changed += () =>
                {
                    _session.Remember(bypass.Checked ? "bypass" : "effect on", aside: true);
                    setting.Bypass = bypass.Checked;
                    _mixer.Changed(strip);
                    UpdateTaskName();
                };
            }
            foreach (var send in setting.Sends.ToList())
            {
                var where = $"{StripName(StripRef.Bus(send.Bus))}{(send.Port > 0 ? " " + Mixer.PortNames[send.Port] : "")}";
                var level = new Slider(dialog, $"Send to {where}", Math.Max(send.Db, Bottom), Bottom, 12, 1, 6, " dB");
                Plays(level);
                level.Changed += () =>
                {
                    // At the bottom the send is off, and is gone once the dialog is.
                    _session.RememberOnce($"send to {where}", aside: true);
                    send.Db = level.Number <= Bottom ? -90 : level.Number;
                    _mixer.Changed(strip, routing: true);
                    UpdateTaskName();
                };
            }
            // The strip's CalmSynth, a Tab on from its sliders.
            HoldTrees(dialog, strip);
            var close = new Button(dialog, "Close");
            close.Activated += () =>
            {
                setting.Sends.RemoveAll(s => s.Db <= -90);
                ReleaseTrees();
                dialog.Close();
            };
            _app.SetPrimary(close);
            _app.SetCancel(close);
            volume.Focus();
            dialog.AnnounceOpened();
        }

        /// <summary>The rows of the computer's keyboard as a piano's keys,
        /// as REAPER's virtual keyboard has them: Z to M the white keys of
        /// one octave with S, D, G, H, J its black keys, and Q to P with
        /// the digits above the octave over it.</summary>
        private static readonly (char Key, int Semitone)[] ComputerKeys =
        {
            ('z', 0), ('s', 1), ('x', 2), ('d', 3), ('c', 4), ('v', 5), ('g', 6), ('b', 7), ('h', 8), ('n', 9), ('j', 10),
            ('m', 11), (',', 12), ('l', 13), ('.', 14),
            ('q', 12), ('2', 13), ('w', 14), ('3', 15), ('e', 16), ('r', 17), ('5', 18), ('t', 19), ('6', 20), ('y', 21),
            ('7', 22), ('u', 23), ('i', 24), ('9', 25), ('o', 26), ('0', 27), ('p', 28),
        };

        private readonly List<KeyEvent> _computerKeys = new();
        private bool _computerKeyboard;
        /// <summary>The note Z plays: the keyboard's centre note, middle C
        /// until it is moved.</summary>
        private int _centre = 60;
        private float _keyVelocity = 0.8f;

        /// <summary>A keyboard played from the computer's: while its dialog
        /// is open the letter keys play the current track, held for as long
        /// as they are held, and what they play is recorded as a MIDI
        /// keyboard's is. Left and Right move it an octave, Up and Down
        /// set how hard it strikes; F9 records and Space plays, as in the
        /// timeline.</summary>
        private void OpenComputerKeyboard()
        {
            if (_computerKeyboard)
                return;
            if (_session.Version != _syncedVersion)
                Sync();
            var dialog = _app.OpenDialog();
            var keys = new CustomWidget(dialog, "Keyboard")
            {
                KeyHelp = "Z plays the centre note, and Z to M the white keys up from it where it is a C, with the keys above "
                    + "the row its black keys; Q to P are the octave above. Left and Right move an octave, Up and Down set "
                    + "the velocity. F9 records, Space plays, Escape closes.",
            };
            var sounding = new Dictionary<char, int>();
            void Release(char c)
            {
                if (!sounding.Remove(c, out var key))
                    return;
                _engine.NoteOff(_liveStrip, 0x2000_0000 | (uint)key, key);
                _computerKeys.Add(new KeyEvent(_engine.Beat, key, 0, _playback.Playing));
            }
            foreach (var (c, semitone) in ComputerKeys)
            {
                keys.BindKey(KeyCombo.Plain(Key.Char(c)), KeyPhase.Press, () =>
                {
                    var key = _centre + semitone;
                    if (key is < 0 or > 127 || sounding.ContainsKey(c))
                        return;
                    sounding[c] = key;
                    _engine.NoteOn(_liveStrip, 0x2000_0000 | (uint)key, key, _keyVelocity);
                    _computerKeys.Add(new KeyEvent(_engine.Beat, key, _keyVelocity, _playback.Playing));
                });
                keys.BindKey(KeyCombo.Plain(Key.Char(c)), KeyPhase.Release, () => Release(c));
            }
            int Fifths() => _session.Score.KeyAt(Math.Min(_session.Pos.Bar, Math.Max(0, _session.Score.Bars.Count - 1))).Fifths;
            NoteSlider? centre = null;
            void Octave(int by)
            {
                if (_centre + by * 12 is var moved and >= NoteSlider.Lowest and <= NoteSlider.Highest)
                    _centre = moved;
                if (centre is not null)
                    centre.Note = _centre;
                _app.Announce(Words.PitchName(NoteSlider.Spelled(_centre, Fifths())));
            }
            void Velocity(int by)
            {
                _keyVelocity = Math.Clamp((float)Math.Round(_keyVelocity * 10 + by) / 10, 0.1f, 1f);
                _app.Announce($"Velocity {Math.Round(_keyVelocity * 100)}%");
            }
            keys.BindKey(KeyCombo.Plain(Key.Left), KeyPhase.Press, () => Octave(-1));
            keys.BindKey(KeyCombo.Plain(Key.Right), KeyPhase.Press, () => Octave(1));
            keys.BindKey(KeyCombo.Plain(Key.Up), KeyPhase.Press, () => Velocity(1));
            keys.BindKey(KeyCombo.Plain(Key.Down), KeyPhase.Press, () => Velocity(-1));
            // Record is the program's command, and reaches here as it is.
            keys.BindKey(KeyCombo.Plain(Key.Space), KeyPhase.Press, () => TogglePlay(fromStart: false));
            // The instrument being played, and its effect, a Tab on.
            HoldTrees(dialog, StripRef.Part(_session.Track.Part));
            // Then the note Z plays, as a slider that takes a note typed.
            centre = new NoteSlider(dialog, "Centre note", _centre, Fifths);
            centre.Changed += () => _centre = centre.Note;
            var close = new Button(dialog, "Close");
            close.Activated += () =>
            {
                foreach (var c in sounding.Keys.ToList())
                    Release(c);
                _computerKeyboard = false;
                ReleaseTrees();
                dialog.Close();
            };
            _app.SetCancel(close);
            _computerKeyboard = true;
            keys.Focus();
            dialog.AnnounceOpened();
        }

        private void Fader(double by)
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            _session.RememberOnce($"volume of {StripName(strip)}", aside: true);
            setting.Db = Math.Clamp(Math.Round(setting.Db + by, 1), -90, 12);
            _mixer.Changed(strip);
            _app.Announce(Mixer.Db(setting.Db));
            UpdateTaskName();
        }

        private void AskVolume()
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            Ask(setting.Db.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture), text =>
            {
                if (!double.TryParse(text.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim(),
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var db)
                    || db > 12)
                    return "Type a level in dB, 12 at most; 0 is as it comes";
                _session.RememberOnce($"volume of {StripName(strip)}", aside: true);
                setting.Db = Math.Max(db, -90);
                _mixer.Changed(strip);
                _app.Announce($"{StripName(strip)} {Mixer.Db(setting.Db)}");
                UpdateTaskName();
                return null;
            });
        }

        private void Pan(double by)
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            _session.RememberOnce($"pan of {StripName(strip)}", aside: true);
            setting.Pan = by == 0 ? 0 : Math.Clamp(Math.Round(setting.Pan + by, 2), -1, 1);
            _mixer.Changed(strip);
            _app.Announce(Mixer.PanName(setting.Pan));
            UpdateTaskName();
        }

        private void ToggleMute()
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            _session.Remember(setting.Mute ? "unmute" : "mute", aside: true);
            setting.Mute = !setting.Mute;
            _mixer.Changed(strip);
            _app.Announce(setting.Mute ? "Muted" : "Unmuted");
            UpdateTaskName();
        }

        private void ToggleSolo()
        {
            var strip = Target();
            if (!strip.IsPart)
            {
                _app.Announce("Only a track is soloed");
                return;
            }
            var setting = _mixer.Setting(strip);
            _session.Remember(setting.Solo ? "unsolo" : "solo", aside: true);
            setting.Solo = !setting.Solo;
            _mixer.Changed(strip);
            _app.Announce(setting.Solo ? "Soloed" : "Unsoloed");
            UpdateTaskName();
        }

        /// <summary>Everything a strip is set to, in one sentence.</summary>
        private void SayStrip()
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            var said = new List<string> { Mixer.Db(setting.Db), Mixer.PanName(setting.Pan) };
            if (setting.Mute)
                said.Add("muted");
            if (setting.Solo)
                said.Add("soloed");
            if (strip.IsPart)
                said.Add(Instruments.Names[Math.Clamp(_session.Score.Tracks.First(t => t.Part == strip.Id).Program, 0, 127)]);
            if (setting.Effect is not null)
                said.Add(setting.Bypass ? "effect bypassed" : "effect");
            if (!strip.IsMaster && setting.Output != -1)
                said.Add(setting.Output == -2 ? "to nothing" : $"to {StripName(StripRef.Bus(setting.Output))}");
            foreach (var send in setting.Sends)
                said.Add($"sends to {StripName(StripRef.Bus(send.Bus))}{(send.Port > 0 ? " " + Mixer.PortNames[send.Port] : "")} at {Mixer.Db(send.Db)}");
            _app.Announce($"{StripName(strip)}: {string.Join(", ", said)}");
        }

        /// <summary>A list to choose one of, and OK.</summary>
        private void Choose(string name, IReadOnlyList<string> options, int current, Action<int> take)
        {
            var dialog = _app.OpenDialog();
            var list = new ListBox(dialog, name, options);
            list.SelectedIndex = Math.Clamp(current, 0, Math.Max(0, options.Count - 1));
            var ok = new Button(dialog, "OK");
            ok.Activated += () =>
            {
                var chosen = list.SelectedIndex;
                dialog.Close();
                if (chosen >= 0)
                    take(chosen);
            };
            _app.SetPrimary(ok);
            list.Focus();
            dialog.AnnounceOpened();
        }

        /// <summary>Which instrument the track is: its name in the score
        /// and in print. Every one of them plays the same patch for now,
        /// a CalmSynth with a filtered saw, which is the track's own to
        /// change in its tree.</summary>
        private void AskInstrument()
        {
            var track = _session.Track;
            var dialog = _app.OpenDialog();
            var list = new FilterListBox(dialog, "Instrument", Instruments.Names);
            var ok = new Button(dialog, "OK");
            ok.Activated += () =>
            {
                if (list.SelectedItem?.Value is { } name && Array.IndexOf(Instruments.Names, name) is var program and >= 0)
                    Change("instrument", name, () =>
                    {
                        foreach (var other in _session.Score.Tracks.Where(t => t.Part == track.Part))
                            other.Program = program;
                    });
                dialog.Close();
            };
            _app.SetPrimary(ok);
            list.Focus();
            dialog.AnnounceOpened();
        }

        /// <summary>Passes the strip's effect over, or stops passing it over.</summary>
        private void ToggleBypass()
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            if (setting.Effect is null)
            {
                _app.Announce($"{StripName(strip)} has no effect");
                return;
            }
            _session.Remember(setting.Bypass ? "effect on" : "bypass", aside: true);
            setting.Bypass = !setting.Bypass;
            _mixer.Changed(strip);
            _app.Announce(setting.Bypass ? "Bypassed" : "Effect on");
            UpdateTaskName();
        }

        private void ToggleEffect()
        {
            var strip = Target();
            var setting = _mixer.Setting(strip);
            if (setting.Effect is null)
            {
                _session.Remember("effect", aside: true);
                if (_mixer.SetPlugin(strip, effect: true, Mixer.EffectId) is { } problem)
                {
                    _session.Forget();
                    _app.Announce(problem);
                }
                else
                {
                    _app.Announce($"Effect on {StripName(strip)}");
                    AfterMix();
                }
                return;
            }
            _app.Confirm($"Take the effect off {StripName(strip)}? Its patch goes with it.", () =>
            {
                _session.Remember("remove effect", aside: true);
                _mixer.SetPlugin(strip, effect: true, null);
                _app.Announce("Effect removed");
                AfterMix();
            });
        }

        private void NewBus()
        {
            _session.Remember("new bus", aside: true);
            var bus = _mixer.AddBus($"Bus {_mixer.Mix.Buses.Count + 1}");
            _app.Announce(bus.Name);
            AfterMix();
        }

        private void AskOutput()
        {
            var strip = Target();
            if (strip.IsMaster)
            {
                _app.Announce("The master goes to the speakers");
                return;
            }
            var setting = _mixer.Setting(strip);
            var buses = _mixer.Mix.Buses.Where(b => !(strip.IsBus && b.Id == strip.Id)).ToList();
            var options = new[] { "Master" }.Concat(buses.Select(b => b.Name)).Append("Nothing").ToList();
            var current = setting.Output == -1 ? 0 : setting.Output == -2 ? options.Count - 1
                : buses.FindIndex(b => b.Id == setting.Output) + 1;
            Choose("Output", options, current, chosen =>
            {
                var wanted = chosen == 0 ? -1 : chosen == options.Count - 1 ? -2 : buses[chosen - 1].Id;
                _session.Remember("output", aside: true);
                setting.Output = wanted;
                _mixer.Changed(strip, routing: true);
                // The engine refuses what would have a strip hear itself.
                _app.Announce(setting.Output == wanted ? $"{StripName(strip)} to {options[chosen]}" : "A strip cannot hear itself");
                UpdateTaskName();
            });
        }

        /// <summary>A send: the bus, which of its inputs, and how loud.
        /// A level of "off" takes it away.</summary>
        private void AskSend()
        {
            var strip = Target();
            if (strip.IsMaster)
            {
                _app.Announce("The master sends nowhere");
                return;
            }
            var buses = _mixer.Mix.Buses.Where(b => !(strip.IsBus && b.Id == strip.Id)).ToList();
            if (buses.Count == 0)
            {
                _app.Announce("There is no bus to send to. New Bus makes one.");
                return;
            }
            var setting = _mixer.Setting(strip);
            var dialog = _app.OpenDialog();
            var to = new ListBox(dialog, "Send to", buses.Select(b => b.Name).ToList());
            var port = new ListBox(dialog, "Input", new[] { "Input", "Sidechain 1", "Sidechain 2", "Sidechain 3" });
            var level = new EditBox(dialog, "Level in dB") { Text = "0" };
            void ShowLevel()
            {
                if (to.SelectedIndex < 0 || port.SelectedIndex < 0)
                    return;
                var now = setting.Sends.FirstOrDefault(s => s.Bus == buses[to.SelectedIndex].Id && s.Port == port.SelectedIndex);
                level.Text = now is null ? "0" : now.Db.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            }
            to.Changed += ShowLevel;
            port.Changed += ShowLevel;
            to.SelectedIndex = 0;
            port.SelectedIndex = 0;
            ShowLevel();
            var ok = new Button(dialog, "OK");
            ok.Activated += () =>
            {
                var text = level.Text.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim();
                var off = text.Equals("off", StringComparison.OrdinalIgnoreCase) || text.Length == 0;
                if (!off && (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out _) || double.Parse(text,
                        System.Globalization.CultureInfo.InvariantCulture) > 12))
                {
                    _app.Announce("Type a level in dB, 12 at most, or off");
                    return;
                }
                var bus = buses[Math.Max(0, to.SelectedIndex)];
                var input = Math.Max(0, port.SelectedIndex);
                _session.Remember("send", aside: true);
                setting.Sends.RemoveAll(s => s.Bus == bus.Id && s.Port == input);
                var db = off ? -90 : Math.Max(-90, double.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
                if (db > -90)
                    setting.Sends.Add(new SendSetting { Bus = bus.Id, Port = input, Db = db });
                _mixer.Changed(strip, routing: true);
                dialog.Close();
                var where = $"{bus.Name}{(input > 0 ? " " + Mixer.PortNames[input] : "")}";
                _app.Announce(db > -90 ? $"{StripName(strip)} sends to {where} at {Mixer.Db(db)}" : $"No send to {where}");
                UpdateTaskName();
            };
            _app.SetPrimary(ok);
            to.Focus();
            dialog.AnnounceOpened();
        }

        /// <summary>Turns the metronome through its three ways: off,
        /// while recording, and whenever the piece plays.</summary>
        private void CycleMetronome()
        {
            _playback.Metronome = (MetronomeMode)(((int)_playback.Metronome + 1) % 3);
            _settings.MetronomeMode = (int)_playback.Metronome;
            _app.Announce(_playback.Metronome switch
            {
                MetronomeMode.Off => "Metronome off",
                MetronomeMode.Recording => "Metronome when recording",
                _ => "Metronome on",
            });
        }

        /// <summary>How loud the metronome is, and whether it clicks the
        /// divisions of a beat in compound time. The level is heard from
        /// the next click; the divisions from the next time it plays.</summary>
        private void MetronomeSettings()
        {
            var dialog = _app.OpenDialog();
            var volume = new Slider(dialog, "Volume", _settings.MetronomeDb, -30, 6, 1, 6, " dB");
            volume.Changed += () =>
            {
                _settings.MetronomeDb = volume.Number;
                _engine.SetClickGain(Mixer.Gain(volume.Number));
            };
            var divisions = new CheckBox(dialog, "Tap division for compound or unusual time signature",
                _settings.MetronomeDivisions);
            divisions.Changed += () => _settings.MetronomeDivisions = _playback.ClickDivisions = divisions.Checked;
            var close = new Button(dialog, "Close");
            close.Activated += dialog.Close;
            _app.SetPrimary(close);
            _app.SetCancel(close);
            volume.Focus();
            dialog.AnnounceOpened();
        }

        private void ToggleKeyboardMode()
        {
            _settings.KeyboardSteps = !_settings.KeyboardSteps;
            _app.Announce(_settings.KeyboardSteps
                ? "Step entry: each key of the keyboard is a note typed"
                : "Live: the keyboard plays, and Record writes down what it played");
        }

        private void ToggleQuickMonitoring()
        {
            _settings.QuickMonitoring = !_settings.QuickMonitoring;
            _engine.SetQuickMonitoring(_settings.QuickMonitoring);
            _app.Announce(_settings.QuickMonitoring
                ? "Quick monitoring on: slow effects on the track being played are passed over"
                : "Quick monitoring off");
        }

        /// <summary>The whole piece as sound, to a WAV file.</summary>
        private void ExportAudio()
        {
            if (_dialogs is null)
                return;
            if (_bouncing is not null)
            {
                _app.Announce("Still exporting");
                return;
            }
            Sync();
            if (_playback.Performance.Notes.Count == 0)
            {
                _app.Announce("Nothing to export");
                return;
            }
            var suggested = Path.GetFileNameWithoutExtension(_path ?? "Untitled") + ".wav";
            _dialogs.PushSaveFile(StartFolder(), suggested, picked =>
            {
                if (picked is null)
                    return;
                if (!Path.GetFileName(picked).Contains('.'))
                    picked += ".wav";
                _playback.Stop();
                var (engine, target, length) = (_engine, picked, _playback.Performance.Length);
                _bouncingName = Path.GetFileName(picked);
                _app.Announce($"Exporting {_bouncingName}");
                // Three seconds past the last bar, for what rings on. The
                // worker holds the engine and strings, nothing of this instance.
                _bouncing = Task.Run(() => engine.Bounce(target, 0, length, 3));
            });
        }

        private void BuildCommands()
        {
            var commands = _context.AppCommands;
            void Add(string name, string category, KeyCombo? binding, Action execute, string? description = null,
                Func<bool>? enabled = null) =>
                commands.Add(new Command
                {
                    Name = name,
                    Category = category,
                    Description = description,
                    Binding = binding,
                    Execute = execute,
                    Enabled = enabled,
                });

            Add("New", "File", KeyCombo.WithCtrl(Key.Char('n')), NewScore);
            Add("Open", "File", KeyCombo.WithCtrl(Key.Char('o')), Open, enabled: () => _dialogs is not null);
            Add("Save", "File", KeyCombo.WithCtrl(Key.Char('s')), () => Save(),
                enabled: () => _path is not null || _dialogs is not null);
            Add("Save As", "File", KeyCombo.CtrlShift(Key.Char('s')), () => SaveAs(), enabled: () => _dialogs is not null);
            Add("Export PDF", "File", KeyCombo.WithCtrl(Key.Char('p')), ExportPdf,
                "Print notation, laid out by MuseScore", () => _dialogs is not null);
            Add("Play From Start", "Play", KeyCombo.WithCtrl(Key.Space), () => TogglePlay(fromStart: true));
            Add("Project Settings", "File", KeyCombo.WithAlt(Key.Enter), ProjectSettings,
                "What the piece starts with: its tempo, time signature and key");

            Add("New Track", "Tracks", KeyCombo.WithCtrl(Key.Char('t')), NewTrack, "Another instrument");
            Add("New Voice", "Tracks", KeyCombo.CtrlShift(Key.Char('t')), NewVoice,
                "Another voice of this track's instrument, on the same staff: for notes of different lengths at once");
            Add("Rename Track", "Tracks", KeyCombo.Plain(Key.F(2)), RenameTrack);
            Add("Delete Track", "Tracks", null, DeleteTrack);
            Add("Instrument", "Tracks", KeyCombo.WithCtrl(Key.Char('i')), AskInstrument,
                "Which instrument this track is");
            Add("Effect", "Mixer", KeyCombo.CtrlShift(Key.Char('e')), ToggleEffect,
                "Puts a CalmSynth effect on this track, bus, or the master, or takes it off");
            Add("Volume Up", "Mixer", KeyCombo.WithAlt(Key.Char('=')), () => Fader(1));
            Add("Volume Down", "Mixer", KeyCombo.WithAlt(Key.Char('-')), () => Fader(-1));
            Add("Volume", "Mixer", null, AskVolume, "This strip's level, typed in dB");
            Add("Pan Left", "Mixer", KeyCombo.WithAlt(Key.Char(',')), () => Pan(-0.1));
            Add("Pan Right", "Mixer", KeyCombo.WithAlt(Key.Char('.')), () => Pan(0.1));
            Add("Pan Centre", "Mixer", null, () => Pan(0));
            Add("Mute", "Mixer", KeyCombo.Plain(Key.F(5)), ToggleMute);
            Add("Solo", "Mixer", KeyCombo.Plain(Key.F(6)), ToggleSolo);
            Add("Bypass Effect", "Mixer", KeyCombo.Plain(Key.F(7)), ToggleBypass,
                "Passes this strip's effect over, or stops passing it over");
            Add("Mixer Status", "Mixer", KeyCombo.WithAlt(Key.Char('i')), SayStrip, "Says what this strip is set to");
            Add("Mixer", "Mixer", KeyCombo.WithAlt(Key.Char('p')), OpenMixer,
                "This strip's level, pan, mute, solo and sends, as sliders");
            Add("Keyboard", "Play", KeyCombo.WithAlt(Key.Char('b')), OpenComputerKeyboard,
                "Plays the current track from the computer's keyboard, and records what it plays");
            Add("New Bus", "Mixer", KeyCombo.WithCtrl(Key.Char('b')), NewBus,
                "A strip other strips are sent to, with an effect of its own");
            Add("Send", "Mixer", null, AskSend, "Sends this strip to a bus, or to a sidechain of its effect");
            Add("Output", "Mixer", null, AskOutput, "Where this strip goes: the master, a bus, or nowhere but its sends");
            Add("Metronome", "Play", KeyCombo.CtrlShift(Key.Char('m')), CycleMetronome,
                "Off, while recording, or whenever the piece plays");
            Add("Metronome Settings", "Play", KeyCombo.AltShift(Key.Char('m')), MetronomeSettings,
                "How loud it is, and whether it clicks the divisions of a beat");
            Add("Record", "Play", KeyCombo.Plain(Key.F(9)), Record,
                "Writes down what the MIDI keyboard plays from here, after a bar counted in");
            Add("Keyboard Mode", "Play", KeyCombo.Plain(Key.F(8)), ToggleKeyboardMode,
                "Whether the MIDI keyboard plays, or types notes");
            Add("Quick Monitoring", "Play", null, ToggleQuickMonitoring,
                "Passes over slow effects on the track being played");
            Add("Export Audio", "File", KeyCombo.WithAlt(Key.Char('r')), ExportAudio,
                "The piece as sound, in a WAV file", () => _dialogs is not null);

            for (var fifths = -7; fifths <= 7; fifths++)
            {
                var f = fifths;
                // One command for the pair that shares a signature.
                Add($"Key {MajorKeyNames[f + 7]} Major, {MinorKeyNames[f + 7]} Minor", "Key", null,
                    () => SetKey(new KeySig(f, false, Paired: true)));
            }
            foreach (var (beats, unit) in CommonTimes)
                Add($"Time {beats} {unit}", "Time", null, () => SetTime(new TimeSig(beats, unit)));
            Add("Time Signature", "Time", null, AskTime, "Any time signature, typed");
            Add("Tempo", "Time", null, AskTempo, "Quarter notes a minute, from this bar");
            foreach (var clef in new[] { Clef.Treble, Clef.Bass, Clef.Alto, Clef.Tenor })
                Add($"Clef {clef}", "Tracks", null, () => SetClef(clef), "Which clef this track is printed in");
        }
    }
}

/// <summary>MuseScore as the engraver: it is run as a program of its own,
/// with a file in and a file out, and does the whole layout.</summary>
public static class MuseScore
{
    public static string UsualPlace => OperatingSystem.IsMacOS()
        ? "/Applications/MuseScore 4.app/Contents/MacOS/mscore"
        : @"C:\Program Files\MuseScore 4\bin\MuseScore4.exe";

    /// <summary>Writes the MusicXML to a temporary file and has MuseScore
    /// convert it to the file named; the output's extension says what it
    /// is. Returns null, or why it failed.</summary>
    public static string? Render(string program, string xml, string output)
    {
        var exe = program.Length > 0 ? program : UsualPlace;
        if (!File.Exists(exe))
            return "MuseScore 4 was not found. Install it, or say where it is in Settings.";
        var input = Path.Combine(Path.GetTempPath(), $"lightspeed-score-{Guid.NewGuid():N}.musicxml");
        try
        {
            File.WriteAllText(input, xml);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(output);
            start.ArgumentList.Add(input);
            using var process = Process.Start(start);
            if (process is null)
                return "MuseScore did not start.";
            if (!process.WaitForExit(120_000))
            {
                process.Kill();
                return "MuseScore took too long.";
            }
            return process.ExitCode == 0 && File.Exists(output) ? null : $"MuseScore gave error {process.ExitCode}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return e.Message;
        }
        finally
        {
            try
            {
                File.Delete(input);
            }
            catch (IOException)
            {
            }
        }
    }
}

/// <summary>The program's settings document. Source-generated JSON,
/// like every document in Lightspeed: no reflection over user data.</summary>
public sealed class MusicEditorSettings
{
    public bool BritishNames { get; set; }
    public bool SoundMoves { get; set; } = true;
    public string MuseScorePath { get; set; } = "";
    public string LastFolder { get; set; } = "";

    /// <summary>The MIDI input's name; blank is the first there is.</summary>
    public string MidiInput { get; set; } = "";

    /// <summary>Whether the MIDI keyboard types notes; otherwise it
    /// plays, and Record writes it down.</summary>
    public bool KeyboardSteps { get; set; }
    /// <summary>When the metronome clicks: 0 never, 1 while recording,
    /// 2 whenever the piece plays.</summary>
    public int MetronomeMode { get; set; } = 1;

    /// <summary>The metronome's level in dB, against the engine's own.</summary>
    public double MetronomeDb { get; set; } = -3;

    /// <summary>Whether compound time is clicked on its divisions.</summary>
    public bool MetronomeDivisions { get; set; }
    public bool QuickMonitoring { get; set; }

    /// <summary>How far Humanize moves a note either way, and how much
    /// it changes its velocity either way, as last set.</summary>
    public double HumanizeMilliseconds { get; set; } = 12;
    public int HumanizeVelocity { get; set; } = 8;

    /// <summary>Where CalmSynth.clap is; blank is where CalmSynth puts it.</summary>
    public string PluginPath { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(MusicEditorSettings))]
public sealed partial class MusicEditorJsonContext : JsonSerializerContext
{
}
