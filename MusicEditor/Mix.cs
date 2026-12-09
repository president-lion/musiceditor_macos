using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lightspeed.MusicEditor;

/// <summary>A plugin on a strip: which one, and its state as it was
/// last read from the plugin. The state is kept in a file of its own
/// beside the mix, named here.</summary>
public sealed class PluginSetting
{
    public string Id { get; set; } = "";
    public string StateFile { get; set; } = "";

    [JsonIgnore]
    public byte[]? State { get; set; }

    /// <summary>Whether this is the instrument every track starts with,
    /// written down because its patch was changed: a step of undo from
    /// before it was written down means this one, and not none.</summary>
    [JsonIgnore]
    public bool FromDefault { get; set; }
}

/// <summary>A send: to which bus, to which of its inputs (0 the main
/// one, 1 to 3 the sidechains), and how loud in dB.</summary>
public sealed class SendSetting
{
    public int Bus { get; set; }
    public int Port { get; set; }
    public double Db { get; set; }
}

/// <summary>A point of an automation lane: the bar it is in and how far
/// into it, as a fraction of a whole note, as a note's place is; its
/// value; and how the lane gets from it to the next point: 0 holding,
/// 1 in a straight line, 2 slowly at first, 3 slowly at the end.</summary>
public sealed class LanePoint
{
    public int Bar { get; set; }
    public long Num { get; set; }
    public long Den { get; set; } = 1;
    public double Value { get; set; }
    public int Shape { get; set; } = 1;

    [JsonIgnore]
    public Fraction Offset => new(Num, Den);

    public LanePoint Clone() => new() { Bar = Bar, Num = Num, Den = Den, Value = Value, Shape = Shape };
}

/// <summary>An automation lane of a strip. Its target is 0 the fader,
/// whose values are dB; 1 the pan, from -1 to 1; 2 a parameter of the
/// strip's instrument, and 3 one of its effect's, found by the name the
/// plugin gives it, with values as the plugin has them. A point belongs
/// to its bar, so a bar played twice plays its points twice.</summary>
public sealed class LaneSetting
{
    public const int Gain = 0, Pan = 1, Instrument = 2, Effect = 3;

    public int Target { get; set; }

    /// <summary>The parameter's name, as its plugin names it; empty
    /// for the fader and the pan.</summary>
    public string Name { get; set; } = "";
    public List<LanePoint> Points { get; set; } = new();

    public LaneSetting Clone() => new() { Target = Target, Name = Name, Points = Points.Select(p => p.Clone()).ToList() };

    public bool SameAs(LaneSetting other) =>
        Target == other.Target && Name == other.Name && Points.Count == other.Points.Count
        && Points.Zip(other.Points).All(p => p.First.Bar == p.Second.Bar && p.First.Offset == p.Second.Offset
                                               && p.First.Value == p.Second.Value && p.First.Shape == p.Second.Shape);
}

/// <summary>One strip of the mixer as it is set: a part's, a bus's, or
/// the master's.</summary>
public class StripSetting
{
    public double Db { get; set; }

    /// <summary>-1 is left, 1 right.</summary>
    public double Pan { get; set; }
    public bool Mute { get; set; }
    public bool Solo { get; set; }

    /// <summary>Whether the strip's effect is passed over.</summary>
    public bool Bypass { get; set; }

    /// <summary>The strip's instrument, where its patch is its own. A
    /// part with none here has the one every track starts with, a
    /// CalmSynth playing a filtered saw, which is not written down
    /// until its patch is changed.</summary>
    public PluginSetting? Instrument { get; set; }
    public PluginSetting? Effect { get; set; }

    /// <summary>The bus the strip's output goes to; -1 is the master,
    /// and -2 nowhere but its sends.</summary>
    public int Output { get; set; } = -1;
    public List<SendSetting> Sends { get; set; } = new();
    public List<LaneSetting> Lanes { get; set; } = new();

