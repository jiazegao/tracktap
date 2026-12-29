# TrackTap

A Windows desktop app that records the sound of one app, in real time, through Windows' per-process loopback capture. Where the app reports its tracks to Windows' media controls, the recording is cut into those tracks and each is saved as a tagged MP3. Sound the app names no track for is saved as dated recordings.

`README.md` is the user guide. `docs/architecture.md` explains how the engine works and why; the code's comments point to its sections by name.

## Ground rules

These define the project's scope.

- Record only what an app is already playing, through documented Windows APIs (WASAPI process loopback).
- Never decrypt anything, and never read or copy an app's caches or files.
- Never inject into, hook, patch or debug the recorded app, and never play faster than real time.
- If capture is silent while the app's audio session shows sound, and the cause looks like content protection, stop and tell the user. Don't look for a workaround.
- Track names come only from Windows' media controls (SMTC), read-only.
- Add no features that upload or share recordings.
- Describe the app as what it is: a recorder for any app. Don't write code, texts or docs that target one service by name.

## Stack

- **Language and UI:** .NET 10, C#, WPF with a tray icon.
- **Target:** Windows 11. The capture API needs Windows 10 version 2004 at least.
- **Capture:** custom interop for `ActivateAudioInterfaceAsync` with `AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK`, ported from Microsoft's ApplicationLoopback sample. NAudio's documented loopback records the whole device, so NAudio is used only by the console host's test player.
- **Track info:** SMTC (`Windows.Media.Control`).
- **Encoding:** LAME at a constant 128 kbps by default. Presets run from `-V 7` (about 100 kbps) to 320 kbps, and any other MP3 bitrate (32–320 kbps) or VBR level (`-V 0`–`9`) also works.
- **Tags:** TagLibSharp, ID3v2.3.
- **Packaging:** `dotnet publish -r win-x64` makes a self-contained single-file `TrackTap.exe`, with its native libraries beside it. The app installs itself per user, so there's no MSIX and no signing.

## Layout

