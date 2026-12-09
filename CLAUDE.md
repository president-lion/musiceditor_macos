# Music Editor

A Lightspeed program for writing music in notation by ear: a list of
tracks and a timeline, notes typed by letter as MuseScore has it or
played on a MIDI keyboard, MusicXML as the file format, sound through
CalmDAW (a mixer of strips and buses, with CalmSynth as instrument and
effect), and print through MuseScore. The repository, the namespace, and the package key are
`musiceditor`; the name the user hears is Music Editor, a working name.

It ships as a signed assembly the Lightspeed shell loads at startup,
reloads when a new version is installed, and refuses if it does not
verify. Lightspeed's own project guide (`CLAUDE.md` in the Lightspeed
checkout, section 4) is the contract; this file covers what is
specific to this repository.

It is GPL-3.0-only (`LICENSE`), as Lightspeed and every program it
loads are. MuseScore is GPL too, and is only ever run as a separate
program.

# 1. Layout

- `MusicEditor\` - the program, `Lightspeed.MusicEditor.csproj`:
  - `Fraction.cs` - an exact fraction. Every time in the score is one,
    as a fraction of a whole note, so tuplets never round; divisions
    exist only in a file.
  - `Model.cs` - the score (section 2), and the edits that keep its
    rules: `Score.Place`, `Score.Retime`, `Score.Chain`, `Score.Lookup`,
    `Score.Stops`; and `Durations`, which says what one note can write
    and splits what it cannot.
  - `Session.cs` - one open score with where the user is in it, and
    undo, which is whole copies of the score, each with the mix as it
    was.
  - `Words.cs` - everything said about music: pitch names (the letter
    A is spoken "eigh"), note values in American or British names,
    lengths in beats, keys. Also `Spelling`: which name a pitch gets.
  - `TimelineView.cs` - the timeline widget (section 3).
  - `MusicXml.cs` - reading and writing (section 4).
  - `Playback.cs` - the performance pass, which turns the score into
    notes in beats, and the player that keeps the engine's notes those
    of the score (section 5).
  - `Engine.cs` - `IEngine`, what makes the sound, and `CalmDawEngine`,
    which is CalmDAW's library behind it (section 5).
  - `Mix.cs` - the mix: what each strip is set to, kept apart from the
    score, and `Mixer`, which keeps the engine's strips those of the
    score's parts and the mix's buses (section 6).
  - `Recorder.cs` - a take from the keyboard made into notation
    (section 7).
  - `EnvelopeView.cs` - an automation lane as a widget (section 8).
  - `NoteSlider.cs` - a slider whose value is a note.
  - `MusicEditorProgram.cs` - the entry point, the definition, the
    instance (files, tracks, the event commands, the dialogs), and
    `MuseScore`, which runs the engraver.
- `MusicEditor.Tests\` - xUnit, headless, through Lightspeed's
  harness. `ModelTests` hold the score's rules, `MusicXmlTests` the
  files (and print, on a machine with MuseScore 4), `MusicEditorTests`
  what is heard key by key, and `DawTests` the mixer, the keyboard,
  and the mix in a file. `RecordingEngine` is an `IEngine` that makes
  no sound and writes down what it was asked; it plays in the app's
  time, so a test waits and asks what was heard. One test goes the
  whole way through CalmDAW's library to a WAV file, and one, only
  where `MUSICEDITOR_DEVICE` is set, through the sound device.
- `MusicEditor.slnx` - both.

Lightspeed is a separate checkout, found through the `LIGHTSPEED_ROOT`
environment variable - read live by `Directory.Build.props` on every
build, `c:\CalmcomputersCentral\repos\lscs` when unset - and reached
from both project files as `LightspeedRoot`. SRUI must sit beside it.
`Lightspeed.Core` and `Lightspeed.Files` are project references with
`Private=false`: they are the shell's, shared with every program.

CalmDAW is a separate checkout too, `..\calmdaw` or where the
`CALMDAW_ROOT` environment variable says. The program carries its
`calmdaw.dll` beside its assembly: a publish builds it first, and any
other build takes what its `target\release` has, warning when there is
none. Without the library the program runs and is silent, and says so
once.

# 2. The Score

A `Score` is bars and tracks. A `Bar` holds what changes at the start
of a measure for every track - time signature, key, tempo - and a
length of its own when it is not its time signature's (a pickup bar).
It also holds the repeat signs: `RepeatStart` on a repeat's first
measure, and `RepeatEnd`, how many times it is played, on its last.
`Score.RepeatAt` finds the repeat a measure is in, `Score.AddRepeat`
makes one (any it overlaps gives way, since a repeat does not hold
another), and `Score.ExpandRepeat` writes one out.
A `Track` is one lane: one voice of one staff of one instrument, with
its elements measure by measure. Tracks that share a `Part` are one
instrument, so a piano's two staves, or a second voice, are further
tracks, and the timeline only ever shows one voice.

An `Element` is a chord or a rest: an exact offset in its measure, an
exact duration, and its notes (none is a rest). A `Note` is a spelled
pitch - letter, alteration, octave - and whether it is tied to the
same pitch in the element that follows.

The rules, which every edit keeps or is refused:

1. Within a track's measure, elements are in order, never overlap,
   and never cross the measure's end.
2. Rests are real but not required. Empty space is allowed, and is
   nothing: playback ignores rests and empty space alike.
3. A note crossing a barline, or of a length no one note can write
   (five sixteenths), is tied pieces. Ties are stored on the pieces,
   so the writer's choice between a dotted quarter and a quarter tied
   to an eighth is kept. `Score.Chain` finds the pieces of one note,
   and the time commands work on the chain as the one note it is:
   `Score.Retime` takes the pieces out and puts the note back, split
   afresh, or changes nothing.
4. A note goes in beside what is there and never over it
   (`Score.Place`, `Session.InsertNote`): it takes empty space and
   rests, and a rest it covers part of is left shorter; onto a chord
   of the same length it joins the chord; onto notes of another
   length it is refused, with what to do instead (delete, or another
   voice).

The cursor is a time, not an element (`Pos`: a measure and an offset),
and what is there is looked up each time (`Score.Lookup`: an element
starting there, the inside of one, empty space, or past the end).
Nothing holds a reference to an element across edits. One past the
last measure is a place, read "double barline", and writing there
makes the measure; a file is written with a final barline there, and
a plain final barline read from a file is not kept as a passenger.

# 3. The Timeline

`TimelineView` is the one editing widget, role "timeline", with no
name: it is the only one of its kind, and the track list says which
track it is on. Its item is what is at the cursor, read as "C 4, E 4
quarter", "half rest", "empty, 2 beats" (what is left of the space
from the cursor), or "inside G 4 half, 1 beat in"; "bar 3" leads
when the measure is not the one last read, with what changes there.
A move makes a new item, which is read whole; an edit under a still
cursor rewrites the item, and what the key says (the note's name) is
heard in place of the reading.

- Left and Right go to the next note or rest, passing over empty
  space. The one exception is the space after the last thing in the
  track, which is a stop of its own between that thing and the double
  barline: it is where the piece carries on. Other empty
  space is reached by Home and End (the measure's first and last
  places), the page keys, Jump, and Control+End, and is where the
  cursor is left after a note is typed; landed in, it is one stop
  that ends at the barline.
  Up and Down pick one note of a chord, coming in from the bottom
  going up. Page Up and Page Down move a measure and keep the beat.
  Home and End are the measure's ends; with Control, the piece's
  start and the place after its last element. Control+J jumps to a
  measure and beat exactly, which can be inside a note; Control+
  Shift+J says where the cursor is.
- A letter puts the note in for the current duration and moves on;
  Shift with a letter puts it in and stays, building a chord. A chord
  remembers which hold of Shift made it (the widget counts Shift's
  releases on the physical key stream): another Shift letter in the
  same hold joins it, one in a new hold starts the next chord, and a
  plain letter goes past it. A letter the chord already has goes in
  at the nearest octave it does not have, then on up. A letter is the nearest one to the note
  before it, as the key signature has it.
- Digits set the grid, the length new notes get and the unit of the
  nudges: 1 a whole note, 2 a half, 4 a quarter, 8 an eighth, 6 a
  16th, 3 a 32nd, as REAPER has them, then 5 a 64th, 7 a 128th, 9 a
  double whole. Shift with a digit changes the note that is there.
  Equals and Dash step the grid a note value longer and shorter
  within its type (dotted eighth to dotted quarter); with Shift they
  turn the type: plain, dotted, triplet. Period dots it. Backspace
  asks for any length as a fraction of a whole note ("1/8", "1 12");
  0 puts in a rest.
- A tuplet is nothing but its length: a twelfth is a triplet eighth.
  `Durations.TryTuplet` reads the tuplet off the odd part of the
  length (3 in 2, 5 in 4, 7 in 4), and whatever makes an element
  (`Score.Place`) sets its ratio from that, so tuplets are typed,
  moved, resized, and copied as any note is.
- The changes act on the note just typed while the cursor has not
  moved since, otherwise on what the cursor is on, or the one note
  picked in it. Control+Up and Control+Down change it by what the
  ring is set to, and Control+Left and Control+Right turn the ring:
  semitone, diatonic step, duration. Control+Shift+Up and Down are
  octaves. N and Shift+N are a semitone up and down, Alt+N and
  Alt+Shift+N an octave; Shift+Period and Shift+Comma are a semitone
  too, and Shift+Apostrophe and Shift+Semicolon an octave, for the
  right hand while the left builds a chord with Shift held; L and Shift+L lengthen and shorten by the
  grid unit; P and Shift+P nudge later and earlier by it, moving
  nothing else; T ties; R respells. A semitone is named as the key
  names it, else a natural, else a sharp going up and a flat going
  down (`Spelling`).
- Marks (`Marks`, flags on an element): S staccato, U tenuto, V
  accent, O marcato, Shift+H fermata, each a toggle on the note or on every
  note selected; a fermata goes on a rest too. They are read after
  the note ("C 4 quarter, staccato"), written as MusicXML
  articulations and read back, and go with a note when it is moved,
  resized, or copied. On a tied note they are on its first piece.
  Playback halves a staccato, holds a tenuto, and plays the accents
  louder; a fermata is not played yet.
- W goes to the start of the track, as Control+Home does.
- Q quantizes and H humanizes, the notes selected or with none the
  whole track. Quantize brings each note to the grid, its start
  rounded within its bar and its length to grid units, and writes
  them again as a take from the keyboard is written (`Recorder.Tidy`,
  `Recorder.Write`), so what then overlaps goes to another voice; a
  note keeps its name, its marks, and how hard it is struck. Humanize
  asks, with two sliders, by how many milliseconds and how much
  velocity, and changes how each note is played and not how it is
  written: `Note.Late`, a note's own offset in quarter notes, which
  the performance adds and the file keeps as the note's `attack`.
  Doing it again draws afresh from where the notes are written;
  Quantize clears it. A note's velocity and lateness go with it when
  it is moved, resized, copied, or pasted.
- Repeats. Control+R makes the bars the selection touches, or with
  none the bar the cursor is in, a repeat ("Repeat, bars 2 to 4"). It
  is the bars', so every track's, and a selection that ends on a
  barline does not take in the bar after. Doing it again over a
  repeat that is there replaces it: that is how its range is changed.
  The signs are read with the bar ("bar 2, repeat start", "bar 4,
  repeat end"). Shift+Q goes to the first bar of the repeat the cursor is
  in. Control+Shift+R expands it: its bars are copied after it, once
  for each further time through, in every track, the signs come off,
  and what follows moves later; a tempo, key, or time that changed
  inside it is put back on the copy's first bar, so it sounds as it
  did. A repeat with numbered endings is not expanded yet. Remove
  Repeat (no key) takes the signs off and leaves the music.
- Shift with a move selects, from where the cursor was to where the
  move goes: Left and Right, Page Up and Page Down, Home and End (End
  to the barline), with Control the piece's ends, and Control+A the
  whole track. Each says what it took in or let go ("D 4 quarter
  selected", "3 notes unselected"). A selection is a stretch of time
  in the one track (`Session.Anchor` to the cursor), and holds every
  element that starts in it; any move without Shift ends it. With a
  selection, the pitch changes act on every note in it, Nudge Later
  and Earlier move it whole, and Delete empties it.
- Control+C, X, and V copy, cut, and paste the selection, or with
  none the element under the cursor. What is copied is whole notes:
  tied pieces that are all taken are one note, split afresh where
  they are pasted. The clipboard is the program's own, shared by
  every score open in it. Paste goes in at the cursor beside what is
  there, all of it or none, and the cursor lands after it.
- A note moved or pasted onto a chord that starts at the same place
  and lasts the same time joins it (`Score.PlaceOrJoin`); onto notes
  of another length it is refused.
- Delete takes what is under the cursor and leaves empty space.
  Control+Z
  and Control+Y. Space plays from the cursor, and stops.

All of these but the letters and digits are commands of the widget
(`ICommandOwner`), so they are in the palette while the timeline is
where the user is, and can be rebound. The track list is a list beside
the timeline, reached with Tab; choosing a track there changes the
lane and keeps the time.

The program's own commands: New, Open, Save, Save As, Export PDF,
Export Audio, Project Settings (Alt+Enter: the first bar's tempo, time
signature and key), Play From Start, New Track, New Voice, Rename Track,
Delete Track, the mixer's (section 6), the keyboard's (section 7), a
Key command for each of the fifteen signatures (the
major and minor that share one are one command, said as the pair:
`KeySig.Paired`; a file that states a mode keeps it), Time commands
for the common signatures and Time Signature for any, Tempo, and a
Clef command for each clef. Key, time, and tempo go on the measure
the cursor is in; a time signature that would cut notes off is
refused.

# 4. MusicXML

The partwise form, as the file format and never the model. Reading
makes positions exact (the format's running cursor, backup, forward,
and chord flag); writing works them out again. Each staff and voice
of a part with notes in it becomes a track. What is not modelled -
dynamics, text, chord symbols, barlines, layout, grace notes - is
kept as XML by part, measure, and offset (`Score.Passengers`) and
written back where it was. A barline's repeat sign is the exception:
it is read onto the `Bar` and taken off the barline, which is then
kept only if it holds something else (an ending); the writer puts
the sign back on that barline, or on one of its own. Tuplets are written with their brackets,
worked out from where a run of them is back on the plain grid
(`TupletBrackets`); for print the rests that fill a gap finish an
unfinished tuplet. How hard a note was struck, where it was played in,
is the note's `dynamics` attribute, a percentage of forte.

The program's own file is the compressed form, `.mxl`: a zip holding
the score, the container that names it, and, in a folder `calmdaw/`,
the mix as `mix.json` and each plugin's state as a file of its own
(`MusicXml.WriteCompressed`, `Mixer.Save`). Another program reads the
score and passes the folder over (MuseScore 4.7.6 opens one and
prints it); a file it saves again has lost the mix. A plain `.musicxml` is read and saved as it always was, and holds
the score alone: saving one whose mix is more than a new score's says
so, and the mix still counts as unsaved.

Empty space is written as a `forward` element, so a saved file reads
back exactly; another program shows it as nothing. For print
(`fillGaps`), the first voice of each staff has its empty space
written as rests split by the metre (`Durations.SplitByMetre`), an
empty measure as a whole-measure rest. An invisible rest read from a
file is empty space.

Print is MuseScore 4 run as a program: `MuseScore.Render` writes the
print form to a temporary file and runs `MuseScore4.exe -o out.pdf
in.musicxml`, on a worker; the outcome is announced. Its place is a
setting, defaulting to `C:\Program Files\MuseScore 4\bin`. MuseScore
4.7.6 does not export braille from the command line.

# 5. Sound

`IEngine` is what makes the sound, and the one seam the tests
replace. In the program it is `CalmDawEngine`: CalmDAW's library
(`repos\calmdaw`, whose own guide says how it works), heard through
the shell's sound device. SRUI is handed the library's read function
as a `NativeAudioSource`, so nothing of this program runs on the audio
thread, and the library is never unloaded. Lightspeed's audio service
is not used: the program takes the host's `SoundManager`
(`context.App.Audio`) and disposes its one sound, and then the engine,
when the instance closes. A sound fed this way is dropped when the
device is rebuilt, as on a change of buffer size; `Tick` gives it
again.

`Playback.Perform` turns the score into a `Performance`: every note
of every part with its start and length in quarter notes from the
start of the route, ties merged, with its velocity (the note's own
where it was played in, else by its marks); the bars in the order
they are played; and the tempo. Repeats are taken: `Playback.Route`
is the measures in that order, read from the bars' repeat signs and
from the numbered endings on the barlines a file carried, which are
passengers and not part of the model. A repeat with no start sign
goes back to the beginning; an ending is played only on its own time
through. Segno, coda, and da capo are not followed.

The engine always has the score as it is: after every change, the
instance's ticker sees the session's version has moved and gives the
engine each part's notes again (`Playback.Sync`), playing or not, so
an edit made while playing is heard. Playing is then only "from this
beat": the first time the cursor's measure comes up. It stops at the
end of the last bar. `Playback.Playhead` is the measure and beat
being heard, from the engine's own clock less how late the mix and the
device are, and Control+Shift+J says it while something plays.

A note is sounded as it is typed and as the cursor lands on it (a
setting), on the current track's strip, which is the engine's live
strip: heard at once, where every other strip is rendered ahead.

The metronome has three ways, which Metronome (Control+Shift+M)
turns through: off, while recording, which is how it starts, and
whenever the piece plays. Where it clicks for a recording it counts
one bar in first; off, a recording starts at once. It clicks on every
counted beat (`TimeSig.Beat`, so twice a bar in 6/8), higher on the
first of a bar. Metronome Settings (Alt+Shift+M) has its level, 3 dB
under the engine's own to begin with, and "Tap division for compound
or unusual time signature": compound time is then clicked on every
unit, the ones between the beats quieter (`Performance.BarClicks`).
A signature that is not compound is counted in its units already, so
five four and seven eight click every unit either way.

Export Audio (Alt+R, as REAPER's render) renders the whole piece to a WAV file, with three seconds
after it, on a worker that holds the engine and strings only.

# 6. The Mixer

A strip for each part of the score (not each track: a piano's two
staves, and every voice, are one instrument), one for each bus, and
the master. `Mix` is what each is set to: level in dB, pan, mute,
solo, its plugins, where its output goes, and its sends. It is kept
apart from the score, but undone with it: each step of undo keeps a
copy of the mix beside its copy of the score (`Session.Keep`,
`Mix.Clone`) and puts it back with it (`Session.PutBack`,
`Mixer.Restore`), so every command of the mixer is a step of
Control+Z like any other. A fader or pan moved several steps running
is one step (`Session.RememberOnce`). A step that changed only the
mix says what it undid and reads nothing again, the cursor being on
what it was on (`Session.LastAside`). A copy shares its plugins with
the mix and does not copy them: a `PluginSetting` is one plugin as it
was once put on a strip, with its state as last read. Taking a plugin
off, by a command or by an undo, reads its state first, so the step
that brings it back makes it again as it was. A plugin that is on a
strip before and after a step is left alone: what was done to its
patch is CalmSynth's to undo, in its tree. A part that leaves the
score, as by an undo or Delete Track, keeps its settings in the mix,
with its plugins' states read from them as it went, and gets them
back with its strip if it returns. `Mixer.Reconcile` makes the
engine's strips match after every change.

Every track's instrument is a CalmSynth. It starts with the patch
built into the program, `MusicEditor\saw.calmsynth` (a saw through a
low pass that opens with each note and with how hard it is struck;
made and changed with CalmSynth's command line), wrapped as a
plugin's saved state (`Mixer.DefaultState`). The Instrument command
is which instrument the track is, its name in the score and in print,
from the General MIDI list; every one of them plays that patch for
now, and the patch is the track's own to change in its tree. An
instrument nobody has changed is not written down: `StripSetting.
Instrument` is null, the file keeps nothing of it, and a plain
MusicXML file loses nothing by it. It is written down the first time
its state is read and its patch is no longer the one it started with
(`Mixer.Capture`, comparing patches with their names taken out
against what the first untouched one saved as), and is then kept as
any plugin is. Where CalmSynth cannot be loaded a track plays the
engine's own saw, and why is said once. Effect puts CalmSynth's
effect on a track, a bus, or the master, and Bypass Effect passes it
over. A plugin's state is read when the file is saved. A plugin telling the
host its state changed, as when its patch is edited, makes the
document unsaved.

CalmSynth's controller is built in (`EmbeddedController`; CalmSynth's
docs/controller/embedded.md is the contract). The program references
the controller's project, `..\CalmSynth` or where `CALMSYNTH_ROOT`
says, and so carries a copy of its assembly with the plugin and
command line that travel with it: the plugin loaded is that one
(`EmbeddedController.PluginPath`, unless the setting names another),
so the trees and the instances are one build and speak one protocol
whatever CalmSynth is installed. The instances connect to a socket of
this instance's own, each under a name that says its strip
(`Instance.Tag`), told to it by the environment just before it is made
(`Mixer.BeforeLoad`). They do not appear in the CalmSynth program, or
to its command line's `--live`. The controller is made only where the
engine is CalmDAW; the tests' recording engine has none.

The patch tree of the strip's instrument, and after it its effect's,
are widgets in the window after the track list, a Tab on, named
"Instrument" and "Effect" whatever their patches are called, and
there once their instances have connected. They are those of the strip last chosen from the
timeline or the track list, so going into a tree does not change
whose it is (`PlaceTrees`, from the ticker). Every command of the
controller is the tree's own, and answers there ahead of the
program's on the same keys: Control+O opens a patch, Control+S saves
one. The Mixer and Keyboard dialogs have the strip's trees too, after
their controls, for as long as they are open; a tree keeps its line
through the move. They go back to the window on the tick after the
dialog has closed, since a widget made in the window while a dialog
is open belongs to the dialog.

The track list holds the tracks, then the buses ("Reverb, bus"), then
"Master". The mixer's commands act on the strip chosen there while
the list is where the user is, and otherwise on the timeline's
track's:

- Volume Up and Down (Alt+Equals, Alt+Dash) a dB at a time, and
  Volume, typed; Pan Left and Right (Alt+Comma, Alt+Period) a tenth
  at a time, and Pan Centre. Alt with the arrows is the framework's.
- Mute (F5) and Solo (F6): a solo silences the other tracks, not the
  buses or the master. Bypass Effect (F7).
- Mixer Status (Alt+I) says everything the strip is set to.
- Mixer (Alt+P, as OSARA has a track's parameters) is the strip as a
  dialog of sliders: level, pan, mute, solo, and each send's level.
  Space plays from a slider, as from the timeline; on a check box it
  is the box's own.
  A level at the bottom of its slider, minus 60, is off.
- Effect (Control+Shift+E) puts a strip's effect on or takes it off.
- New Bus (Control+B); Rename Track and Delete Track act on a
  bus chosen in the list.
- Send: to a bus, to its main input or one of its three sidechains,
  which are the inputs of its CalmSynth effect, at a level in dB;
  "off" takes the send away. Output: the master, a bus, or nothing
  but the sends. What would have a strip hear itself is refused.

# 7. The MIDI Keyboard

The engine opens the MIDI input (a setting names it; blank is the
first there is), plays its keys on the live strip itself, and stamps
each with the beat that was being heard; the program only reads them
from its ticker. So the keyboard plays the current track's instrument
whatever the app's thread is doing, and from any tab of the shell.
The input is one program's at a time: the first score opened has it
until it closes.

Keyboard Mode (F8) turns between two uses of it:

- Live, the default: the keyboard plays. Record (F9) plays from the
  cursor after a bar counted in, and again, or Space, ends the take,
  which is written into the score as one change ("Recorded 12 notes,
  1 voice added"). `Recorder` makes it notation: starts are rounded
  to the grid within their bar and lengths to grid units, so the
  digit keys choose the resolution and a triplet grid gives triplets;
  a note that runs up to a grid unit into the next is cut where the
  next begins; notes struck together and let go within a grid unit of
  each other are one chord; and whatever still overlaps goes to the
  next voice of the same staff that will take it, a new voice where
  none will, up to four. A take goes in beside what is there, by the
  score's rules, on the cursor's staff. Each note keeps how hard it
  was struck (`Note.Velocity`), which is how it plays.
- Step entry: each key is a note typed, for the current duration, as
  a letter is, named as the key signature names it; with Shift held
  the keys join one chord (`TimelineView.EnterKey`).

Keyboard (Alt+B, as REAPER's virtual keyboard) is a keyboard played
from the computer's, for as long as its dialog is open: Z plays the
centre note, middle C until it is moved, and from a C, Z to M are the
white keys of an octave with S, D, G, H, J its black keys, and Q to P
with the digits the octave above, each sounding for as long as it is
held. Left and Right move it an octave and Up and Down set how hard it
strikes. Its dialog is the keyboard, the track's Instrument tree and
its Effect's, the centre note, and Close. The centre note is a
`NoteSlider`: the arrows move it a semitone, the page keys an octave,
and a letter takes it to the nearest note of that name, with Shift
its sharp, or its flat where the key signature is of flats; it is
read as a note is. Its keys are stamped by the program as they are pressed, so
they are as steady as the app's thread, and are recorded as a MIDI
keyboard's are: Record works with it and no MIDI keyboard. It does not
type notes; the letters do that in the timeline.

The program's own commands work in a dialog too, so a widget in one
does not bind their keys again.

Quick Monitoring passes over effects on the track being played that
are later than 12 ms, so playing stays quick under a slow chain.

# 8. Automation

A strip has a lane for each thing of its that is automated
(`LaneSetting`, in the mix): its fader, in dB; its pan; or a parameter
of its instrument or effect. CalmSynth shows its host every input of
a patch that is not for sound as a parameter, named for its module
("filter cutoff") and worded in its own units, and that name is how a
lane knows its parameter, found afresh each time the lanes go to the
engine. A setting is not automated: the host changing one is an edit
to the patch.

A point (`LanePoint`) is in a bar, as a note is, with a value and a
shape, which is how the lane gets from it to the next: hold, linear,
slow start, slow end. So a bar played twice plays its points twice
(`Mixer.SyncLanes`, which lays them along the performance). The
engine works a lane out once a block and lines it up with the notes
(CalmDAW's guide). Lanes are part of the mix: saved with it, and a
step of undo like the rest.

`EnvelopeView` is a lane as a widget, role "automation", named for
what it automates. Its cursor is the timeline's. Left and Right go
from point to point; Up and Down move the cursor a grid unit earlier
and later; Enter puts a point there, or changes the one there, asking
its value in the parameter's own words; Control with Up and Down
nudge a value and Shift with them turn the shape; P and Shift+P move
a point by the grid; Shift with Left and Right selects, Control+A all;
Delete, Control+C, X, V. The digits set the grid and Backspace asks
for it, as in the timeline, whose grid it is; Space plays.

In the window it is a Tab on from the patch trees, and is the lane of
the line the cursor of the tree last in is on
(`EmbeddedController.Parameter`), and is there only while that line
is one the plugin gives its host a parameter for. In the Mixer dialog the Volume and
Pan sliders each have theirs a Tab on.

Expand Repeat does not yet copy a repeat's points to the bars it
makes, nor move the points of the bars after it.

# 9. Build, Test, Publish

- `dotnet build` - builds the program and, because `Lightspeed.Core`
  is a project reference, whatever of Lightspeed it needs. A Debug
  build also packs and signs the program into Lightspeed's
  `artifacts\dev\`, which a Debug Lightspeed shell installs from at
  startup and while it runs. Packing needs this machine's signing key
  (`Pack keygen` in Lightspeed's `Tools\Pack`).
- `cargo build --release -p calmdaw` in the CalmDAW checkout, after
  a change there or on a fresh clone, before building this.
- `dotnet test` - the whole suite, headless, in a few seconds.
  `MUSICEDITOR_PDF=<path>` keeps the PDF the print test makes, and
  `MUSICEDITOR_MXL=<path>` a compressed file with a mix in it.
- `dotnet publish MusicEditor` - packs a signed
  `artifacts\musiceditor-<version>.lsi` in the Lightspeed checkout.

Bump `Version` in `Lightspeed.MusicEditor.csproj` for a release; the
key (`musiceditor`) never changes.

# 10. Conventions

- What is said follows REAPER where it has a word: a measure is a
  "bar", and a place is "bar 3 beat 2 50%", the percentage being how
  far through the beat (`Words.Position`). The code and this file
  say measure for the thing itself.
- Speech follows `c:\CalmcomputersCentral\guidelines\screen-reader.md`.
  Terse; never repeat what was just spoken.
- Tests assert what a reader hears, through SRUI's harness. In a
  test, Shift is a key of its own: `Down` it before the Shift letters
  of a chord and `Up` it after, as a keyboard does.
- A program-defined type never leaves the instance that made it, and
  the instance never pushes a delegate into the shell (Lightspeed's
  guide, section 4.7). The print worker holds strings only.

# macOS

The program builds and runs under Lightspeed's Mac build (8 December 2026). Set
LIGHTSPEED_ROOT and CALMSYNTH_ROOT, as Directory.Build.props' default is a
Windows path. CalmDAW's library is libcalmdaw.dylib there
(`CalmDawEngine.LibraryFileName`, and the project file's CalmDawFile); a
CalmSynth plugin is a bundle, a folder (`Mixer.PluginExists`), found by default
in ~/Library/Audio/Plug-Ins/CLAP; MuseScore is looked for at
/Applications/MuseScore 4.app/Contents/MacOS/mscore. The built-in controller
sets the variables its instances read with libc's setenv too, as .NET's own
does not reach native code off Windows (CalmSynth's EmbeddedController).
