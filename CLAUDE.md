# Lightspeed

A Windows productivity suite for screen-reader users: a launcher shell
hosting a set of programs - file browsing, text editing, media playback,
reference lookup - in one window, under one focus model and one speech
stream.

It is built on SRUI (`..\srui`), which provides the accessible widget
tree, focus, dialogs, shortcuts, speech, and audio. This repository is
almost entirely product code; the platform layer lives there.

Lightspeed is GPL-3.0-only (`LICENSE`), and so is every program it
loads: a program runs in the shell's process, so the two are one work.
Rory holds the copyright and takes no outside contributions;
CalmComputers' private `guidelines\licensing.md` says why.

# 1. Layout

- `Lightspeed` - the entry point. Services, the program
  registry, one `MultiAppHost`.
- `Core` - the shell and its services: the program contract,
  commands and bindings, the palette, search, settings, audio, file
  routing, the index with its subscriptions and log, the drive layer
  (section 5), and `ConsolePane`, the input-plus-transcript widget a
  command line, a REPL, or a chat is built on.
- `Embeddings` - the shell's sentence embeddings:
  `OnnxEmbeddingService`, Core's `IEmbeddingService` over ONNX Runtime
  and Microsoft.ML.Tokenizers. Carried by the executable like Home and
  Settings, never by a program, so the runtime and its native library
  load once for the process and no package carries them; programs reach
  it through `Shell.Embeddings`. `Catalogue.cs` pins each model to a
  Hugging Face commit with its files' sizes and SHA-256s: a model is
  fetched on first use into the profile's `models\` folder, streamed to
  a `.part`, checked, then renamed into place, and checked again before
  each load. bge-small is the default; the global choice is the
  "Embedding model" line on the Settings screen (the `embeddings`
  document). `Tests/EmbeddingServiceTests.cs` measures each model's
  baseline against this machine's copy and returns at once without one.
- `Files` - the filesystem UI above the shell: `DirectoryPane`,
  the file dialogs, Open With, the clipboard, shell interop, and the
  filesystem search provider. A library, not a program.
- `Home` - the launcher and task switcher. The shell root.
  Its search also covers the Windows Start menu, read from the
  shell's apps folder (`shell:AppsFolder`), which is the shortcut
  folders and the packaged apps as Windows itself merges them:
  `IFileOpener.EnumerateStartMenu` lists it (about half a second, so
  never on the app thread), `Shell.StartMenu` (`Core/StartMenu.cs`)
  keeps the listing - started by the entry point, refreshed on a
  thread of its own when a search reads one older than a minute - and
  `StartMenuProvider` filters it per keystroke. An entry's id decides
  what it is (`StartMenuEntry.IsProgram`): "external program", or
  "start menu various" for the help files, folders, web links, and
  uninstallers installers leave beside one. Either launches through
  the apps folder by that id (`SearchAction.LaunchApp`), and is
  learnable under an `app:` key.
  Ranking within a match kind is `SearchScoring`'s bonuses: what
  being a kind of thing is worth, plus what its use has earned.
  Use is frecency (`Core/RecencyService.cs`): the sum over every use
  of one half to the power of its age in fortnights, kept as one
  number and the day it was true, so daily use levels off near 20;
  `SearchScoring.Frecency` turns that into a share of a bonus's
  headroom, `score / (score + 10)`, so the first few uses count for
  most and no amount earns more than all of it. Paths earn it by
  being opened; programs and Start menu entries by being started by
  name from Home (`TouchLaunch`) - a program spawned to open a file
  is the file's use, not the program's. This is apart from the
  learned picks, which tie one exact query to what was chosen for it
  and sit above every match; frecency lifts a thing under any query
  that finds it. A program nobody starts sits under any file in use;
  one started daily reaches a just-opened file's bonus.
  Home also holds the notifications list (section 7), last in its
  tab order, on Alt+N.
  Ctrl+Tab walks the tasks in order of use (SRUI's
  `MultiAppHost.RecentApps`), and a walk does not reorder them: a
  task becomes the last used when it is activated on purpose (Go
  Here, a task-list pick, a spawn) or takes any input but the
  switching combos, so passing through one costs nothing and two
  tasks toggle. Closing the task in front lands on the last used.
  Home's task list has its own order, the "Task list order" setting
  (`Home/HomeSettings.cs`, Home's `home` document): as opened by
  default, since a list is learned by position, or last used first,
  or by name.
- `Explorer` - the file browser. A thin wrapper over
  `DirectoryPane`.
- `Editor` - the text editor.
- `MediaPlayer` - audio playback, playlists, the FX rack.
- `Wikipedia` - the reference reader ("Wick").
- `Terminal` - a shell in a Windows pseudo-console (ConPTY,
  through `PseudoConsole.cs`, the kernel32 calls vendored from
  Microsoft's Pty.Net), its screen kept by an XTerm.NET buffer and read out
  as lines under a `ConsolePane`. Python, git, and ssh see a real
  console. A keyboard lock (Ctrl+Shift+Space) sends every key to the
  console until the same combo releases; full-screen programs (vim,
  nano) lock by themselves and are read by frame diffing, with the
  screen mirrored into the output box for review while released.
- `PuzzleSet` - small logic games, and the low-stakes place to
  get used to Lightspeed. A menu (puzzle list, instructions, the
  selected puzzle's settings in tab order with the seed last) and a
  game: what `Puzzle.BuildInput` builds - by default a `LineBox`, an
  edit box whose Enter submits, and a board for a puzzle that wants
  one - then an "Output" list every puzzle gets, its cursor on the
  newest line. They sit straight on the app, with no group round
  them. However a move is entered it reaches the game as a string. A
  puzzle is a `Puzzle` subclass and must be
  deterministic - settings, `Streams` (our own seeded generator, one
  stream per purpose), and the moves applied, nothing else - because a
  save (`.puzzle`, a file the user names) is the settings, the seed,
  and the list of moves, replayed into a fresh puzzle; the program
  writes it and a puzzle holds no serialization code. `Puzzle.Version`
  moves when old moves would play out differently, and a save from
  another version is declined. A puzzle never withholds the answer
  once the attempt is over. New puzzles join `PuzzleSetProgram.Catalogue`.
  Find The Rules draws its hidden rules from `RuleLibrary` (`Rules.cs`),
  each a predicate or a generated sequence, and a round shows a rule's
  first members, so a rule earns its place by how it opens;
  a new rule is a line there and a bump of `FindTheRules.Version`, and
  `FindTheRulesTests` prints each round's pool and its entropy, the
  tuning table. Nothing that decides a draw may use `Math.Pow` or its
  kin, which are not the same on every machine.
  The Sliding Puzzle (`SlidingPuzzle.cs`) is the first board puzzle:
  its `BuildInput` returns a `SlidingBoard`, an SRUI `Grid` bound to
  the puzzle's tiles, and no text box - Enter on the board is the
  status, Space slides, Shift with an arrow pushes the tile or hole under
  the cursor that way (the cursor goes with it), Ctrl with an arrow reads a row or column, F1
  lists them - and `Puzzle.TranscribesMoves` is false so its slides
  stay out of the output list. A widget's own sounds (the click as
  the cursor moves) go through `BuildInput`'s `play` callback. Boards
  are uniform over the solvable half by the parity rule in
  `IsSolvable`; the result line quotes a Manhattan-plus-conflicts
  lower bound, or on 3 by 3 the exact shortest from `EightPuzzle`.
  2048 (`TwentyFortyEight.cs`) is the second board: Shift with an
  arrow is the move ("up"), the new tiles come from one stream in
  order, and the board keeps one item per cell and value, since two
  cells sharing an item read as one.
  Pattern Tennis (`PatternTennis.cs`) plays the same library as
  sequences, with bounded families of its own (`PatternLibrary`)
  that go down and repeat, under a largest number; `Court` is the
  rally and works out what is in play from it, keeping only the
  forgotten set. A pattern is in play on a stretch at the end of the
  court - the whole of it, or its last three numbers or more - which
  is how a rally changes hands: one that had to fit the whole court
  could never get past the holder. A swerve or a jump (a number further
  on in a pattern in play, when another pattern has it too) leaves the
  ball loose: what has the newest number joins, narrowed to what
  agrees with the most numbers before it, and a loose ball's shot is
  free. A jump must be followed: the next shot carries on something
  that has it, not what it left, which the follow forgets; the
  computer jumps off a lone holder too (Steady to the easiest jump to
  follow, Mean to the hardest). Forgetting lasts the rally by default, and the forgotten
  patterns are a list after the box. `PatternTennisTuningTests` plays
  the real library and prints how crowded play is and how often
  rallies change hands.
  The three sounds are synthesized placeholders written by
  `sounds\make-sounds.py`.
- `Organizer` - notes and tasks ranked by what the
  user is thinking about. A system is one SQLite file (`Store.cs`),
  held in SQLite's exclusive locking mode while open so a second
  process is refused, and loaded whole; every change is written as it
  happens. The sort list (`Belt.cs`) takes concepts typed straight
  into it; ranking (`Ranking.cs`) is a weighted power mean of each
  concept's best match, by the model and by letter triples, fused by
  reciprocal rank, over agenda order. A keystroke's cost, so it is built
  for a hundred thousand items: `OrganizerScaleTests` times it there
  when `ORGANIZER_BENCH` names a size (run in Release), and
  `OrganizerRankerTests` holds it to a plain reference implementation. The Add box's language for
  dates, recurrence, reminders, and priorities is `Parser.cs`, with
  spelling tolerance in `Spelling.cs`; what an item reads back
  (`Reading.cs`) parses to what it is. Embeddings come from the
  shell's `IEmbeddingService` (`Core/Embeddings.cs`, `Shell.Embeddings`;
  `FakeEmbeddings` in tests). The design and its reasons are
  `docs\organizer.md`.
- `Settings` - indexed folders, the indexing log, audio,
  and the Notifications page (section 7).
- `Testing` - the test harness as a library, on SRUI's
  `Srui.Testing`: `ShellTestUi` (a `TestHost` over a headless shell),
  the fakes (`FakeDrive` among them), `TestPrograms`, `IndexSandbox`, the ephemeral signing
  key. `Tests` uses it, and so does a program in a repository of its
  own. See section 6.
- `Tests` - the whole suite, xUnit, headless.
- `docs` - `fixlist.md`, the working list of known defects.
- CalmComputers' private `projects\lightspeed\devlogs` (in the knowledge base,
  not this repository) - plaintext journal posts where plans live while
  they are still soft; `0 primer.txt` sets the conventions. Not a
  source of truth: they change freely and are never cited from docs,
  the fixlist, or code comments. Material that settles moves
  into docs or the code; a doc that needs a devlog to make sense is
  not finished.
- `build\Program.targets` - imported by every program that
  ships as an assembly: writes its manifest, has `Tools\Pack` pack and
  sign a Debug build into
  `artifacts\dev\<key>-<version>.lsi` (gitignored; the Debug
  shell installs from it, 4.14) and a publish into
  `artifacts\<key>-<version>.lsi`.
- `Tools\Pack` - the packer and signer: `keygen` makes the
  signing key, `pack` hashes a publish directory into a signed manifest
  and writes the `.lsi`. See 4.6.
- `templates\lightspeed-program` - the `dotnet new` template
  for a program. See section 2.

Programs are found by convention, not listed: `Lightspeed.csproj` packs
and publishes every `<Folder>\Lightspeed.<Folder>.csproj` that is not
Core, Files, Home, Settings, or Tests, and `Tests` references every
one of them. A new program needs no registration beyond its line in
`Lightspeed.slnx`.

# 2. Build, Test, Publish

- `dotnet build Lightspeed.slnx`
- `dotnet test Lightspeed.slnx` - the whole suite, headless, no window
  and no native binaries involved. Runs in a few seconds; there is
  no reason not to run it. `SRUI_RECORD=1 dotnet test` re-records
  every scenario file a run touches (see section 6).