    /// <summary>Copies the settings into another strip's. The plugins
    /// are not copied but shared: a <see cref="PluginSetting"/> is one
    /// plugin as it was once put on a strip, and wherever it is kept, as
    /// in a step of undo, it is that plugin, with its state as last read.</summary>
    public void CopyTo(StripSetting other)
    {
        (other.Db, other.Pan, other.Mute, other.Solo, other.Output, other.Bypass) = (Db, Pan, Mute, Solo, Output, Bypass);
        (other.Instrument, other.Effect) = (Instrument, Effect);
        other.Sends = Sends.Select(s => new SendSetting { Bus = s.Bus, Port = s.Port, Db = s.Db }).ToList();
        other.Lanes = Lanes.Select(l => l.Clone()).ToList();
    }

    public bool SameAs(StripSetting other) =>
        Db == other.Db && Pan == other.Pan && Mute == other.Mute && Solo == other.Solo && Output == other.Output
        && Bypass == other.Bypass && ReferenceEquals(Instrument, other.Instrument) && ReferenceEquals(Effect, other.Effect)
        && Sends.Count == other.Sends.Count
        && Sends.All(s => other.Sends.Any(o => o.Bus == s.Bus && o.Port == s.Port && o.Db == s.Db))
        && Lanes.Count == other.Lanes.Count && Lanes.Zip(other.Lanes).All(l => l.First.SameAs(l.Second));
}

public sealed class BusSetting : StripSetting
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>The mix: what each part's strip, each bus, and the master
/// are set to. It is kept apart from the score, so that undo, which
/// copies the score, carries none of it; a part taken out of the score
/// keeps its strip here for when it comes back.</summary>
public sealed class Mix
{
    public Dictionary<int, StripSetting> Parts { get; set; } = new();
    public List<BusSetting> Buses { get; set; } = new();
    public StripSetting Master { get; set; } = new();

    /// <summary>The mix as it is, to keep with a step of undo.</summary>
    public Mix Clone()
    {
        var copy = new Mix();
        foreach (var (part, setting) in Parts)
            setting.CopyTo(copy.Parts[part] = new StripSetting());
        foreach (var bus in Buses)
        {
            var kept = new BusSetting { Id = bus.Id, Name = bus.Name };
            bus.CopyTo(kept);
            copy.Buses.Add(kept);
        }
        Master.CopyTo(copy.Master);
        return copy;
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Mix))]
public sealed partial class MixJsonContext : JsonSerializerContext
{
}

/// <summary>What the mixer acts on: a part of the score, a bus, or the
/// master.</summary>
public readonly record struct StripRef(char Kind, int Id)
{
    public static StripRef Part(int part) => new('p', part);
    public static StripRef Bus(int id) => new('b', id);
    public static readonly StripRef Master = new('m', 0);
    public bool IsPart => Kind == 'p';
    public bool IsBus => Kind == 'b';
    public bool IsMaster => Kind == 'm';
}

/// <summary>The mix as the engine has it: a strip for every part of the
/// score and every bus, set as <see cref="Mix"/> says, and kept so as
/// the score and the mix change.</summary>
public sealed class Mixer
{
    public const string InstrumentId = "com.calmcomputers.calmsynth";
    public const string EffectId = "com.calmcomputers.calmsynth.effect";
    public const string MixFile = "mix.json";

    private readonly IEngine _engine;
    private readonly Func<string> _pluginPath;
    private readonly Dictionary<int, int> _partStrips = new();
    private readonly Dictionary<int, int> _busStrips = new();
    private readonly Dictionary<int, bool> _bypassed = new();

    /// <summary>What an instrument no one has touched saves as, read
    /// from the first one made: a part whose instrument still saves as
    /// this has nothing of its own to keep.</summary>
    private string? _untouched;

    private static byte[]? _defaultState;