- `src/TrackTap.App`: the WPF tray app, which builds `TrackTap.exe`. It has the main window, settings, the checklist and the tray icon. Windows Forms is used only for the `NotifyIcon`. `Setup.cs` asks the install, update and uninstall questions.
- `src/TrackTap.Core`: the engine.
  - `Capture/`: the process-loopback stream, gap detector, level meter and silence watchdog.
  - `Locator/`: lists the apps that have audio sessions (`AudioApps`), and finds the target process and its sessions.
  - `Storage/`: chunk WAV files, packet index, events.jsonl, session.json, readers and the segment WAV writer.
  - `Recording/`: the writer thread, the `RecordingSession` capture controller, `PacketTimeline`, and `Recorder`, which ties capture, monitor and segmenter together.
  - `Monitoring/`: the SMTC source, `MediaSessionMatcher` (which media session names the recorded app's tracks), `MediaSessions` and `TrackInfo`.
  - `Segmenting/`: `TrackInterpreter` (monitor events to song events), `Segmenter` (the cut rules, song status and untitled recordings), and `SessionReplay` (cutting a recorded session offline, for `split` and recovery).
  - `Mp3/`: the LAME interop, `Mp3Encoder`, `Mp3Settings` and `Mp3Presets` (the named qualities), and `Mp3Info` (reads an MP3's frames and LAME tag for checks).
  - `Tagging/`: `SongTags`, `CoverArt` (SMTC thumbnail to a JPEG of at most 600 px, through WIC) and `Mp3Tagger` (TagLibSharp, ID3v2.3).
  - `Library/`: `PathTemplate` and `FileNames` (naming), and `SongExporter`, the background queue that writes each finished song as a tagged MP3 and logs it in songs.jsonl.
  - `Metadata/`: the optional lookup on Apple's iTunes Search API (`ITunesLookup`, `TrackMatcher`) with its cache on disk.
  - `Hosting/`: what the app and the console share.
    - `AppPaths` and `RecorderSettings` (settings.json).
    - `RecordingRun`, one recording from Start to Stop, including deleting the raw audio.
    - `Checklist`, `FileLog` and `SongText`.
    - `DiskSpace` (the free-space rules), `SessionRecovery` (interrupted recordings) and `SelfCheck`.
    - `Installation` and `ShellLink`: the per-user install, Start menu entry, uninstall entry and Start with Windows.
- `tests/TrackTap.Tests`: xUnit tests for everything that doesn't need a sound card.
- `tools/TrackTap.Cli`: console host for the engine.
- `tools/TestAlbum`: the synthetic test-album generator.
- `tools/MakeIcon.cs`: writes `src/TrackTap.App/TrackTap.ico`, the exe's icon, from `AppIcons.Emblem`.
- `docs/architecture.md`: the design.
- `LICENSE` (MIT) and `THIRD-PARTY-NOTICES.md`. The build copies both, and `README.md`, next to `TrackTap.exe`.

## Commands

Run from the repo root. Generated audio and logs go to `artifacts/`, which Git ignores.

- Build: `dotnet build` (solution `TrackTap.sln`; warnings are errors).
- Test: `dotnet test` (unit tests in `tests/TrackTap.Tests`).
- The app: `dotnet run --project src/TrackTap.App`, or `src/TrackTap.App/bin/Debug/net10.0-windows10.0.19041.0/TrackTap.exe`. Its options:
  - `--minimized` starts it in the tray;
  - `--start` starts recording (after the checklist, the first time; it needs an app to have been chosen);
  - `--exit` asks the running copy to save and exit;
  - `--data-dir <folder>` keeps its settings, logs, recordings and library under one folder, for tests;
  - `--snapshot <folder>` renders each window with sample data to PNG, presses the windows' closing buttons and the song list's Delete (`checks.txt`; exit code 1 if one fails), and exits;
  - `--check <report.txt>` runs the self-check and exits with 0 if it passed;
  - `--install` and `--uninstall` (with `--quiet`, no questions) install or remove the published build. A published build run without options offers to install itself.
  - It keeps settings in `%AppData%\TrackTap`, and logs, recordings and the lookup cache in `%LocalAppData%\TrackTap`. The library defaults to `Music\TrackTap`. Installed, it lives in `%LocalAppData%\Programs\TrackTap`.
- Published build: `dotnet publish src/TrackTap.App -c Release -r win-x64 -o artifacts/publish/TrackTap`, into an empty folder. It writes `TrackTap.files`, the list of the build's files that the installer copies.
- Engine host: `dotnet run --project tools/TrackTap.Cli -- <command>`; run it with no command to list them.
  - See what can be recorded: `apps [--verbose]` lists the apps with audio sessions and the media sessions, and which media session Automatic would use for each app. Read-only.
  - Record an app and make MP3s: `record --process <file name> [--name "App name"] [--track-names auto|none|<media session ID>] [--seconds N] [--stop-file path] [--library dir] [--preset name | --bitrate N | --vbr [N]] [--quieter N] [--flat] [--incomplete keep|discard] [--untitled keep|discard] [--lookup [--country us,jp]] [--wav]`. `presets` lists the presets.
    - It writes a run folder under `artifacts/record/`, holding `session/` and `library/`.
    - `session/` holds the audio, `monitor.jsonl`, `covers/` and `songs.jsonl`.
    - It stops on Ctrl+C, after `--seconds`, or when the stop file appears (use that for background runs). It also stops when the capture faults, and the disk-space rules apply as in the app.
  - Re-cut a recording offline: `split --session <dir> [--manifest artifacts/test-album/manifest.json] [--no-track-names] [--library dir ...]`.
    - `--manifest` checks the cuts against the test album's tone boundaries (±50 ms).
    - `--no-track-names` ignores the track events, so the sound is cut at silences.
    - `--library` (with record's MP3 options) makes the MP3s, with the covers kept in the session.
  - Check MP3s: `mp3check --songs <songs.jsonl> [--session dir]`. With FFmpeg, it also decodes each file and compares its length, offset and level with the session's audio.
  - Try the metadata lookup: `lookup --title T --artist-line "Artist — Album" [--seconds N] [--country us]`. Encode a WAV with the engine's encoder: `encode --wav file.wav [--preset name] [--quieter N]`.
  - Self-test without a player: `selftest --device "<output device>" --manifest artifacts/test-album/manifest.json [--tracks 1-4] [--restart] [--repeat N] [--chunk-minutes 0.5]`. A child process plays the tracks into the device; the engine finds it by name and the recording is compared with the source sample by sample. It is audible on a real device, so use a virtual cable, and ask before running it.
  - Check a session: `inspect --session <dir>`; compare one with the test album: `verify --session <dir> --manifest ... --tracks ...`.
  - See what the locator sees for one executable: `locate --process <file name> [--repeat N]`.
  - The app's self-check: `check [--data-dir dir]`.
- The exe's icon: after changing `AppIcons.Emblem`, run `dotnet run tools/MakeIcon.cs` and commit `TrackTap.ico`.
- Test album: `dotnet run --project tools/TestAlbum -- --tracks 1-7` writes WAV masters, tagged ALAC `.m4a` files and `manifest.json` to `artifacts/test-album`. FFmpeg must be on PATH.

## Working notes

- Run capture on its own MTA thread. The `ActivateAudioInterfaceAsync` completion handler must be agile (implement `IAgileObject`).
- Capture in a fixed format: 44.1 kHz, 16-bit, stereo PCM, with `AUTOCONVERTPCM` and `SRC_DEFAULT_QUALITY`.
- Stamp every audio packet and every track event with QPC time (`Stopwatch.GetTimestamp()`) so they can be lined up.
- The executable that owns an app's audio session isn't always the one that shows its window: some apps play through a helper process. Capture the session's owner, which is what `AudioApps` lists.
- Windows keeps only 30–40 ms of process-loopback audio for a late reader and drops the rest **without** a `DATA_DISCONTINUITY` flag. So the capture thread runs under MMCSS ("Pro Audio", critical priority) and only copies packets out; I/O happens on another thread. Detect lost audio from jumps in the packets' QPC timestamps.
- Process loopback delivers a packet every 10 ms even when the target is silent or has no audio session at all. So a running stream that delivers nothing has stalled, and the controller restarts it after 3 s (`RecordingOptions.StallTimeout`).
- A new chunk's WAV and index headers must reach the file as soon as it is created, and readers must skip a chunk whose headers aren't there yet. The segmenter polls the session's files while they are written.
- A session whose `session.json` has no stop time, and that has no `recovery.json`, was interrupted. The app offers to save its songs at the next start (`SessionRecovery`).
- The capture is scaled by the app's volume in the Windows mixer and by its own volume control, but not by the device's master volume or mute.
- Engine threads: the capture thread only copies; the writer thread raises `LevelUpdated`, `PacketWritten` and `AudioLost`; a timer thread runs the controller and raises the rest. Handlers must return quickly, and `Stop` must not be called from a writer-thread handler. Never create Core Audio objects on a UI (STA) thread.
- A session folder holds `session.json`, `events.jsonl` and 10-minute `chunk-NNNN.wav` + `.idx` pairs. Session frames count from 0 across every stream; nothing is inserted for lost audio, which the index and events record instead.
- The locator never picks its own process, and the self-test limits it to the players it started (`RecordingOptions.CandidateFilter`), so two self-tests can run at once.
- Recorder threads: the SMTC handlers only stamp and queue. One recorder thread runs the interpreter and segmenter; it holds monitor events 0.5 s to sort them, because SMTC delivers properties asynchronously. Songs finish about 2 s after they end, because the cut rules read the audio around each event.
- The segmenter's rules were measured against one real player and written to hold for others: a player may send each change twice, restart a track with the same properties, play near-silence while it loads, or pause while its progress bar is dragged. Cut precision for another player is unknown until it is tested with the test album.
- The untitled scan runs while the capture does, so it must not allocate per call. It stays 2 s behind the packets received and never passes an event that hasn't been applied.
- Don't poll audio sessions through NAudio: its `AudioSessionManager` registers a notification on every refresh and leaves COM objects to the finalizer. The engine's scanner (`Locator/Interop`) releases every object at once; `TrackTap.Cli locate --process <name> --repeat 2000` checks for handle growth.
- LAME is the 64-bit `libmp3lame.64.dll` (3.100) from NuGet's NAudio.Lame. The Core project copies only that file, and `Mp3/LameNative.cs` calls it. None of NAudio.Lame's assemblies are used.
  - At 128 kbps CBR, LAME's output is about 0.45 dB quieter than its input. `-V 5` keeps the level.
  - The Volume setting (`QuieterDb`) goes through `lame_set_scale`, not through the captured samples, which always keep their level.
- The metadata lookup sends a song's title and artist line to `itunes.apple.com`. It is off unless turned on, and never sends a track without an artist.
  - Don't run it on someone's real recordings without asking. Try it with well-known catalogue songs instead.
  - Its cache holds song titles, so it stays out of Git like the rest of `artifacts/`.
- The recorder keeps every SMTC cover in the session (`covers/`, `covers.jsonl`), so `split --library` can make the MP3s again with covers.
- Don't name a Core namespace `Encoding`, `Lookup`, `Monitor` or `Control`: it would shadow the System, WPF or Windows Forms type of that name.
- The app's threads:
  - The UI thread never touches Core Audio. Start, Stop and every scan run on the thread pool.
  - The engine's events are posted to the UI thread with `Dispatcher.BeginInvoke`.
  - Levels are polled at 30 Hz and everything else at 4 Hz. The two lists are refreshed every 2 s while the window shows and nothing is recorded.
- The settings window describes each option in at most one sentence. Longer explanations go in `README.md`, which the window links to.
- Tests and docs use made-up names ("Harbor Player", "Glass Harbor", "The Paper Lanterns"). Never put real song titles, or anything from a person's recordings, in the repository.
- Installing changes the user's machine: `%LocalAppData%\Programs`, the Start menu, and the registry's Uninstall and Run keys.
  - Never run `--install`, `--uninstall` or Start with Windows against the real machine without asking.
  - The tests use a temporary folder and a throwaway `HKCU\Software\TrackTap-Tests` key, which they delete.
  - A `--data-dir` copy never installs.
  - A published build is recognised by having no `TrackTap.dll` beside the exe.
- WPF quirks:
  - WPF projects leave `System.IO` out of the implicit usings, so files that need it say `using System.IO;`.
  - In a control's text, `_` marks a keyboard shortcut, so write `__` for a literal underscore.
  - `--snapshot` is the way to check a layout without driving the screen.
  - The checklist and settings windows are opened with `Show`, not `ShowDialog`, so `IsCancel` alone doesn't close them. A button that closes one needs a `Click` handler, and a line in `Snapshot.CheckButtons`.
- A live test needs someone to play something in the recorded app, so ask when a test needs playback.