- `dotnet publish Lightspeed` - self-contained, ReadyToRun, win-x64,
  never trimmed, single-file: the output is `Lightspeed.exe`, SRUI's
  four native DLLs, and ONNX Runtime's two (`onnxruntime.dll`, 17 MB,
  and its providers stub), nothing else. Needs no arguments; see the
  comment in `Lightspeed/Lightspeed.csproj` for why each property is
  set. It then
  publishes every `ProgramProject` listed there, each of which packs
  itself into `artifacts\` as a signed `.lsi`; `dotnet publish
  Wikipedia` packs one program alone. Packing needs the machine's
  signing key (`dotnet run --project Tools/Pack -- keygen`, once) and
  fails without it, because a shell would refuse the result anyway.
- `dotnet build` then `dotnet run --project Lightspeed` is the whole
  dev loop for an external program: building the shell builds the
  programs, a Debug build of a program packs itself into
  `artifacts\dev\`, and the Debug shell installs what is new there
  before it loads anything (4.14). `dotnet build Wikipedia` refreshes
  one program alone, and a running shell picks it up within a few
  seconds: updated at once, or when its last instance closes. A Debug
  build packs too, so it needs the signing key; without one the pack
  is a warning and the shell keeps what it had.
- A new program: `dotnet new install ./templates/lightspeed-program`
  once, then from the repository root `dotnet new lightspeed-program
  -n Timer --description "Countdowns and alarms"`, then one line in
  `Lightspeed.slnx`: `<Project Path="Timer/Lightspeed.Timer.csproj" />`.
  That is the whole registration; the next build carries it. The
  template gives an entry point, a definition with a settings document,
  and an instance; tests go in `Tests` against `TimerProgram.Create()`
  through `ShellTestUi`.
- A program in a repository of its own - the larger ones will be:
  `dotnet new lightspeed-program -n Timer --standalone` in the new
  repository's root. That makes `Timer\`, `Timer.Tests\`, `Timer.slnx`,
  a `Directory.Build.props`, a `CLAUDE.md`, and a `.gitignore`. The
  props file finds this checkout through the `LIGHTSPEED_ROOT`
  environment variable, read live on every build - a folder `lscs` beside it when that
  is unset, a plain error naming the variable when nothing is there -
  so both project files reach Core, the build targets, the packer, and
  the test harness through `LightspeedRoot`, and `dotnet build` there still lands in this
  repository's `artifacts\dev\` and `dotnet publish` in its `artifacts\`.
  Blindatro (`..\blindatro`) and Road
  (`..\road`, here until 20 September 2026)
  are the two so far; this suite does not compile them, so a change
  to what programs compile against is built and tested there too.
  Core stays a project reference rather than a package for the reason
  section 3 gives for SRUI: while the contract moves, a project
  reference fails the build at the right moment.

A Debug shell's window title says when it was built - "Lightspeed,
built 19 Sep 14:32" - and Settings' Programs page says the same of
each loaded program, which is where "is my program change live?" is
answered after `dotnet build Wikipedia` alone. Both are read at run
time from the assemblies' last-write times (`Core/BuildStamp.cs`):
the newest among the shell's own and the shared libraries, or among a
program's. Nothing is generated at build time, so a project with
nothing to compile stays up to date, and the time means the same on
both machines. This replaced a per-machine build counter on 19
September 2026.

Debug output is framework-dependent and light. `SelfContained` is gated
to Release because it applies to build as well as publish.

# 3. SRUI

Consumed as a `ProjectReference` to `..\srui`, not as a package, because
the two are co-developed and a project reference fails the build the
moment a change in SRUI breaks this one. `samples/HelloSrui` over there
is the package-consumption canary; Lightspeed does not need to be a
second one. Revisit when SRUI is published to nuget.org, or never, since
SRUI and Lightspeed are effectively coded in lockstep.

`Lightspeed/Lightspeed.csproj` copies four native DLLs out of
`..\srui\native\out`. Under a package reference those copies would be
unnecessary - the packages carry their own natives - so that item group
deletes on the day the reference changes.

# 4. Programs Become Assemblies

Built; 4.9 records the order it was built in.

## 4.1 The target

Home and Settings stay inside the executable. Explorer, Editor,
MediaPlayer, and Wikipedia are each an assembly installed into a folder
under the user's profile (4.13) and loaded at startup, so one
can be replaced without rebuilding the others. This is why Native AOT
was dropped: an AOT image has no JIT and cannot load a managed assembly
at run time.

The line is not "these two are special" but: **is this the shell's own
contract with the user, or a program that happens to ship with
Lightspeed?** Launching and switching (Home) and configuring (Settings)
are the first. Everything else is the second. The rule decides program
fifty without being re-argued.

Both internal programs are also the recovery position. **The shell must
start, reach Home, and be usable with an empty or damaged programs
folder**, and Settings must be able to say why a program is missing -
see 4.5. Home's search hub still reaches recent paths and the filesystem
in that state, so a user there can still find and open files.

## 4.2 What stays host-side

`Lightspeed.Core`, `Lightspeed.Files`, `Srui`, and `Srui.Audio` load
with the executable and are shared. A program assembly must never carry
a private copy of any of them: two copies of `Lightspeed.Core` means two
`ProgramDefinition` types, and the shell will not accept the one it did
not define. Mechanically, `Private=false` on the project references.

Programs may carry their own private dependencies. Nothing in
`Lightspeed.deps.json` describes them, so the loader resolves those
itself.

## 4.3 The contract

`[assembly: ProgramAssembly(typeof(SomeEntry))]` names an
`IProgramEntry`, so the loader reads one attribute rather than scanning
every type. The entry returns `IEnumerable<ProgramDefinition>` given a
`ProgramServices` carrying what the shell owns and keeps for the
process: `FileIndexService`, `IndexSubscriptions`, `IndexLog`, and
`SettingsService`. The entry type needs a parameterless constructor,
because the loader builds it.

The attribute also carries `ContractVersion`, defaulting to the constant
the assembly compiled against - the answer that stays correct without
being maintained. The other half is manual and easy to forget:
**removing or changing anything a program compiles against - in Core,
Files, or SRUI - bumps `CurrentContractVersion` in the same commit.**
The stamp only protects when it moves; a removal shipped without a bump
turns up later as a `MissingMethodException` blamed on whichever app
the stale code ran under.

Home and Settings go through the same interface. One path, or the path
only external programs take will rot.

The services object carries what the shell owns and any program may ask
for. A dependency one program owns - Wikipedia's `IWikiApi`, and
whatever the next program invents - stays in that program's own factory
and never appears here; a shell-wide type with a slot per program is the
shape to avoid. Tests reach factories directly rather than through
discovery, which is also why the loader has a test of its own (4.8):
it keeps a program's tests independent of whether that program is
currently internal or external, so converting one churns no tests.

Programs are all first-party, so `Lightspeed.Core` does not need a
carefully evolved binary contract - everything is rebuilt together when
it changes. It does need a cheap version stamp checked at load, because
the whole point of the feature is that a user can end up with one stale
assembly beside five current ones.

## 4.4 Declared settings

Settings is a unified, searchable screen over every installed program's
configuration, including programs that are not running. A program
declares its settings as a list of descriptors - name, description,
keywords, and a typed getter and setter pair - not as a schema:

    new SettingDescriptor.Int("Buffer size", "Frames per audio callback.",
        get: () => s.PeriodFrames, set: v => s.PeriodFrames = v,
        min: 64, max: 4096)

Descriptors keep the typed settings class and its source-generated JSON
context intact, and require no reflection, which a schema-driven UI
editing fields by name would. Reading and writing user data stays
reflection-free: no `GetType()` on a settings document, no serializer
that discovers properties at run time. Discovery is the one place
reflection is correct - the loader reads an assembly attribute and
constructs one entry type per assembly - and it is bounded to that,
touching no user data.

The declaration hangs off the definition, not the instance -
`Capability.DeclaresSettings(Func<Shell, IReadOnlyList<SettingDescriptor>>)`,
so the program pulls its own typed document and returns descriptors
bound to it with no UI and no running instance. The factory takes the
shell rather than just the settings service because applying a setting
may reach shell state - the buffer-size setter resizes the shared
device through the host.

The kinds are a closed set, switched over exhaustively by the renderer:
`Toggle` (flips in place, no dialog), `Choice` (options produced at
editor open, so labels may depend on live state the listing must not
touch), `WholeNumber` (a slider), `Text`, `Path` (one folder, typed or
browsed into through the folder picker), and `PathList` - the shape of
settings that are memberships with consequences rather than values,
which is what the indexed-folder list is; its add and remove return
outcomes to speak, and an optional poll runs while its editor is open.
Setters return an announcement beyond the widget's echo, or null.
Search matches name, keywords, and description, name outranking the
hidden fields. Value-bearing kinds render their current value in the
line, read live. Pages that are not settings (the indexing log) ride
along as plain items the renderer adds locally.

Keybindings stay out. The palette's bind dialog is contextual and better
than a list; Settings may display bindings but does not own them.

## 4.5 Nothing may take the shell down

Today `Core/Shell.cs` throws `ArgumentException` from its constructor on
a duplicate or reserved settings key. That is right for compiled-in
programs and wrong for loaded ones: a stale assembly would kill the
window before it drew. Every per-program failure - a bad version stamp,
a settings-key collision, a factory that throws, an assembly that will
not load - becomes a refusal of that one program, announced, with the
shell carrying on. This is the rule the router already states: a bad
handler must never take the shell down.

The same holds once a program is running. SRUI's `MultiAppHost.AppFailed`
hands the shell any exception a hosted app's code throws while input,
a key, a message or a tick is delivered to it; `Shell.OnAppFailed`
closes that instance - its state is suspect - and opens a message box
on the app the user lands on, "Explorer closed: MissingMethodException:
...", to be read rather than heard once. Home is the root and is not
closed; its box says "failed" instead. A stale assembly that passed the
contract stamp and still calls something that is gone ends up here, not
in the Windows event log.

An announcement is heard once. The refusals also need somewhere to be
read later, so a startup that refused anything opens a dialog listing
what did not load and why - an info box to begin with, growing the
actions a refused program needs (uninstall, roll back to the previous
version) as the installer arrives. That is the second reason Settings is
internal: its Programs section is where the same list is read on demand
rather than at launch.

The dialog lands with the loader at step 7, which is the first thing
that can refuse a program. Until then the machinery underneath it is
built and in use: `Shell.Announce` holds anything raised before an app
exists to speak it, and `SettingsService` replays warnings raised before
anyone subscribed, so a corrupt document at launch is heard rather than
lost. A failed spawn already unregisters, announces, and returns null
rather than unwinding through the input path.

## 4.6 Packaging and installation

A program is distributed as an `.lsi` file: a zip with a JSON manifest
at the root, carrying a stable key, a version, a description, the
dependency list, and any assets. Zip because `System.IO.Compression` is
in the BCL and nupkg, vsix, crx, and jar are all this; there is no
container worth inventing.

Three places metadata lives, and they do not overlap:

- **The assembly attribute** stamps what the code needs to run -
  contract version, entry type. Inseparable from the code, and read
  without committing to a load via `MetadataLoadContext`, which opens an
  assembly for inspection only and never executes it.
- **The package manifest** stamps what the installer needs to install.
  Read without extracting or loading anything.
- **The installed layout**, which is the installed-state record: the
  manifest, extracted beside the assembly, is what the shell reads at
  startup (`ProgramPackage.Scan`). There is no second file to keep in
  step with the tree, and the `.lsi` is never opened at launch.

The manifest is written by the packer, not by hand (`Tools\Pack`,
driven by `build/Program.targets` from `ProgramKey`, `Version`,
`ProgramDisplayName`, and `Description` in the program's project
file). The contract stamp is checked by loading the assembly into its
collectible context and reading the attribute - a refusal resolves
nothing of the program's - rather than by `MetadataLoadContext`, which
would earn its place only in an installer inspecting a package before
extracting it.

**Packages are signed, and a shell loads CalmComputers' ones without
asking.** The claim is origin, not safety: a program got in because it
was packed with one of the keys in `PackageTrust.CalmComputersKeys`,
or because the user said so (below). What
is signed is the manifest's exact bytes, and the manifest carries a
table of every file with its SHA-256, so the signature covers the code
and not the description of it (`Core/PackageSigning.cs`,
`Core/ProgramPackage.cs`). The check is the same at both ends and
every failure is a refusal that names its reason: a trusted key's
signature over the manifest; every entry in the table (an unlisted DLL
is what the resolver would load); every listed file present and
matching; safe relative paths. The manifest and signature are read
whole before the signature is checked, so each has a cap (8 MB, 4 KB)
whatever the zip claims. At install, files are hashed as they
are extracted, and stopped at the size the table signs, so a mismatch
lands nothing and a swapped-in giant does not fill the disk first. At
load, `Scan` verifies the installed folder the same way, and also
that it sits under its manifest's key and version, since the loader
reads both from the folder names, which makes a damaged or tampered
install a named refusal rather than a crash; against an attacker who
can already write to the user's profile it is defence in depth, not a
boundary - that attacker can replace the shell. There is no unsigned
root: a Debug build is a signed package like any other (4.14).

ECDSA over P-256 with SHA-256, in the BCL. The algorithm is not where
the security is; the key is. Each signing machine's private key is
created by `Pack keygen` in Windows key storage, non-exportable: the
material never leaves the OS, and signing asks the OS. Two machines
are two keys in the trusted list; rotation is adding one and shipping
a shell, revocation the reverse. The signature names its algorithm
and key id, so a hardware-backed key can join the list without the
format changing. Tests sign with an ephemeral key and trust only that,
so the suite never touches a real one. What the layout already gave
us and signing relies on: a signed-but-old version cannot be
reinstalled over a newer one, because the highest version loads; and
an install lands where the signed manifest says, so a package cannot
be relocated under another key.

**Anyone else's package installs on the user's word, scoped.** Not
blocked: a user, or a developer testing their own build, may need to,
and an installer that forbids it outright is the thing we would be
working around. A signature carries its public key (`PublicKey`
beside `KeyId`), so a package from a key the shell has never seen can
still be shown intact, and one that is present and does not verify
is a refusal no approval can wave through - that is damage or
tampering. What can be approved (`PackageTrust.Origin`,
`OriginKind`): a key not trusted for this program, or no signature at
all. The install dialog then opens on a warning line, worst case
first ("signed by a different key from the one you trusted for Wick"
is what a hijacked update looks like), then what the program could
do; the publisher is quoted as a claim ("Says it is by"); Enter is
Cancel, and installing is the "Install anyway" button. The word is
recorded in the shell's `trust` document (`TrustApprovals`), saved at
once rather than at the next flush, and is scoped so it cannot grow:
a key is trusted for the programs it was approved for and signs their
updates silently, but the same key on another program asks again, and
approving a new key for a program moves the pin rather than sharing
it. An unsigned package has no author to carry trust, so what is
approved is its manifest's SHA-256 - those bytes, through the file
table every file - and each new version asks again. Approvals are
checked at every load like signatures are, so Settings' Trusted keys
page, which lists them and removes one, takes effect at the next
start. The server's installs never ask: a download that needs the
user's word is refused, since the server only publishes ours.
`Tests/PackageTrustTests.cs` covers the model, `ProgramInstallDialogTests`
the warning, `TrustedKeysPageTests` the page.

Installation extracts to
`%USERPROFILE%\.lightspeed\programs\<key>\<version>\` (4.13). The version in
the path is load-bearing, not tidiness, for two reasons. **A loaded
assembly's file is locked on Windows and cannot be overwritten**, so an
in-place updater would be fighting the lock. And **the runtime caches a
loaded image by its path for as long as any context holds it**
(CoreCLR's `PEImage` table): a second `LoadFromAssemblyPath` of a path
the old generation still occupies returns the old bytes, whatever is
on disk by then - renaming the old file aside does not help, because
the cache is keyed by the path string, not the file. So **no two
installs ever share a path.** The first install of a version is the
bare directory; the same version installed again with other bits - a
dev build without a bump - lands as the next generation,
`<key>\<version>-2\`, `-3`, and so on, and a generation number is
never reused even after the directory it named has been swept. With
the same bits (the signed file table is compared) nothing lands, and
the existing directory is the answer. The highest install that loads
is the one the shell runs (`System.Version` order, then generation;
prerelease tags are not a need yet) - a refused update falls back to
the install below it, with the refusal still reported, which is the
rollback. `ProgramPackage.Install` extracts into a staging directory
and moves it into place, so a half-extracted install is never what the
next launch finds, and it never writes into a directory that exists.
After loading, the entry point sweeps the user's root: the loaded
install, its rollback, and anything newer stay (a newer version that
refused is waiting for a shell that can load it, not stale); older
versions and older generations go. Another process may still hold a
file in one - a DAW holds the plugin CalmSynth carries - and Windows
deletes a folder file by file, so a plain delete would take the
manifest and leave a damaged install for every later scan. A version
is therefore moved whole into `<key>\.swept\` (allowed while a file in
it is loaded), out of every scan, and deleted from there; what is still
held waits there for the next sweep.

Installing is the shell's own contract with the user, so a package is
not routed to a program: `Shell.OpenPath` hands an `.lsi` activated
anywhere - Explorer, Home's search - to `Shell.PackageOpened`, which
the entry point wires to `ProgramInstallDialog` on the app the user is
in; Settings' "Install a program" reaches the same dialog through the
file-open dialog. The dialog is an info box with a choice, no title -
the list is the explanation: one fact per line (name and version,
description, publisher from `ProgramPublisher`, key, file count and
uncompressed size, and whether it replaces a running version), then
Install and Cancel. Install
extracts and hands the key to the reloader, and the outcome is spoken -
updated and running, installed, deferred until the program is
closed, or why it did not load. A package that fails verification
gets no dialog; the refusal is announced with its reason.

Packages also come from the server. rmichie.com (its own repository,
CalmComputers' private `website`) publishes programs behind an API
keyed by the user's account (`Authorization: Bearer CCI-...`):
`/api/v1/programs` lists every published program with its latest
version, size, SHA-256, and download URL, and its `/download` route
serves the file. Lightspeed itself is not offered from inside
Lightspeed (Rory's call, 9 October 2026): the shell is got from the
site, by a person, and the server code is not public.
`Core/ProgramFeed.cs` is the client: `ServerSettings` (the shell's
`server` document - the address, defaulting to the site, and the
key), `IProgramFeed` (what tests fake), and `ProgramFeedClient`,
which reads the document on every call, sends the key only to the
configured host and only over https (plain http is refused except on
loopback, for a server under test), streams a download through a `.part` file, and
checks it against the listing's hash before it lands. Every failure
is a `ProgramFeedException` in the words the user hears - no key, a
refused key, an unreachable host, a checksum that did not match.
`Core/ProgramInstaller.cs` does the installing, from wherever it was
asked: one per process on `ProgramServices.Installer`, one download
at a time, "Downloading 3.8 MB..." then the outcome through
`Shell.Announce`, so it is heard wherever the user is when it lands.
It runs the same `ProgramInstallDialog.Install` a file takes, so the
outcome is spoken in the same words, and never says the program's
name - the line the user chose already did. The downloaded package is
deleted once installed.
Completions are moved onto the app thread by `Pump`, which Settings
ticks. Two things ask it. Settings' "Get programs"
(`Settings/ProgramFeedPage.cs`) says "Loading", fetches the listing,
then opens one line per program with its standing against what is
installed - not installed, installed, an update from the running
version, or older than it; Install is the primary. And `ProgramFeedSearchProvider`,
which Settings contributes to Home's search: what the server publishes
that the user does not have ("Wick 1.2.3, not installed", "Wick 1.2.3,
update from 1.0.0"), fetched once and filtered per keystroke, silent
without a key, a failed fetch said once and retried quietly. Enter on
one is `SearchAction.Install`, which Home hands to
`Shell.InstallRequested` - wired by the entry point like
`PackageOpened` - so the install happens without leaving Home. The
key and the address are the "API key" and "Server" descriptors on the
Settings screen.

Loading is `ProgramLoader`: one collectible `AssemblyLoadContext` per
program, whose resolver sends every shared name - `Lightspeed.Core`,
`Lightspeed.Files`, `Srui`, `Srui.Audio`, and anything already in the
default context - back to the default context whatever the program's
folder holds, and resolves the rest from that folder through its
`.deps.json`. Roots are scanned in precedence order and the first to
claim a key wins; the shell has one, the user's. Refusals go
to `ProgramReport`, which the launch dialog reads once and Settings'
Programs page reads on demand. Program assemblies ship as plain IL
and are JIT-compiled: the runtime ignores ReadyToRun code in a
collectible context (`readytoruninfo.cpp`, "Ready to Run disabled -
collectible module"), so `PublishReadyToRun` on a program would add
bytes to the package and change nothing. Only the shell is
ReadyToRun. What stands in for it is `Core/ProgramWarmup.cs`: a
method is compiled on the thread that first calls it, which for
anything a key reaches is the app thread every program shares, so
the first open of a large screen stalled the whole shell. The loader
starts a below-normal thread per accepted program, at launch and on
a reload alike, that compiles its methods ahead of time
(`RuntimeHelpers.PrepareMethod`) - the program's own assembly only,
not its private dependencies; open generics wait for their first
call; and a type with a static constructor of its own has only its
instance methods prepared, since preparing the rest could run that
constructor early. `LoadedProgram.Unload` ends the pass and joins
its thread, which holds the assembly. Name and settings-key collisions are
refusals here, built-ins first, so the `Shell` constructor's throw
stays a backstop for programmer error.

The stable key is also the identity fixlist item 5 wants. Binding
owners, learned keys, routing overrides, and Go Here all persist the
display name today, so a rename orphans user state; once programs
arrive with a key, that is what they key on, and display names become
free to change.

Every program is loaded at launch, because settings descriptors need
live delegates and the router needs capabilities before it can answer.
If fifty programs ever make startup sag, the escape hatch is that
capabilities are static data and could be cached in the installed-state
record with the assembly loaded lazily - so do not design that record in
a way that forecloses it. Do not build it before measuring.

## 4.7 Reload

The goal: a program is updated, and the next time it is opened it is
the new version, with the shell never having closed. Reaching it has
two halves, and only one of them is hard in the way it first appears.

**Teardown is the half that matters.** Closing the instance,
unsubscribing every event, evicting its settings document, releasing its
audio objects, dropping its definition. It is entirely within our
control, it must be exact, and it is worth doing regardless of reload
because it is also what makes an ordinary program close clean.

**Unloading the assembly is best-effort.** `AssemblyLoadContext.Unload`
is a request, not a command: the context dies only when every reference
into it is gone, and when one is missed there is no exception, only a
leak found with a memory dump. Treat collection as an optimisation and
never assert on it. A leaked generation is a few megabytes of metadata,
which nobody notices. The hazard people fear here is memory, and memory
is the part that does not matter - what matters is two live versions of
a program running at once, and that is prevented by the teardown, not by
the unload.

**The factory holds nothing; the instance holds whatever it likes.** An
instance is created, lives, and dies, and everything it referenced is
garbage the moment it is torn down - so it may reference the shell and
its services directly, and should, rather than reaching through handles
and identifiers to satisfy a constraint that does not apply to it. The
factory is what the shell holds for the process's whole life, so it is
the factory whose references pin an assembly.

That is not an argument for splitting `ProgramDefinition` into data plus
a delegate source. A shell able to spawn any program at any moment must
hold something that can produce its `Build`, and that something lives in
the assembly, so the assembly is pinned during normal operation either
way; what unpins it is dropping the registration, which teardown does
already. The split's real payoff is listing a program without loading
it, which is the lazy-loading escape hatch in 4.6 - deferred until
startup is measured, and not to be foreclosed.

The rule, stated in the direction that matters: **a program never
pushes anything of its own into the shell.** What pins an assembly is a
reference from outside it to inside it. A factory or an instance holding
the shell is inside → outside and pins nothing; the shell holding a
program's delegate is the hazard, and the only such reference allowed
is the registration itself, which teardown drops.
`host.AppsChanged += handler` reads in the source as program → shell
and is shell → program at run time; that is the shape to avoid. Pulling
is free; pushing is the sin. It cannot be enforced by the type system,
so it is stated here and backed three ways.

Core's program-facing surface has no public events. Shell-owned state
that programs watch is exposed as a version counter
(`MultiAppHost.AppsVersion`) or a drain queue
(`FileIndexService.DrainAnnouncements`), never as a snapshot to diff - a
counter sees two changes that cancel within one poll, a diff does not -
and an instance reads it from its own `App.StartTicker`, which is
app-owned and dies with the app. Home's task list is the example.

Every delegate the shell holds for a program takes the shell as a
parameter instead of capturing it: `ContributesSearch`,
`DeclaresSettings`, and `Ticks`, whose `Action<Shell>` the shell calls
once per host iteration whether or not an instance is running - a
program's background work, a timer firing with no window open. It is
program-level; an instance wanting a pulse starts its own ticker. A tick
that throws is announced and never called again for that program. The
call is every iteration, so throttling is the program's own.

`Tests/TeardownTests.cs` asserts the rule: after an instance closes, a
weak reference to its `SruiApp` is dead under a full collection. That is
object reachability, which is deterministic, not `AssemblyLoadContext`
collection, which is not. Its negative control proves the probe catches
a leaked host subscription. One consequence it found: a pool thread can
keep its last work item referenced until it runs the next one, so a
worker an instance starts must capture as little as it can -
`SearchSession.StartStream` takes the channel writer, not the session,
because the session reaches the app through `Warning`.

Subscriptions within an instance's own object graph - widget events, a
session it created, its own `context.Hosted.Closed` and `.Activated` -
are unrestricted; they die with it. `Closed` is where close-time work
goes: Home disposes its search session, MediaPlayer saves its position.

Audio is not the special case it looks like, and it is already built.
`Core/AudioService.cs` owns the shared device, one bus per program, and
the live channels; a program opens sound through
`ProgramContext.OpenAudioChannel` and constructs nothing from
`Srui.Audio` itself. Native callbacks therefore run against shell code,
never against an assembly being torn down, and an instance of the new
generation re-acquires its program's bus rather than rebuilding it.
The shell reclaims that bus, and any channel an instance forgot to
dispose, when the program's last instance closes - after that
instance's own close handlers, which still need the channel alive to
read a playback position out of it. `SoundEffect` is a pure data record hierarchy with no
delegates, so an FX chain crosses the boundary as data; this was wanted
independently, because FX chains are not going to stay
MediaPlayer-exclusive. The one rule that keeps it true: nothing in
`IAudioService` takes a delegate, and nothing added to it may, or
program code is back on the audio thread. The service also answers the
duration probe (`ProbeDurationMs`), so a program building a timeline
never calls a decoder itself. A channel also carries pitch,
looping, a length, a playing flag, and a preload option (decoded whole
for earcons that must start on the instant); it also loads samples a
program made itself (`LoadSamples`, a synthesised tone, a graph played
as sound), which cross as an array and are copied, so they are data
too, as is audio arriving live (`LoadFeed`: the program writes sample
arrays into a ring the shell owns, from a thread of its own - Treblo's
streamed generations); and the service fires
fire-and-forget one-shots on a program's bus
(`ProgramContext.PlayOneShot`) - a game's whole audio vocabulary, still
as plain values. Positioned sound is a scene
(`ProgramContext.OpenAudioScene`, `IAudioScene`), one per instance: a
listener, sources placed around it (`IAudioSource`, one spatialization
each however many sounds it makes, HRTF where there is any), and
unplaced channels and one-shots, all through one bus whose `Volume`
silences the lot - a game that stops in the background sets it to 0.
The device has one listener and every scene its own, so the device's
stays at the origin and the service places each source relative to
its scene's (`AudioService.ListenerRelative`); two scenes never move
each other's ears. Endless (`..\endless`)
was the first user, and has since left for SRUI's own audio: a wall
between a sound and the listener is a filter on one source's bus,
which a scene has no way to say. It takes the host's shared
`SoundManager` (`context.App.Audio`) and builds its own bus and
entities on it. That is allowed, and has two rules: the device's
listener stays at the origin facing +Y, where this service keeps it,
and the program disposes everything it made when its instance closes,
sounds before buses, because `ReleaseOwner` knows of none of it. It
still hands the shell no delegate: sounds, groups and effects are
SRUI's types, and an effect chain is data. Custom effects are not a good
idea in managed code anyway - the GC and the absence of realtime
guarantees, not raw speed - so this is a footgun we are unlikely to hit
by accident.

Reload is `ProgramLoader.Reload(key)`, reached from the install flow
and from a deferred update when a program's last instance closes
(`Shell.LastInstanceClosed`). **An update never closes an instance.**
A program with an instance open is left alone and the update applies
when its last instance closes - the shape every mainstream updater
has settled on, and the one a user expects: they close the program,
and the next open is the new version. Closing instances and reopening
them on the new assembly is not the plan: to be honest it needs every
program to serialise its whole instance state into a string, and
without that an instance comes back visibly not where the user left
it, with a switch announced that they did not make. Deferring costs a
program nothing. With no instance open the order is what keeps the
shell safe: the new version is loaded first, so a refusal changes
nothing and the old stays; only then is the old generation
unregistered and unloaded and the new one registered
(`Shell.Register`).

Program state - positions keyed by playlist id, last folders - lives
in the program's settings document, which is flushed and evicted on
the way out and loaded by the new generation from disk: JSON, so a
different assembly reads it.

The rule this rests on, and the one that makes it hold for programs not
yet written: **a program-defined type never leaves the instance that
made it.** What goes to the shell, to another program, or to disk is a
string or a Core type, and the compiler enforces it where it can -
`Shell.Spawn`'s argument, `SearchAction.Spawn.Argument`, and
`ProgramContext.Argument` are all `string?`, so a search provider
cannot hand its own record to a spawn. The corollary runs the other
way: **what an instance derives from the registry is re-derived when
the registry changes.** Home rebuilds its search session and Settings
its screen when `Shell.DefinitionsVersion` moves, because a provider
or a descriptor from a reloaded program's old assembly must not
outlive it; a new program enumerating capabilities of its own
invention does the same.

## 4.8 Dropping a program

`Shell.Unregister(definition)` is the shell's half of teardown: it
closes the program's instances (no close guard - this is teardown, not
a user's close), removes the definition from the registry the router
shares, drops its Go Here and its tick, reclaims its audio, and evicts
its settings document. `SettingsService.Evict` matters because `Entry`
holds the live document object and its `JsonTypeInfo`, the shell's two
references into a program's static source-generated context; eviction
flushes first, so nothing the program set is lost. `LoadedProgram.Unload`
then requests the context's collection, which is never asserted on.

`Shell.DefinitionsVersion` advances on every registry change, and
Home's programs list polls it on its pulse - a list still naming a
dropped program would keep its definition, and so its assembly, alive.

`Tests/ProgramLoaderTests.cs` drives the real discovery path against a
temp layout - Wikipedia copied from the test run's own output for the
happy path, and assemblies emitted at test time with
`PersistedAssemblyBuilder` for the refusals (stale stamp, no stamp, no
parameterless constructor, throwing entry, empty entry, not an
assembly). Its last test is the definition-level counterpart of
`TeardownTests`: spawn, unregister, unload, and a weak reference to the
definition is dead. `Tests` keeps its direct project references, as
4.3 says; the loader test copies from them.

## 4.9 Order

1. Done. Move the audio settings document into `Lightspeed.Core` (4.7).
2. Done. Per-program failure containment (4.5), while everything is
   still compiled in and the behaviour is easy to test.
3. Done. The services object and the entry-point interface (4.3) -
   every program moved onto it, not just Home and Settings, so step 9
   is purely moving assemblies.
4. Done. Settings descriptors and the unified screen (4.4), still with
   everything compiled in.
5. Done. The shell-owned audio service (4.7), which MediaPlayer moves
   onto.
6. Done. Exact teardown (4.7): the push-nothing rule, an event-free
   Core surface, the program-level tick, and the reachability test.
7. Done. The loader, the version stamp, the installed layout, the
   refusal dialog and Programs page, and `Shell.Unregister` with
   settings eviction and the definition-level reachability test (4.8).
   Wikipedia is the first external program.
8. Done. The `.lsi` format, packing on publish, installing through
   Settings, fallback to the previous version, and the sweep (4.6).
9. Done. MediaPlayer, Editor, and Explorer converted; the executable
   carries Home and Settings only.
10. Done. Reload (4.7): an install applies at once when the program
    has no instance open, or when its last instance closes;
    `Tests/ReloadTests.cs` covers both on the real Wikipedia and
    Editor assemblies.

There is no external user yet, so the installer and the update flow can
stay crude for a long while; the mechanism is what is being built, not
the polish.

## 4.10 System-wide bindings

A global command's binding can also be registered with the operating
system, so it fires from any program - the launcher shape. SRUI's
`ISystemHotkeys` (`MultiAppHost.SystemHotkeys`, null headless) is the
registrar; `Shell.Hotkeys` is where the shell reaches it, and where
`ShellTestUi` puts `FakeSystemHotkeys`.

**It is a per-binding property, never a scope promotion.** A registered
combo is exclusive across the session: no other program sees it while
Lightspeed holds it. Today's Global bindings were chosen for "anywhere
inside the window" - Play/Pause is Ctrl+P - and promoting them
wholesale would stop Ctrl+P printing in every other program. So a
command's `Bindings` carry a `SystemBindings` subset, the bind dialog
offers a "System-wide" check on global commands, the `bindings`
document stores the subset beside the combo list, and a code default
(`Command.SystemBinding`) ships only where it is obviously right, from
the Win+Alt range the OS leaves almost empty: Home's Quick Search on
Win+Alt+Space (Ctrl+Shift+F in the window). A system combo is an
ordinary binding too; `KeyCombo` carries the Windows key for it.

**Registered while something can answer.** The shell keeps the OS
table in step with the live sources - every Go Here, and the app
commands of every running instance - once per host iteration, off a
version sum, so a program with no instance open holds nothing from
other programs. A combo the OS refuses (another program has it) is
announced once, kept in `Shell.RefusedHotkeys`, and retried quietly at
every later sync.

**A press is the combo, dispatched as the window would have.** The OS
consumed the keystroke, so `Shell.HotkeyPressed` feeds the combo
through `MultiAppHost.HandleInput` as a `RawKey`, and the ordinary
chain - the active app, other apps' globals, Go Here - decides what
runs. **The window comes forward only when the dispatch tried to
switch tasks.** Not declared per command but observed: every shell
path that means "go there" - Go Here, a spawn's activation, a
task-list pick, Quick Search - goes through `Shell.Activate`, which
marks the attempt before any equality guard, so Quick Search from a
browser raises the window even when Home is already the active app,
while Play/Pause leaves the user in the program they were in. Home's
Bring Lightspeed Forward is the one command that asks for the window
and no task: it calls `Shell.ComeForward`, which marks the attempt and
switches nothing, so the user lands in the task they left. It ships
unbound.
`Shell.WindowRaised` counts the raises for tests; `Tests/SystemHotkeyTests.cs`
covers the table, the dispatch, the raise, the dialog, and
persistence.

## 4.11 Not the plan

Out-of-process programs over IPC were considered and set aside. SRUI is
a retained tree with one host, one focus, and one speech stream, so an
out-of-process program cannot own widgets; the honest versions are
either a remote widget protocol, which is dangerous because it invites
desync and disqualified because it puts a round-trip in front of every
arrow key when speech latency is the product, or separate windows, which
give up the unified palette and task switching that are most of what the
shell is.

WASM was considered on the same ground. Its boundary is in-process and
cheap enough that a remote widget protocol would actually be viable on
latency, unlike naive IPC - but it would mean every program written
against a foreign ABI instead of against SRUI, which buys sandboxing of
untrusted code when every program is first-party.

Where another language earns its place, the shape is a first-party C#
program with a worker subprocess behind it. That needs no contract and
can be added to any one program at any time.

## 4.12 Open claims

A running instance of a multi-instance program can take an opening
instead of a new instance being made: a player in a receiving mode
appends the file, a knowledge base ingests it. The whole shell-side
contract is one slot, `ProgramContext.OpenClaim`, a delegate from the
argument string to bool, null by default - the same shape as
`CloseGuard`. `Shell.Spawn` with a non-null argument asks the
program's running instances most recently active first, and the first
to return true is returned unactivated; every decline, or no claim
set, spawns as before. A spawn with no argument never asks: launching
a program by name means a new instance.

**The taker stays in the background.** The user is feeding it from
wherever they are, so the shell announces where the argument went,
"Sent to" followed by the taker's task name, on the active app, and
the instance's own speech follows the ordinary background rule. A
program that wants to come forward calls `Shell.Activate` itself, and
then "Sent to" is not said, since its arrival names it: the Organizer
does this for a system it already has open.

The shell never learns what a program's modes are; the mode
vocabulary, its palette commands, and the task-name suffix that
shows the current mode are the program's own. Media Player's version
is `OpeningMode` (ignore, add, add and play, replace) - four palette
commands under Opened Files, one per mode, so each is bindable, and a
default for new players among its declared settings (4.4). The "Sent
to" line has a switch of its own, `SpeechSettings.AnnounceSentTo`,
for a user who knows which player is receiving. Single-instance plus
mailbox is a claim that always takes and activates; it stays a
separate flag until a third user of the mechanism argues for folding
it in. `Tests/ShellTests.cs` covers the claim; `Tests/MediaPlayerTests.cs`
covers the modes.

## 4.13 The profile

Everything Lightspeed keeps for a user is in one folder, `.lightspeed`
in the home directory, with a folder inside it per kind of thing
(`Core/Profile.cs`, which is the whole layout - nothing else builds
one of these paths):

- `settings\` - the settings documents, one JSON file each, and their
  `.corrupt` sidecars.
- `data\<settings key>\` - a program's own files:
  `ProgramContext.DataDirectory`. Road's presets are
  `data\road\presets`.
- `programs\` - the installed layout (4.6). `downloads\` - packages
  on their way in.
- `cache\drives\` - the remote-drive cache (5.4). Safe to delete.
- `rclone\` - the binary, its encrypted config, and the config's
  password (5.7).
- `models\` - embedding models, a folder each, fetched on first use.
  Safe to delete.
- `logs\` - `index.log` and `crash.txt`.

One place to back up, to copy to the other machine, or to look in.
Until 19 September 2026 this was two folders, `%APPDATA%\Lightspeed`
and `%LOCALAPPDATA%\Lightspeed`, split by a roaming distinction that
only matters on a domain - and not split consistently, with the cache
in the roaming half. `Profile.MigrateFrom` moves their contents in at
startup, before anything reads a setting. Every move is "only if the
destination is not there": nothing in the profile is overwritten, a
loser stays where it was, a second run is a few existence checks, and
an emptied old folder is removed. A failure is a line in the indexing
log. `SettingsStore` takes the data folder as a second argument that
defaults to the settings folder, so a test's one temp directory is
still its whole store. The home folder's `.lightspeed\config.toml`,
where there is one, is the scrapped Rust version's and nothing reads
it.

## 4.14 Installing from a folder

A folder whose packages install by themselves (`Core/ProgramWatch.cs`).
It replaced `programs-dev\`, an unsigned copy of each Debug build that
a Debug shell loaded ahead of the user's programs, on 22 October 2026:
that folder was one path per program, so a running shell held its
files and the next build could not write them, and it was the one way
in that no signature covered. Installs never collide with a running
shell, because no two share a path (4.6).

Two kinds of folder are watched. A Debug shell watches the
repository's `artifacts\dev\`, stamped into it by the project file
(`DevPackages`), where every Debug build of a program packs and signs
itself (`build\Program.targets`, only when something in the output is
newer than the package). Any shell also watches the "Install programs
from" setting (`ServerSettings.InstallFolder`), blank by default and
with no default in Release: someone else's shell has no checkout.
That is the case of a developer working on one program under an
installed shell, with `dotnet publish` - or a Debug build pointed at
`artifacts\dev\` - as the whole update.

What lands is what needs nobody's word: CalmComputers' keys, or a key
the user already trusted for that program (4.6), which is also why a
key approved for one program cannot bring a new one in by this route.
The installer decides what is new, as it does for every install:
another version or other bits land, the same bits do nothing. Per
key, only the highest version in a look is considered. Everything
else - an unknown key, an unsigned package, a damaged one - is
ignored without a sound, because anyone who can write to the folder
could fill it with packages to be warned about; the reason is a line
in the indexing log ("Program folder: x.lsi ignored: ..."), read on
demand.

At startup, `InstallWaiting` runs before the loader, silently, so a
launch runs what the build just made and anything that refuses is in
the launch dialog. After that the shell looks every two seconds on a
worker (Settings ticks it, as it does the server installer): a
package installs once its size and time held for two looks running -
the packer's own lands by a rename, but a copy does not - and the
reload happens on the app thread, announced with the program's name,
since nothing the user is looking at asked for it: "Updated Wick",
"Installed Wick", "Wick will update when it is closed", "Wick did not
load: ...". The same bits again reload to up to date and say nothing.
While running, a version older than the running one is skipped and
logged; at startup nothing is skipped, since the loader already runs
the highest that loads. The package file stays where it is: it is the
build's output. The installer restores each file's write time from
the package, so the Programs page's "built" is the build's time, not
the install's.

Dev builds land in the user's real profile, which a Release shell
shares, and the newest generation of a version is the one that runs:
so a Release shell runs the latest dev build of a program too.
Publishing again lands as a still newer generation.
`Tests/ProgramWatchTests.cs` covers it.

# 5. Drives

Every place a user path becomes a listing or bytes goes through one
interface, so that a remote store - an FTP server, a cloud account,
anything rclone speaks to - appears in the drive list beside `C:` and
behaves like a drive everywhere in the suite. Local is the first
implementation and the proof that the interface costs nothing; rclone
is the second and the only remote one planned, because it covers every
provider at once and a spike on FluentFTP or SSH.NET would be replaced
by it anyway.

Designed and built 18 September 2026: `Core/Drives.cs` (the types,
the registry, the path helpers, the blocking gate, `LocalDrive`),
`Core/DriveTransfers.cs` (the transfers and the cache),
`Core/DriveSettings.cs`; the index lists remotes through it;
`DirectoryPane`, the file dialogs, the drive picker, the editor, and
`Shell.OpenPath` are converted; Settings has the cache size. The
same day: `Core/Rclone.cs` (the host and the drive, 5.7) and
`Files/DriveDialogs.cs` (add, edit, remove, 5.6). On 19 September
Media Player followed: a remote entry's duration is not probed (that
needs the bytes) and stays unknown until the track loads, when the
channel's length fills it in; `LoadOrSeek` materializes before
loading, inline within the budget, and a landing that comes late
plays if its caller would have (`_playOnLand`) and is dropped if the
user has moved on (`_loadGeneration`); the next track is prefetched
into the cache while one plays (`DriveTransfers.Prefetch`, no wait,
no dialog); a remote folder is walked through the drive's listings,
whose sizes skip empty files without a probe; a remote m3u comes
through `Drives.ReadSmall`, the blocking gate for playlist-sized
files; a remote m4b is materialized before its chapter table is read,
except when taken by an opening mode, where it is one entry without
chapters. On 20 September the OAuth backends followed (5.7, the
questions). Still to do: the terminal's working directory.

## 5.1 Names and paths

A path stays a string. A drive is everything before the first colon:
`C:\music\a.mp3` is the local drive `C`, `nas:/music/a.mp3` is the
remote named `nas`. Single-letter names are local and come from
`DriveInfo`; remote names are two or more characters and come from
drive settings (5.6). This is rclone's own syntax, and it speaks well:
"nas colon slash music" rather than a URI's scheme, user and host.

The `System.IO.Path` helpers were checked against this syntax on
Windows. `GetDirectoryName`, `GetFileName`, `GetExtension`, and
`Combine` all do the right thing (separators normalise to backslash,
which the rclone backend turns back into slashes at its boundary).
Three do not and must never be called on a user path:
`GetFullPath` resolves a remote path against the working directory,
and `IsPathRooted` and `GetPathRoot` answer false and empty. One
gotcha: `GetDirectoryName("nas:/")` is `"nas:"`, not null as it is at
`C:\`. So the questions "which drive", "is it local", and "is this a
root" are the drive layer's: `Drives.Of(path)`, `Drives.IsLocal(path)`,
`Drives.Parent(path)` (null at any drive root), and `Drives.Root(path)`.

## 5.2 The boundary

**A path the user can type, browse to, or have a file dialog produce
goes through drives. A path Lightspeed chooses for itself does not.**
Settings, the programs directory, package installs, the index
database, logs, the recency store, and the cache in 5.4 stay on
`System.IO` and are local by construction. Pushing them through the
interface would only breed a "local only" cast that hides nothing.
`Files`, `Explorer`, `Editor`, `MediaPlayer`, and `Shell.OpenPath` are
the consumers; the Road and Mud stores are the shell's own, not user
documents, and stay local.

A file dialog's answer is a string, and the caller decides what reads
it. So the dialogs are local unless the caller says otherwise:
`PushOpenFile`, `PushSaveFile`, and `PushPickFolder` take
`allowRemote`, default false, which sets `DirectoryPane.LocalOnly` -
the drive picker then lists local drives alone and hides Add a drive,
and a remote start folder falls back as a missing one does. The
default is the safe side because the failure is silent on the other:
a program written against `System.IO` - an installed one, such as
Blindatro picking the folder it loads sounds from - would be handed
`nas:/...` and report that nothing is there. The editor's open and
save and Media Player's Add Files pass true; a program passes true
when, and only when, it reads the answer through `Transfers` and
writes it through the drive.

## 5.3 Two calling shapes

Every operation runs on a worker thread inside the drive layer, so
the interface carries no `Task`. What differs is how the caller waits.

**Metadata operations block.** `List`, `Stat`, `CreateDirectory`,
`Delete`, and `Rename` return synchronously. The gate waits up to the
drive's timeout and then cancels the worker and throws. Every backend
exception - `System.IO`, or an rclone error string - is folded into
one `DriveException` whose message is fit to be spoken, through a
small table for the common cases ("550 file not found" becomes "Not
found"). The caller presents, because it knows the ground: a listing
that fails inside `DirectoryPane` speaks "Couldn't read" in the pane,
not a dialog over it. On the local drive nothing blocks for longer
than it does today.

**Transfers take a continuation**, the way `Confirm` does:

    drives.Read(path, result => { ... });          // the bytes
    drives.Write(path, bytes, result => { ... });
    drives.Materialize(path, result => { ... });   // a local path (5.4)
    drives.Copy(source, destination, result => { ... });

`Read` and `Write` move bytes and touch no disk on the way; they are
what the editor, a Z-code interpreter, and anything else that parses
a file for itself use. `Materialize` is for the consumer that needs a
real file, and is the only call that goes through the cache. `result`
is `Completed` or `Aborted`, and an abort carries whether it was
cancelled or failed and the message. The gate owns presentation:
a failure shows the common error dialog before the callback runs, a
cancel shows nothing because the user did it. The callback is where
behaviour goes - a cancelled save leaves the editor dirty and a close
that was waiting on it does not happen - never where errors reach
the user; they already have.

**The app thread waits up to the budget, then the dialog takes
over.** The work runs on a worker, and the call blocks on it - a
bounded kernel wait, not a spin - for up to the drive's dialog
budget. A transfer that makes it delivers inside the call, in the
caller's own tick, so the key press and the result are one tick and
one focus read, and no program needs a pending state for the common
case. One that outlives the budget gets the progress dialog -
"Downloading a.mp3" - with Escape as cancel, opened inside the call
too, and delivers later from a ticker with `Outcome.Deferred` set.
The wait is why the budget is a few hundred milliseconds, 750 by
default (Rory's call, 19 September 2026): a window
that pumps no messages is ghosted after five seconds, and NVDA gives
about three. The local drive has no dialog and no budget: its
transfers are a file read, a file write, or a copy, and `Materialize`
on a local path returns the path itself. Work known to be long asks
for a budget of zero (`DriveTransfers.Background`, which the rclone
download uses) and gets the dialog at once. In every case a dialog
that opens inside the call sits over the dialog whose accept started
the work, so that one closes under it by the cascade and nothing
beneath is re-read in between.

**Only the final state is spoken**, in the deferred case too. A key
press that opens a remote file must sound like the local case: one
focus read, of the loaded document. So `Shell.OpenPath` fetches a
remote file on an internal route before spawning the program - the
dialog, if any, shows over the asking program, not over an empty
editor - and fetches it the way the program says it takes one:
`Capability.OpensFiles.Remote`. `Bytes` (the editor) is read into
memory and the bytes handed to the next `Read` of the same path, one
shot, cleared by a `Write`, so the program's own read completes inline
and the file comes down once, never touching the disk. `CachedFile`
(Media Player) is materialized, and the program's own `Materialize`
finds it in the cache. `Refused`, the default, is a program on
`System.IO`: the shell says "Mud cannot open files on a remote drive"
and fetches nothing, for the reason the dialogs default to local
(5.2). A folder is the same on a smaller scale:
`Capability.OpensFolders.Remote`, false by default, says the program
lists a remote folder through the drive layer (Explorer, Media
Player); one without it (Terminal, whose folder is a working
directory) is skipped by the router and Open With for a remote
folder, and refused by name if routed one anyway. Until 19 September 2026 the shell materialized for every
program and handed the cache copy to `Read`, which put every opened
document in the cache against 5.4. A program that announced
itself before a deferred result arrived re-announces when it lands
(the editor re-reads its box) and only then. A deferred spawn comes
forward when it lands even if the user has moved to another app
meanwhile: they asked for it, and a program that should not pop up
owns that choice itself, as Media Player's opening modes do (4.12).

`Write` on a remote goes to a temporary name and renames over the
original on backends that can, and on the rest overwrites after a
modification-time check that catches a concurrent edit.

## 5.4 The cache

Only the consumer that needs a real file asks for one: the audio
decoders, the terminal's working directory. (An external program
needs one too, but may write to it, and gets a checked-out copy
instead: 5.9.) `Materialize`
fetches a remote file into the cache directory under the profile and
hands back that path, keyed by drive, path, size, and modification
time, so an unchanged file is fetched once. Nothing else lands in the
cache - a document the editor opens or a story file an interpreter
parses comes through `Read` and is never written to disk here, and
that holds for the shell's fetch-before-spawn too (5.3).
Eviction is least recently used by bytes; the size is a setting with
a default of 1024 MB. A sparse cache that fetches byte ranges on
demand, so a large audio file starts before it is down, is a later
refinement and changes nothing above; version one downloads, then
plays. Media Player's next-track advance is the one consumer that
wants prefetching, and can add it when the gap annoys someone.

## 5.5 Listings and the index

Remote drives are never index roots: no watchers, no search hits, no
index announcements, and `IsCovered` is false for them. They are still
listed through `FileIndexService.ListChildren`, because `DirectoryPane`
lists everything through it: the shallow fill that already answers an
uncovered local directory asks the drive when the path is remote. The
listing entries carry size and modification time, which rclone
returns with the listing, so the pane's sort keys never stat a remote
entry one at a time. The pane's `ApplyCreate`, `ApplyRemove`, and
`ApplyRename` are no-ops for a remote path; a remote directory is
re-listed when it is revisited or refreshed.

The index's one threading rule: nothing touches the disk under its
write lock. Queries take the read lock; a mutation gathers what it
needs from the disk first and takes the write lock only to splice the
result in. `EnterWrite` marks the thread and `Enumerate`, the only
enumeration call site, throws on a marked thread, so a violation is a
thrown bug rather than a frozen UI. The write-throughs are therefore
pure in-memory patches: a created directory lands unenumerated and,
under a full root, queues a subtree fill on the builder thread - a
detached walk spliced under the node afterwards, with an in-flight pen
holding every mutation under that directory until the splice and
replaying it after, as a root's pen does while its forest lands. A
move within the forest re-parents the node it already has and re-keys
its subtree; no walk. Outside a full root nothing is filled: the
shallow fill answers when browsing asks.

Every node carries size, modified and created, taken from the find
data an enumeration returns (free: the packet already holds them) or
from the one stat a write-through makes before the lock. Listings and
search hits carry them for local entries as they do for remote ones,
so the pane sorts by size and date in memory, and
`FileIndexService.SubtreeTotals` sums a directory the index knows to
the leaves - which is how the properties dialog answers a folder under
a full root without a walk. The watcher keeps the figures true: it
asks for size and last-write events as well as names, and a
coalescer restats each written path once per quarter second, outside
the lock, without invalidating the name cache. The buffer is 256 KB
per root (local paths take more than the 64 KB a network path allows;
an overflow still means a rewalk of that root).

The pane follows the disk by pull, never by subscription. The index
stamps every directory it knows (`DirectoryVersion`, a dictionary
lookup under the read lock) whenever a listing of it would read
differently; the pane records the stamp it listed under and reloads
on a difference - on every focus arrival, and while focused from a
ticker that stops itself once focus has gone. The index holds no
reference to any pane, and nothing registers or enumerates them. A
reload is silent while the entry under the cursor survives (count and
position suppressed, the prefix being typed kept) and reads the
nearest survivor as an arrow move would when it is gone. On arrival a
pane over a crumb - a folder outside every root, which no watcher
covers - also has the index stat the folder once (`RevalidateCrumb`):
a folder's own modified time moves exactly when an entry is added,
removed or renamed in it, so a crumb that changed while the user was
away is refreshed without F5.

The watcher reports late: by the time an event is applied the disk
may have moved on, and a build moves fastest (`Tests/FileIndexChurnTests.cs`,
from a cargo build under an indexed folder). So a create is typed
by the disk at apply time and lands nothing if the name is already
gone - its rename, applied next, brings the new name in, and a
rename of a name the index never knew is that name's arrival; if a
gone name's ancestor is gone too, that ancestor was renamed (rustc's
"-working" session folders), and is marked unlisted so its rename
walks the new name in. A rename with one side outside the watched
tree arrives with that side's name empty and its full path the root
itself: it is an arrival or a departure (`ObserveRename`). Taken
literally it once moved the root under its own descendant - a parent
loop that `PathOf` walked until memory ran out, every time a search
reached it. Defence in depth stands behind that: every map lookup a
mutation acts on is checked against the tree (`DirectoryAt` - alive,
and at the path the key says), a stale entry is dropped and the root
rewalked, a move into the node's own subtree is refused the same
way, a removal forgets only its own nodes' keys, and parent walks
are bounded (`MaxDepth`) so a loop throws rather than allocates.
Tombstones are compacted once they outnumber the living.

Entries have identity. Every node carries an `Id` for its lifetime,
kept across a rename or move the watcher reports, and `IndexHit`
carries it (0 for a remote entry). The pane keys its `FileEntry`
objects by it - by name for a remote listing - so the cursor and the
marks stay on an entry renamed from outside, and its new name is read
as the one thing that changed under the cursor. A crumb refresh
reconciles rather than replaces: an entry matches the child of the
same name and kind, a leftover entry matches a leftover child of the
same creation time when that time names exactly one of each (creation
time survives a rename, a move, an edit, and a save that replaces the
file, which NTFS tunnels; only a new file gets a new one), and the
rest are gone or new. A matched directory keeps its subtree, re-keyed.
The fallback chain when the pane reloads is therefore id, then name,
then the cursor's old place clamped.

## 5.6 Drive settings

The drive picker under Go To Drive lists the registry - local drives
from `DriveInfo`, then remotes from settings - with Go first, so Enter
still goes, and Add a drive (Alt+A), Edit (Alt+E), and Remove (Alt+R)
after it; Edit and Remove hide while a local drive is selected.
`Files/DriveDialogs.cs` holds the three flows. Add is two dialogs: the
kind of drive, a list of rclone's providers by description with the
wrappers of other remotes (alias, crypt, union and the like) left
out; then a form generated from that provider's non-advanced options
in rclone's order - an edit box per string or number, masked for a
password, a check box per boolean, the option's help past its title
line as the widget's description - between a Name row and the two
rows every drive has, the progress-dialog budget and the listing
timeout. Create registers the drive in two halves
(`Drives.BeginRclone`: the name checked and rclone's config written;
`Drives.CompleteRclone`: the settings row and the registry), with
rclone's questions between them when the backend has any (5.7), and
`Drives.AbandonRclone` taking the config entry back out when the user
gives up, the form left as filled in. `Drives.AddRclone` is both
halves for a backend with no questions. Then it lists the root, so a
wrong host or password is heard right there; the drive is kept either
way, so the user can remove it. None of the three flows speaks its
success: the picker landing on the new drive, the list without the
removed one, and a closing dialog are the confirmations, and only
"but it could not be listed" is said. Edit holds the budget and timeout, and a Change
server or login details button (Alt+C) that shows the backend's
fields again, prefilled from `config/get` except the passwords,
which rclone holds obscured and never shows back - a blank password
keeps the current one; Update sends only what changed through
`config/update`, takes rclone's questions as Create does, and then
lists the root, so a wrong new password is heard there. A backend
with a `token` option is an OAuth one and also gets Log in again
(Alt+L): an update with no parameters, for a token that was revoked
or lapsed.
Remove confirms, then drops the remote from rclone's config, the
settings row, and the registry; the files on the server are
untouched, and the cache entries wait for eviction. When rclone is
missing, Add first offers to fetch it (5.7).

## 5.7 rclone

`RcloneHost` runs the child process: `rclone rcd --rc-serve` bound to
a loopback port chosen at start, with a random password for the
session, started on the first remote operation and killed at exit.
The binary is not bundled: the host looks in the profile's `rclone`
folder, then on the PATH, and `RcloneHost.Download` fetches the
current release zip from rclone.org into that folder (about thirty
megabytes) - Add offers this when nothing is found. rclone's config
lives at `rclone.conf` in the same folder, encrypted by rclone itself
with a password Lightspeed generates once and keeps beside it in
`rclone.pass`, protected with DPAPI for the Windows user; the host
creates the encrypted file through `rclone config encryption set`,
which reads the new password from stdin, and hands the password to
rcd in `RCLONE_CONFIG_PASS`. Nothing is readable at rest, and the
user never sees a config password.

`RcloneDrive` maps the interface onto rc: `operations/list` and
`operations/stat` (an `item` of null means absent); `operations/mkdir`;
`operations/deletefile` or `operations/purge` after a stat says which;
`operations/movefile` for a file and `sync/move` for a directory;
`operations/copyfile` within the remote and to and from the local
backend for downloads and uploads, run as async jobs (`_async`, then
`job/status` until finished, `core/stats` for the job group's bytes,
`job/stop` on cancel). Reads stream over `--rc-serve`'s file serving
at `/[name:]/path`, which honours Range, which is what the sparse
cache will want later. A write uploads under `name.lspart` and moves
over the target. `operations/uploadfile` exists too and takes `fs`
and `remote` as query parameters, not form fields. Every rc error
string is folded to a spoken line by `RcloneHost.Speakable`: the
common ones ("not found", "permission denied", "connection refused",
"unable to authenticate") get fixed words, the rest keep their last
colon-separated clause.

Two things learned against the real binary. A one-letter remote name
is read by rclone as a Windows drive letter (`t:` is the T drive),
which is why remote names are two or more characters (5.1). And the
provider list's `Hide` is a boolean while an option's is a number.

**The questions.** `config/create` and `config/update` are called
with `nonInteractive`, and a backend that wants more than its options
answers with a `State` and an `Option` instead of finishing: that is
`RcloneQuestion`, and `RcloneHost.AnswerRemote` sends the answer back
(`config/update` with `continue`, the state, and the result) and
returns the next question, or null at the end. The remote is in the
config from the first call on, and an update's parameters are saved
before its question is asked. `DriveDialogs.Ask` is the loop. Nineteen
of rclone 1.74's backends are OAuth ones, and they all open with
`config_is_local`, "use a browser on this machine?": Lightspeed
answers yes for the user, and rclone itself then opens the browser,
listens on 127.0.0.1:53682 for the redirect, and holds the rc call
until the login comes back. So that answer runs through
`DriveTransfers.Background` with a budget of zero, under "Waiting for
the login in your browser", which is heard before the browser takes
the focus. rclone does not watch the request while it waits: Cancel
ends the call on our side only, so the host is stopped to free the
port, and starts again on the next call. `config_refresh_token`
("already have a token - refresh?") is answered yes. What a backend
asks after the login is put to the user, one dialog each - OneDrive's
account type and library, Google Drive's shared-drive question - as
Yes and No for a boolean, a list when the examples are the only
answers (`Exclusive`; the example's help is the item, since the value
is often an opaque id), and an edit box otherwise. Escape on any of
them abandons. A refused answer comes back as the same state with
`Error` set and no option, so the question just answered is asked
again with the error in front. The browser login being asked a second
time means it did not take, and ends the loop with a message rather
than another browser. The built-in client ids are used unless the
form's client id and secret are filled in. Google Drive is the one
backend that asks something before the login, from rclone 1.75: that
rclone's shared client id is being retired during 2026, and whether
to go on with it. It reaches the user as any other question does -
Yes goes on to the login, No to an edit box for a client id of their
own - and filling in the form's client id skips it.

## 5.8 Testing

`Testing/FakeDrive.cs` is an in-memory remote: a folder tree of byte
arrays under `name:/`, every call recorded, `Hold` and `Release` to
make it slow. `IndexSandbox.Drives` is the registry the sandbox's
index carries; a test adds the fake there before first reading
`Index`, and hands the same registry to `ShellTestUi` so the shell
sees it too. `Drives.LocalDrivesForTest` substitutes the machine's
drive letters. A transfer that makes the budget delivers inside the
call, so a test asserts right after the step or call that asked
(`Drain` first, then the call, then `Expect`, for a programmatic
call). A held fake makes the call wait out the budget and open the
dialog before returning; releasing it and waiting with `Until` on
the outcome reaches the deferred delivery and the cancel path.
`Tests/DrivesTests.cs` covers all of it. `Tests/RcloneTests.cs` runs
the host and the drive against the real rclone - the profile's, or
one on the PATH - over an alias remote onto a temp folder, with its
own temp profile, so the whole rc protocol is exercised with no
server. The question protocol is tested on a Dropbox remote, whose
first question is the login, by
answering the browser question no, which leads to rclone's
paste-a-token question and opens nothing; the browser round trip and
`DriveDialogs.Ask` are checked by hand. The class shares one rclone through an xUnit class fixture:
starting rcd is the expensive part, and five at once starved the
suite's real-time tests. On a machine with no rclone every test returns at once, and
the suite says nothing about it.

## 5.9 External programs and tickets

An external program needs a real file, may save it, and gives no word
when it does. So a remote file opened externally - by the router or
by the Open With chooser, which both dispatch through `Shell.OpenVia`
- is checked out (`DriveTransfers.CheckOut`, `Core/DriveTickets.cs`):
downloaded to `cache\drives\open\<drive>\<hash of the remote
folder>\<the file's own name>`, and a ticket written that ties the
copy to the remote path. The name is the file's own because it is
what the program's title bar reads; the folder hash keeps two
`report.docx` apart, and the path is the same every time, so a second
open finds the first one's copy. The materialize cache is not used:
its names are hashes and its files are evicted.