    /// <summary>The state of the instrument every track starts with: the
    /// patch built into this assembly, saw.calmsynth, a saw through a
    /// low pass that opens with each note, as a plugin's saved state has
    /// a patch: eight bytes of length, then JSON holding the patch
    /// file's text (CalmSynth's docs/plugin/clap.md, section 11).</summary>
    public static byte[] DefaultState
    {
        get
        {
            if (_defaultState is not null)
                return _defaultState;
            using var stream = typeof(Mixer).Assembly.GetManifestResourceStream("saw.calmsynth")
                ?? throw new InvalidOperationException("saw.calmsynth is not built in");
            var patch = new StreamReader(stream).ReadToEnd();
            var json = new System.Text.Json.Nodes.JsonObject
            {
                ["version"] = "0.1.0",
                ["params"] = new System.Text.Json.Nodes.JsonObject(),
                ["fields"] = new System.Text.Json.Nodes.JsonObject { ["patch"] = patch },
                ["slots"] = new System.Text.Json.Nodes.JsonArray(),
            };
            var text = System.Text.Encoding.UTF8.GetBytes(json.ToJsonString());
            return _defaultState = BitConverter.GetBytes((ulong)text.Length).Concat(text).ToArray();
        }
    }

    /// <summary>A saved state's patch with its name taken out, which the
    /// track gives it: two states with the same patch come out the same.
    /// A state that cannot be read so comes out as itself.</summary>
    private static string Patch(byte[]? state)
    {
        if (state is null)
            return "";
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(state.AsSpan(8));
            var patch = System.Text.Json.Nodes.JsonNode.Parse(root!["fields"]!["patch"]!.GetValue<string>())!.AsObject();
            patch.Remove("name");
            return patch.ToJsonString();
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException
                                      or NullReferenceException or FormatException)
        {
            return Convert.ToBase64String(state);
        }
    }

    public Mixer(IEngine engine, Func<string> pluginPath)
    {
        _engine = engine;
        _pluginPath = pluginPath;
    }

    public Mix Mix { get; private set; } = new();

    /// <summary>Called just before a plugin is made for a strip, as its
    /// instrument or (true) its effect: the program tells the instance
    /// which controller is its own.</summary>
    public Action<StripRef, bool>? BeforeLoad { get; set; }

    /// <summary>Counts every change to the mix, so the program knows
    /// there is something to save.</summary>
    public long Version { get; private set; }

    public void Touch() => Version++;

    /// <summary>Where CalmSynth's plugin is: the setting, or the folder
    /// the CLAP standard names, where CalmSynth's own program puts it.</summary>
    public static string UsualPluginPath => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Audio", "Plug-Ins", "CLAP", "CalmSynth.clap")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Common", "CLAP", "CalmSynth", "CalmSynth.clap");

    /// <summary>Whether there is a plugin at <paramref name="path"/>: a
    /// file, or on the Mac a bundle, which is a folder.</summary>
    public static bool PluginExists(string path) => File.Exists(path) || Directory.Exists(path);

    public int? StripOf(StripRef strip) => strip.Kind switch
    {
        'p' => _partStrips.TryGetValue(strip.Id, out var s) ? s : null,
        'b' => _busStrips.TryGetValue(strip.Id, out var s) ? s : null,
        _ => 0,
    };

    public int? StripOfPart(int part) => StripOf(StripRef.Part(part));

    public StripSetting Setting(StripRef strip) => strip.Kind switch
    {
        'p' => Mix.Parts.TryGetValue(strip.Id, out var s) ? s : Mix.Parts[strip.Id] = new StripSetting(),
        'b' => Mix.Buses.First(b => b.Id == strip.Id),
        _ => Mix.Master,
    };

    public static float Gain(double db) => db <= -90 ? 0 : (float)Math.Pow(10, db / 20);

    /// <summary>What a strip's plugins could not be loaded for, said
    /// once by the program and then forgotten.</summary>
    public List<string> Problems { get; } = new();

    /// <summary>Replaces the mix, as when a file is opened: every strip
    /// the engine has goes, and <see cref="Reconcile"/> makes them anew.</summary>
    public void Load(Mix mix)
    {
        foreach (var strip in _partStrips.Values.Concat(_busStrips.Values))
            _engine.RemoveStrip(strip);
        _partStrips.Clear();
        _busStrips.Clear();
        _bypassed.Clear();
        _engine.ClearPlugin(0, effect: true);
        Mix = mix;
        Apply(StripRef.Master, 0, fresh: true);
    }

    /// <summary>Makes the engine's strips those of the score's parts and
    /// the mix's buses: a strip for each that has none, and none for a
    /// part or bus that is gone. A part that goes keeps its settings,
    /// with its plugins' states as they were, for an undo to bring back.</summary>
    public void Reconcile(Score score)
    {
        var parts = score.Tracks.Select(t => t.Part).Distinct().ToList();
        foreach (var gone in _partStrips.Keys.Where(p => !parts.Contains(p)).ToList())
        {
            Capture(StripRef.Part(gone));
            _engine.RemoveStrip(_partStrips[gone]);
            _partStrips.Remove(gone);
        }
        foreach (var gone in _busStrips.Keys.Where(b => Mix.Buses.All(bus => bus.Id != b)).ToList())
        {
            // Its effect's state was read as the bus was taken out of the mix.
            _engine.RemoveStrip(_busStrips[gone]);
            _busStrips.Remove(gone);
        }
        var made = new List<StripRef>();
        foreach (var bus in Mix.Buses.Where(b => !_busStrips.ContainsKey(b.Id)))
        {
            _busStrips[bus.Id] = _engine.AddStrip(bus: true);
            made.Add(StripRef.Bus(bus.Id));
        }
        foreach (var part in parts.Where(p => !_partStrips.ContainsKey(p)))
        {
            _partStrips[part] = _engine.AddStrip(bus: false);
            made.Add(StripRef.Part(part));
        }
        foreach (var strip in made)
            Apply(strip, StripOf(strip)!.Value, fresh: true);
        // Routing last, once every strip a send might name is there.
        foreach (var strip in made)
            Route(strip);
        foreach (var part in parts)
            _engine.SetStripName(_partStrips[part], score.Tracks.First(t => t.Part == part) is var t && t.PartName.Length > 0 ? t.PartName : t.Name);
        foreach (var bus in Mix.Buses)
            _engine.SetStripName(_busStrips[bus.Id], bus.Name);
        ApplyMutes();
    }

    /// <summary>Sets a strip's fader, pan, and, on a strip just made,
    /// its plugins.</summary>
    private void Apply(StripRef which, int strip, bool fresh)
    {
        var setting = Setting(which);
        _engine.SetGain(strip, Gain(setting.Db));
        _engine.SetPan(strip, (float)setting.Pan);
        // Only when it changes: the engine works its delays out again for it.
        if (_bypassed.GetValueOrDefault(strip) != setting.Bypass)
            _engine.SetBypass(strip, _bypassed[strip] = setting.Bypass);
        if (!fresh)
            return;
        if (which.IsPart)
            LoadInstrument(which, strip, setting.Instrument);
        if (setting.Effect is { } effect)
        {
            BeforeLoad?.Invoke(which, true);
            if (_engine.LoadPlugin(strip, true, _pluginPath(), effect.Id, effect.State) is { } problem)
                Trouble(problem);
        }
    }

    /// <summary>Gives a part its instrument: its own, or with none the
    /// one every track starts with. Where CalmSynth cannot be had the
    /// strip keeps the engine's own saw, and why is said once.</summary>
    private void LoadInstrument(StripRef which, int strip, PluginSetting? own)
    {
        BeforeLoad?.Invoke(which, false);
        if (_engine.LoadPlugin(strip, false, _pluginPath(), own?.Id ?? InstrumentId, own?.State ?? DefaultState) is { } problem)
            Trouble(problem);
        else if (own is null)
            _untouched ??= Patch(_engine.PluginState(strip, effect: false));
    }

    private void Trouble(string problem)
    {
        if (!Problems.Contains(problem))
            Problems.Add(problem);
    }

    /// <summary>Sets where a strip's output and sends go.</summary>
    private void Route(StripRef which)
    {
        if (which.IsMaster || StripOf(which) is not { } strip)
            return;
        var setting = Setting(which);
        var to = setting.Output switch
        {
            -1 => 0,
            -2 => -1,
            var bus => _busStrips.TryGetValue(bus, out var s) ? s : 0,
        };
        if (_engine.SetOutput(strip, to) is not null)
        {
            // What would make a strip hear itself goes to the master instead.
            setting.Output = -1;
            _engine.SetOutput(strip, 0);
        }
        foreach (var bus in _busStrips)
            for (var port = 0; port < 4; port++)
            {
                var send = setting.Sends.FirstOrDefault(s => s.Bus == bus.Key && s.Port == port);
                if (bus.Value != strip)
                    _engine.SetSend(strip, bus.Value, port, send is null ? 0 : Gain(send.Db));
            }
    }

    /// <summary>A strip is silent where it is muted, or where another
    /// part is soloed and it is not. Buses and the master play on.</summary>
    private void ApplyMutes()
    {
        var soloing = _partStrips.Keys.Any(p => Setting(StripRef.Part(p)).Solo);
        foreach (var (part, strip) in _partStrips)
        {
            var setting = Setting(StripRef.Part(part));
            _engine.SetMute(strip, setting.Mute || (soloing && !setting.Solo));
        }
        foreach (var (bus, strip) in _busStrips)
            _engine.SetMute(strip, Setting(StripRef.Bus(bus)).Mute);
        _engine.SetMute(0, Mix.Master.Mute);
    }

    /// <summary>A strip's settings changed: the engine is told, and the
    /// mix is something to save. Where it sends and where it goes are
    /// told only when <paramref name="routing"/> says they changed,
    /// since the engine works its delays out again for each.</summary>
    public void Changed(StripRef which, bool routing = false)
    {
        if (StripOf(which) is { } strip)
        {
            Apply(which, strip, fresh: false);
            if (routing)
                Route(which);
        }
        ApplyMutes();
        Touch();
    }

    private readonly HashSet<(int Strip, int Target, uint Param)> _lanesSent = new();

    /// <summary>Gives the engine every lane as it is played: a point is
    /// in a bar, and is played each time that bar is, at the beat the
    /// performance has the bar on. The fader's are sent as gains. A
    /// plugin's parameter is found afresh by its name each time, since
    /// the plugin may know it by another number after its patch is
    /// loaded; one the plugin no longer shows is left unplayed and kept.</summary>
    public void SyncLanes(Performance performance)
    {
        var sent = new HashSet<(int, int, uint)>();
        foreach (var which in _partStrips.Keys.Select(StripRef.Part).Concat(_busStrips.Keys.Select(StripRef.Bus))
                     .Append(StripRef.Master))
        {
            var strip = StripOf(which)!.Value;
            foreach (var lane in Setting(which).Lanes.Where(l => l.Points.Count > 0))
            {
                uint param = 0;
                if (lane.Target is LaneSetting.Instrument or LaneSetting.Effect)
                {
                    if (_engine.FindParam(strip, lane.Target == LaneSetting.Effect, lane.Name) is not { } found)
                        continue;
                    param = found.Id;
                }
                var points = new List<(double, double, int)>();
                foreach (var bar in performance.Bars)
                    foreach (var point in lane.Points.Where(p => p.Bar == bar.Bar))
                        points.Add((bar.Start + point.Offset.ToDouble() * 4,
                            lane.Target == LaneSetting.Gain ? Gain(point.Value) : point.Value, point.Shape));
                if (points.Count == 0)
                    continue;
                points.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                _engine.SetLane(strip, lane.Target, param, points);
                sent.Add((strip, lane.Target, param));
            }
        }
        foreach (var (strip, target, param) in _lanesSent.Where(l => !sent.Contains(l)))
            _engine.SetLane(strip, target, param, Array.Empty<(double, double, int)>());
        _lanesSent.Clear();
        _lanesSent.UnionWith(sent);
    }

    /// <summary>Puts the mix back as it was kept with a step of undo,
    /// the score being that step's already. A plugin that was on a strip
    /// then and is not now is made again from its state as it was when
    /// it was taken off; one that is on now and was not then has its
    /// state read, for the step that brings it back, and is taken off.
    /// A plugin that is on a strip both then and now is left as it is:
    /// what was done to its patch is CalmSynth's own to undo.</summary>
    public void Restore(Mix kept, Score score)
    {
        var target = kept.Clone();
        StripSetting Then(StripRef which) => which.Kind switch
        {
            'p' => target.Parts.TryGetValue(which.Id, out var s) ? s : target.Parts[which.Id] = new StripSetting(),
            'b' => target.Buses.FirstOrDefault(b => b.Id == which.Id) ?? new StripSetting(),
            _ => target.Master,
        };
        var strips = _partStrips.Keys.Select(StripRef.Part).Concat(_busStrips.Keys.Select(StripRef.Bus))
            .Append(StripRef.Master).ToList();
        var changed = new List<StripRef>();
        foreach (var which in strips)
        {
            var (now, then, strip) = (Setting(which), Then(which), StripOf(which)!.Value);
            if (!now.SameAs(then))
                changed.Add(which);
            foreach (var effect in new[] { false, true })
            {
                var (here, there) = effect ? (now.Effect, then.Effect) : (now.Instrument, then.Instrument);
                // The step is from before the track's first instrument was
                // written down: it is that instrument still.
                if (!effect && there is null && here is { FromDefault: true })
                {
                    then.Instrument = here;
                    continue;
                }
                if (ReferenceEquals(here, there))
                    continue;
                if (here is not null)
                {
                    here.State = _engine.PluginState(strip, effect) ?? here.State;
                    _engine.ClearPlugin(strip, effect);
                }
                if (!effect && which.IsPart)
                    LoadInstrument(which, strip, there);
                else if (there is not null)
                {
                    BeforeLoad?.Invoke(which, effect);
                    if (_engine.LoadPlugin(strip, effect, _pluginPath(), there.Id, there.State) is { } problem)
                        Trouble(problem);
                }
            }
        }
        Mix = target;
        // Buses come and go, and a strip made anew is set as it is made.
        Reconcile(score);
        foreach (var which in changed.Where(w => StripOf(w) is not null))
        {
            Apply(which, StripOf(which)!.Value, fresh: false);
            Route(which);
        }
        ApplyMutes();
        Touch();
    }

    /// <summary>Puts a plugin on a strip, or takes it off with null.
    /// Null, or why it could not be put there.</summary>
    public string? SetPlugin(StripRef which, bool effect, string? id)
    {
        var setting = Setting(which);
        if (StripOf(which) is not { } strip)
            return "That strip is not there.";
        if (id is null)
        {
            _engine.ClearPlugin(strip, effect);
            if (effect)
                setting.Effect = null;
            else
                setting.Instrument = null;
            Touch();
            return null;
        }
        var path = _pluginPath();
        if (!PluginExists(path))
            return "CalmSynth's plugin was not found. Install CalmSynth, or say where the plugin is in Settings.";
        BeforeLoad?.Invoke(which, effect);
        if (_engine.LoadPlugin(strip, effect, path, id, null) is { } problem)
            return problem;
        var plugin = new PluginSetting { Id = id };
        if (effect)
            setting.Effect = plugin;
        else
            setting.Instrument = plugin;
        Touch();
        return null;
    }

    /// <summary>Reads a strip's plugins' states into its settings.</summary>
    private void Capture(StripRef which)
    {
        if (StripOf(which) is not { } strip)
            return;
        var setting = Setting(which);
        if (setting.Instrument is { } instrument)
            instrument.State = _engine.PluginState(strip, effect: false) ?? instrument.State;
        // The instrument every track starts with is written down once its
        // patch is not the one it started with.
        else if (which.IsPart && _untouched is not null && _engine.PluginState(strip, effect: false) is { } state
                 && Patch(state) != _untouched)
            setting.Instrument = new PluginSetting { Id = InstrumentId, State = state, FromDefault = true };
        if (setting.Effect is { } effect)
            effect.State = _engine.PluginState(strip, effect: true) ?? effect.State;
    }

    public BusSetting AddBus(string name)
    {
        var bus = new BusSetting { Id = Mix.Buses.Count == 0 ? 1 : Mix.Buses.Max(b => b.Id) + 1, Name = name };
        Mix.Buses.Add(bus);
        Touch();
        return bus;
    }

    public void RemoveBus(int id)
    {
        // Its effect's state is read first, for an undo to bring it back with.
        Capture(StripRef.Bus(id));
        Mix.Buses.RemoveAll(b => b.Id == id);
        foreach (var setting in Mix.Parts.Values.Concat(Mix.Buses))
        {
            setting.Sends.RemoveAll(s => s.Bus == id);
            if (setting.Output == id)
                setting.Output = -1;
        }
        Touch();
    }

    /// <summary>The mix as files to keep with the score: the settings as
    /// JSON and each plugin's state, read from the plugin now. Parts are
    /// numbered as the file numbers them, in the order they come in the
    /// score; a part that is not in the score is left out. Nothing where
    /// the mix is as a new score's.</summary>
    public Dictionary<string, byte[]> Save(Score score)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var parts = score.Tracks.Select(t => t.Part).Distinct().ToList();
        var saved = new Mix { Buses = Mix.Buses, Master = Mix.Master };
        void Keep(StripRef which, string name)
        {
            Capture(which);
            var setting = Setting(which);
            foreach (var (plugin, slot) in new[] { (setting.Instrument, "instrument"), (setting.Effect, "effect") })
            {
                if (plugin is null)
                    continue;
                plugin.StateFile = plugin.State is null ? "" : $"{name}-{slot}.clapstate";
                if (plugin.State is { } state)
                    files[plugin.StateFile] = state;
            }
        }
        for (var i = 0; i < parts.Count; i++)
        {
            Keep(StripRef.Part(parts[i]), $"part{i + 1}");
            saved.Parts[i] = Setting(StripRef.Part(parts[i]));
        }
        foreach (var bus in Mix.Buses)
            Keep(StripRef.Bus(bus.Id), $"bus{bus.Id}");
        Keep(StripRef.Master, "master");
        if (IsPlain(saved))
            return new Dictionary<string, byte[]>();
        files[MixFile] = JsonSerializer.SerializeToUtf8Bytes(saved, MixJsonContext.Default.Mix);
        return files;
    }

    private static bool IsPlain(StripSetting s) =>
        s.Db == 0 && s.Pan == 0 && !s.Mute && !s.Solo && !s.Bypass && s.Instrument is null && s.Effect is null && s.Output == -1
        && s.Sends.Count == 0 && s.Lanes.All(l => l.Points.Count == 0);

    private static bool IsPlain(Mix mix) =>
        mix.Buses.Count == 0 && IsPlain(mix.Master) && mix.Parts.Values.All(IsPlain);

    /// <summary>Whether there is anything in the mix a plain MusicXML
    /// file would lose.</summary>
    public bool HasSomethingToKeep(Score score)
    {
        var parts = score.Tracks.Select(t => t.Part).Distinct().ToList();
        // An instrument whose patch has been changed is something to keep.
        foreach (var part in parts)
            Capture(StripRef.Part(part));
        return Mix.Buses.Count > 0 || !IsPlain(Mix.Master) || parts.Any(p => !IsPlain(Setting(StripRef.Part(p))));
    }

    /// <summary>The mix a file's extras hold; a new one where they hold
    /// none, or one that cannot be read.</summary>
    public static Mix Read(IReadOnlyDictionary<string, byte[]> files)
    {
        if (!files.TryGetValue(MixFile, out var json))
            return new Mix();
        Mix mix;
        try
        {
            mix = JsonSerializer.Deserialize(json, MixJsonContext.Default.Mix) ?? new Mix();
        }
        catch (JsonException)
        {
            return new Mix();
        }
        foreach (var plugin in mix.Parts.Values.Concat(mix.Buses).Append(mix.Master)
                     .SelectMany(s => new[] { s.Instrument, s.Effect }))
            if (plugin is not null && files.TryGetValue(plugin.StateFile, out var state))
                plugin.State = state;
        return mix;
    }

    // -- What is said --

    public static string Db(double db) =>
        db <= -90 ? "off" : db == 0 ? "0 dB" : $"{(db < 0 ? "minus " : "plus ")}{Math.Abs(db).ToString("0.#", CultureInfo.InvariantCulture)} dB";

    public static string PanName(double pan) =>
        Math.Abs(pan) < 0.005 ? "centre" : $"{Math.Round(Math.Abs(pan) * 100)}% {(pan < 0 ? "left" : "right")}";

    public static readonly string[] PortNames = { "input", "sidechain 1", "sidechain 2", "sidechain 3" };
}