A ticket holds the copy's length and write time, and the server
file's size and modification time, as of when the two were last in
step. `DriveTickets.Poll` runs from the shell's per-iteration tick
and really looks every two seconds: a stat per ticket, no watcher,
and the index never sees the folder. A copy that differs from its
ticket, and is the same for two looks running (the write is over;
a missing copy is Office renaming over it, and is waited out), is
uploaded on a worker through a staging copy opened with full sharing,
since the program usually still has the file open. A ticket is good
for every save of its file, not the first alone - the program's
second Ctrl+S must not be the one that is lost. Before sending, the
server's file is compared with the ticket: if it moved, nothing is
sent and the active app asks "report.docx changed on nas after you
opened it. Replace it with your copy?"; No leaves the server's file
and asks again only after another save. The outcomes are spoken in
the shell's voice, because the user is in another program and nothing
else would say them: "Uploaded report.docx to nas"; "Could not upload
report.docx to nas: reason. It will be tried again", once, with a
quiet retry each minute after. Reopening a file whose copy has a save
still to send hands back the copy as it is; one the server has not
moved on from is not fetched again. The tickets are a document in the
same folder (`tickets.json`), so a save made while Lightspeed was
closed goes up at the next start; at load, a ticket whose copy is
gone, or that is clean and was not opened for a week, is retired and
its copy deleted. `Tests/DriveTicketsTests.cs` covers it over the
fake drive.

# 6. Conventions

- Speech follows CalmComputers' private `guidelines\screen-reader.md`.
  Terse; never repeat what was just spoken.
- A dialog the user opened on purpose has no title, and the widget
  it opens on has no label of its own: they pressed Rename, so the box
  holding the selected name is the whole prompt; they pressed Save
  Playlist, so an empty box ("blank") is; a file dialog opens on its
  folder's pane. A dialog that arrives as a consequence - a delete
  confirmation, unsaved changes, a bind dialog's current binding -
  keeps its line, because that line is the content, not a heading.
- A task's name (`HostedApp.Name`, the nearest thing to a title bar:
  the switching combos speak it, the task list shows it) says what
  the instance holds, then the program: "report.txt, Editor", "docs,
  Explorer". When that is also the focused widget's name - Explorer's
  pane is named for its folder, because inside the program nothing
  else says it - arriving must not say it twice:
  `ProgramContext.Arrived` is called on every activation with whether
  the user just heard the task's name (a switching combo, Go Here, a
  closing neighbour, a task-list pick; not a fresh spawn from a list
  of programs, where the name chosen was the program's), before the
  arrival is read, and the instance suppresses the widget's name for
  that tick.
- A dialog delivers its result before it closes: mutate, announce,
  then `Close`. What the closing restore speaks is the user's
  "Returning from dialogs" setting (SRUI's
  `SpeechVerbosity.Restore`): the full focus announcement by default,
  only what changed under the dialog, or nothing - so a program never
  speaks the return itself, it leaves the ground correct and lets the
  restore read it. A dialog the delivery opens defers the close until
  it dies (SRUI's cascade), so follow-up UI needs no ceremony.
- Tests assert what a reader hears, through SRUI's harness
  (`Srui.Testing`; SRUI's `docs/architecture.md`, section 12).
  `ShellTestUi` (`Testing/ShellTestUi.cs`) is a headless shell;
  `TestApp` is a single app for widget-level tests. `Spawn`, every
  `Press`, `Type`, `Tick`, and `Wait` is a step, and `Expect` asserts
  exactly what the last step spoke, in order - `ExpectNoSpeech` that
  it spoke nothing. Speech a test does not ask about is out of its
  scope; `Drain` is only for a programmatic mutation, which opens no
  step. There is no substring matching and no `Spoken()` in a test:
  an exact batch is what catches speech that repeats itself. `Wait`
  moves the clock; `Until`/`UntilHeard` is the one wait on real time,
  for a worker thread landing its result, and fails naming what it
  waited for. Fixtures: `TestPrograms.Program(name)` for a program
  whose behaviour is beside the point, `IndexSandbox` for a temp root
  with a ready index. A scenario file (`Tests/scenarios/*.srs`)
  freezes a whole exchange; `SRUI_RECORD=1` re-records it.
- Settings documents are source-generated JSON. Keep it that way; the
  generators are faster than the reflection serializer and mean the
  loader will never need reflection-based serialization either.
- `docs/fixlist.md` is a working document. Items are deleted when fixed
  - the commit message is the record.

# 7. Notifications

What a program sends to tell the user: `Core/Notifications.cs`, one
`NotificationCenter` per shell (`Shell.Notifications`), the list on
Home, and the Notifications page in Settings. The Organizer's
reminders were the first sender.

## 7.1 Sending

A `Notification` is plain data - an id of the program's own, a title,
a text, a time, whether only its date matters, and an argument - so it
crosses into the shell and back out to a later generation of the
program (4.7). `ProgramContext.Notify` sends under the instance's
program; a program's tick, with no instance, calls
`Shell.Notifications.Send` with the program's name. Sending under an
id already in the list replaces it and is told as new. `Update`
changes one in place without telling it again, keeping its time when
the update gives none; `Remove` takes it away; both are nothing when
the id is not there, which is what lets a program keep its
notifications in step with its own data without asking first
(`IdsOf` lists what it has in the list). A program declares
`Capability.SendsNotifications` so the Settings page offers its
choices before it has sent anything.

The time is what the notification is about, not when it was sent -
null means sent now - and how far off it is, is worked out each time
the line is read (`NotificationCenter.When`), so it is never stale: a
reminder sent a quarter of an hour ahead reads "in 15 minutes", and
later "20 minutes ago". "now" within a minute either way; minutes
within the hour, counted whole ones gone by or still to come; the
clock time today; the day then the time otherwise (yesterday,
tomorrow, the weekday within six days, else "oct 12", with the year
when it is not this one); the day alone for a date-only one. The line
is the program, the time, the title, then the text: "Chat, 2 minutes
ago, Sam, lunch?". The time is the whole of the when: a sender's text
does not repeat it, as the Organizer's reminders do not.

## 7.2 Telling

Each program has a level, chosen on the Settings page, and keyed by
program name in the shell's `notifications` document like everything
else that persists a program's identity today. Off drops what it sends
and leaves what it sent before out of the list. Low tells once, when
it arrives. High tells again two minutes later if it is still there.
Urgent tells every five seconds until it is opened, dismissed, or
snoozed, the repeats as the program, the time, and the title alone.
Telling is the program's sound at its volume, on the shell's
"Notifications" bus, then the line through `Shell.Announce`; it never
interrupts, because screen readers mostly ignore the flag. Do not
disturb lists without telling, and the repeats it swallows are not
made up when it ends. The sounds are the shell's set, six oggs in
`Core/Sounds` built into Core and written out to
`data\notifications\sounds\` on first use, since the engine plays
files; a program cannot bring its own yet.

The list is the shell's `notification-list` document, so an urgent
notification not yet opened is still urgent at the next start. The
center's tick is the shell's per-iteration one: snoozes that ran out
come back as if just arrived, and due repeats are told. It holds data
only, nothing of a program's but strings, so it pins no assembly.

## 7.3 The list and opening

Home's list (`HomeProgram.NotificationsList`) is urgent first, then
high, then low, newest first within each, snoozed ones left out. Its
lines are worked out afresh as the cursor arrives and moves, not as
the clock does, since a line read live would change under a still
cursor and be said every minute. Enter opens, Delete dismisses,
Ctrl+S snoozes for the page's snooze length, Shift+Delete clears
them all, and typing finds one by its program's name. Home's global
commands: Notifications (Win+Alt+N system-wide) goes to the list with
the first under the cursor, or opens the first when the setting "Quick
notifications opens the first notification" is on; Snooze the newest
notification and Do not disturb ship unbound, the latter listed in the
palette as its state, "Do not disturb on" or "Do not disturb off"
(`Command.Label`, read each time the palette lists it; the command's
`Name` stays what its bindings key on), and running it says only "On"
or "Off".

Opening dismisses it and hands it back (`Shell.OpenNotification`):
the running instance whose `ProgramContext.NotificationClaim` takes it,
asked most recently active first, is brought forward, and shows the
thing; else a single-instance program's running one is; else a new
instance is made with it as `ProgramContext.Notification`. The user
picked it from a line that named the program, so the switch reads the
focus alone. A notification whose program is not registered says so
and stays.

## 7.4 The Settings page

The general options - quick notifications opens, do not disturb, the
snooze length - are declared settings (4.4) in `SettingsProgram`.
`Settings/NotificationsPage.cs` is a tab control with a tab per
program that sends notifications, its panel holding the level, the
sound, and the volume. Choosing a sound or a
volume plays it from the file and at the volume an alert would, on
one channel for the page, so holding an arrow on the volume restarts
the preview rather than piling copies up. `Tests/NotificationTests.cs`
covers the times, the levels, the ids, the list, opening, the quick
commands, and the page; `Tests/OrganizerReminderTests.cs` the
reminders.

# 8. The Window

Built 30 November 2026: what closing the window means, one Lightspeed
per session, and Lightspeed in Windows' own menus.

## 8.1 Closing, the tray, and quitting

Closing the window - Alt+F4, the close button, the taskbar - quits,
by default. "Alt+F4 hides Lightspeed in the system tray"
(`WindowSettings.CloseHides`, the shell's `window` document) makes it
hide instead: the window leaves the screen and the taskbar, and
everything else goes on - notifications are told, system-wide
bindings answer, what was playing plays. Off by default because a
program that stays behind when it was closed is something a user
turns on. **Hiding closes nothing**: no instance is closed and no
close guard is asked. **Quit Lightspeed** (Home's global command,
Ctrl+Shift+Q) quits either way, through the same guarded walk a
quitting close takes; `Shell.Quit` defers it to the end of the host
iteration, so the command can run inside its own app's input. It
shipped on Alt+Shift+F4 for a day: on Rory's machine something
else holds that combo as a system-wide hotkey (`RegisterHotKey`
refuses it), so the key never reaches any window, and a default
that may be dead on arrival is the wrong one for the way out.

The icon is there while the setting is on, or the window is hidden,
and never otherwise: a hidden window with no icon is the scummy
version, and one the user cannot find, so a tray that refuses the
icon keeps the window open and says why. Its name is "Lightspeed";
Enter, Space, or a click on it (Windows+B reaches it) shows the
window in the task the user left, and its menu is Open Lightspeed and
Quit Lightspeed. Every path that brings the window forward -
a hotkey whose dispatch tried to switch tasks (4.10), the icon, a
second launch - goes through `Shell.ShowWindow`, which shows a hidden
window first. A quit from the menu that a close guard refuses shows
the window too, since the guard's question needs it.

Hiding says nothing: the user turned the setting on themselves, so
the window going is what they asked for (Rory's call, 30 November
2026; a notice was built and taken out the same day).

SRUI provides the mechanism (`ISystemTray`, `MultiAppHost.SystemTray`;
SRUI's `docs/architecture.md`, section 10): the icon, hiding and
showing, and Alt+F4 told apart from Alt+Shift+F4. The icon is SRUI's
own rather than SDL's tray, which ignores Enter on the icon.
`Shell.Tray` is where the shell reaches it, and where `ShellTestUi`
puts `FakeSystemTray`. SRUI also hears Windows ending the session,
which SDL does not: `Shell.OnSessionEnding` closes every instance
without asking - nothing could be answered - and flushes, where
before a shutdown killed the process with whatever the last
one-second flush had missed. `Tests/SystemTrayTests.cs` covers the
policy; the native half is checked by hand.

## 8.2 One instance

One Lightspeed per session (`Core/SingleInstance.cs`): two would share
a profile, and with the window able to hide, starting it again while
it runs is the ordinary case. The first process holds a named mutex
and listens on a pipe that admits only the user; a later one hands
over its command line and exits, having passed on its right to take
the foreground (`AllowSetForegroundWindow`), which Windows gives only
to the process the user just started. A holder that does not answer
is waited for three seconds in case it is on its way out, and after
that is a message box. The shell pulls what arrived once per
iteration (`Shell.Launches`) and `Shell.OpenFromOutside` brings the
window forward and opens it.

The command line (`Core/LaunchArguments.cs`) is paths, each opened as
Enter would open it, and optionally `--with "Program Name"`, which
opens them in that program. The second process makes local paths
absolute before handing over, since the first does not share its
working directory. **A path from outside never leaves by the
router**: if routing would send it to another program or to Windows'
default, it goes to the program of ours with the strongest claim
instead, because Windows' default may be Lightspeed and that is a
loop.

Debug and Release shells share the profile, so they share the name:
`dotnet run --project Lightspeed` while an installed shell runs -
hidden in the tray included - hands over to it and exits. Quit the
other one first. `Tests/SingleInstanceTests.cs` covers it.

## 8.3 Windows menus

Settings has "Add Lightspeed to Windows menus" and "Remove Lightspeed
from Windows menus" (`Files/WindowsRegistration.cs`), which write
under the user's `Software\Classes`: no elevation, no other account,
and nothing is made the default for anything.

**Open With lists applications by executable.** Two registrations
that run `Lightspeed.exe` are one line there, whatever they are
called - tried on this machine with `SHAssocEnumHandlers`. So Open
With gets one entry, "Lightspeed", on every extension an installed
program claims, and the file goes to the router (8.2). Per-program
lines there would need an executable per program. The context menu
does not merge: each program gets "Open in Lightspeed Editor" on the
types it claims, on every file if it opens any file, and on folders
if it opens those, each running `--with` that program. On Windows 11
these are in the classic menu, under Show more options.

Everything written carries `CalmComputers.Lightspeed` in its name,
and removal deletes whatever carries it, then any key left empty. So
adding again after programs were installed or removed is the update -
the old set's entries go first - and there is no record to keep in
step. The commands hold the executable's path: a shell that moves
adds again, and a Debug shell registers the Debug executable.
`Tests/WindowsRegistrationTests.cs` runs against a scratch key, not
the classes Explorer reads.

**The file manager.** "Windows opens folders in Lightspeed", a toggle
on the Settings screen whose record is the registry itself
(`WindowsRegistration.SetFileManager`, `IsFileManager`), makes
Lightspeed what opens a folder or a drive: Enter on one on the
desktop, a path typed into the Run dialog, another program asking for
a folder. Windows runs a class's default verb when nothing names one,
and the user's classes may say which that is, so it is one verb and
one default value on `Directory` and on `Drive` - what Explorer++
does. Not `Folder`, which is also Control Panel and This PC, places
with no path. The folder arrives on the command line and is routed
like any other (8.2), so it lands in whatever Lightspeed opens folders
with. File Explorer's own Open stays in the context menu, which is the
way back to it; Windows+E and "show in folder" from a browser never
ask the registry and still open File Explorer. A default another file
manager set is remembered and put back when the toggle goes off, and
the menus' Add and Remove leave all of this alone. As with the menus,
the command holds the executable's path.

# 9. macOS

Lightspeed builds and runs on macOS too (this fork, December 2026),
on SRUI's Mac half. Windows stays the reference; nothing here changes
what a Windows build does.

- **The runtime identifier** is `LightspeedRid` in
  `Directory.Build.props`, picked from the building machine
  (`win-x64`, `osx-arm64`, `osx-x64`); `Lightspeed.csproj` copies the
  `.dll` natives or the `.dylib` ones to match.
- **Signing.** `Pack keygen` on a Mac writes a PKCS#8 PEM to
  `~/Library/Application Support/CalmComputers/Lightspeed/signing/`,
  0600 in a 0700 folder. Not the Keychain: an item there asks before any
  binary but its creator reads it, and the dotnet host that runs a
  build is never the creator, so a build hangs on a dialog.
- **The pipe** of `SingleInstance` is a Unix socket, whose path has a
  104-byte limit, so its name is a hash under the temporary folder.
- **Files** (`Files/MacInterop.cs`, `Files/MacFileOpener.cs`): Launch
  Services for the handlers of a type and the applications, UTType for
  a type's name, NSFileManager for the Trash, `open` to launch. An
  `.app` folder is a program (`Executables.IsAppBundle`): routed to
  run, listed by the Start menu search from the Applications folders,
  and run by Explorer on Enter (`DirectoryPane.BundlesAreFiles`).
- **rclone** comes from the Mac zip; its config password is in the
  login Keychain (`Core/MacKeychain.cs`) rather than DPAPI.
- **The Terminal** (`Terminal/UnixPseudoConsole.cs`) is a pty with the
  login shell behind it, started through `/usr/bin/script -q
  /dev/null` so the shell gets a controlling terminal (posix_spawn's
  setsid runs after its file actions, too late to acquire one).
  script(1) flushes input when it enters raw mode, so the first write
  waits for that (`WaitUntilRelaying`). Terminal.app's session
  variables are left out of the environment, or zsh restores that
  terminal's session.
- **Keys.** Under the Mac convention (SRUI: Ctrl is Command, Win is
  Control) a default that lands on a key macOS or VoiceOver keeps moves
  (`SystemCombos` in `Core/Commands.cs`): system-wide bindings are
  Shift+Command+Option (Control+Option is VoiceOver's), Quit is
  Command+Option+Q, Mark is Control+Space. The Terminal's control
  letters and the console pane's are the Control key's.
- **The app.** `Tools/make-mac-app.sh --install` publishes Release and
  wraps it as `/Applications/Lightspeed.app` (bundle id
  `com.calmcomputers.lightspeed`, signed ad hoc as a whole): the
  single-file binary and the five dylibs in `Contents/MacOS`, which the
  script takes from the build output when a publish leaves one out, as
  a rerun was seen to. The app runs what is in `~/.lightspeed/programs`;
  as a Release shell it watches `artifacts/dev` only if "Install
  programs from" says so (4.14).
- **Startup errors** are an AppleScript alert. Settings leaves out the
  Windows menus and folder-handler entries.
- **Tests** run on both. A test path is written the Windows way and
  passed through `TestPaths.Native`, which turns `C:\x` into `/C/x`
  elsewhere; tests of drive letters and Windows file locking run on
  Windows alone; `MacFileOpenerTests` and the Terminal's real-shell
  tests run on the Mac.
