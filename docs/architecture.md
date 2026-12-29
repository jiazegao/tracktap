# TrackTap architecture

How TrackTap works, and why. The code's comments point here by section name.

TrackTap records the sound of one app through Windows' per-process loopback capture. Where the app reports its tracks to Windows' media controls (SMTC), the recording is cut into those tracks, and each is saved as a tagged MP3. Sound the app names no track for is saved as dated recordings.

## Ground rules

These define what the project does and doesn't do.

- Record only what an app is already playing, in real time, through a documented Windows API (WASAPI process loopback).
- Never decrypt anything, and never read or copy an app's caches or files.
- Never inject into, hook, patch or debug the recorded app, and never play faster than real time.
- If the capture is silent while the app's audio session shows sound, stop and tell the user. The cause may be content protection, and there is no workaround in the code.
- Track names come only from Windows' media controls, read-only.
- No features that upload or share recordings.

## Components

```
RecordingRun (one recording, Start to Stop)
 ├─ Recorder
 │   ├─ RecordingSession (controller; ticks every second on a timer thread)
 │   │   ├─ locator ───────── processes + audio sessions ──► target PID (sticky)
 │   │   ├─ ProcessLoopbackStream (MMCSS "Pro Audio" thread, critical priority)
 │   │   │      copies each packet into a pooled buffer ──► queue
 │   │   ├─ CaptureWriter (writer thread) ◄──────────────── queue
 │   │   │      ├─ chunk-0001.wav + chunk-0001.idx, …, events.jsonl
 │   │   │      ├─ GapDetector ──► AudioLost
 │   │   │      └─ LevelMeter ───► LevelUpdated (20 per second)
 │   │   └─ SilenceWatchdog: the session's meter against the captured level
 │   ├─ SmtcSource ─► MonitorEvent (QPC-stamped; logged to monitor.jsonl)
 │   ├─ TrackInterpreter (pure): MonitorEvents ─► TrackEvents
 │   └─ Segmenter (pure): TrackEvents + packet timeline + audio ─► Segments
 └─ SongExporter (worker thread): Segment ─► lookup ─► name ─► LAME ─► tags ─► library
```

- **`src/TrackTap.Core`** is the engine. Everything above is in it, and so is what the app and the console share (`Hosting/`).
- **`src/TrackTap.App`** is the WPF tray app.
- **`tools/TrackTap.Cli`** is a console host for the same engine, for development and tests.
- **`tools/TestAlbum`** generates a synthetic album of tones with exactly known boundaries.
- **`tools/MakeIcon.cs`** draws the exe's icon.

**Threads:**
- **Capture thread.** It is MTA, registered with MMCSS, and does nothing but copy: one copy from the audio engine's buffer into a pooled array, then a queue add. No I/O, logging or event handlers run on it.
- **Writer thread.** It does the file I/O, level metering and lost-audio detection, and raises `LevelUpdated`, `PacketWritten` and `AudioLost`. Handlers must return quickly.
- **Controller tick.** A timer thread finds the target, starts, stops and restarts streams, and runs the watchdog. A slow tick never delays audio.
- **Recorder thread.** The media-controls handlers only stamp and queue. One thread runs the interpreter and the segmenter. It holds monitor events for 0.5 s to sort them, because SMTC delivers properties asynchronously.
- **Exporter thread.** One worker at below-normal priority encodes one song at a time.
- **GC.** `RecordingSession.Start` sets `GCLatencyMode.SustainedLowLatency` and restores the old mode on `Stop`.
- **UI thread.** It never creates Core Audio objects: Start, Stop and every scan run on the thread pool, which is MTA.

**Why the capture thread is treated so carefully:** Windows keeps only 30–40 ms of process-loopback audio for a late reader, and drops the rest without setting `DATA_DISCONTINUITY`. So lost audio can only be seen as a jump in the packets' QPC timestamps.

## Choosing the app

`Locator/AudioApps` lists the apps that have render audio sessions, by reading `IAudioSessionManager2` on every active output device.

- Sessions are grouped by executable. This process and the system sounds (PID 0) are left out.
- An app is remembered by its executable's file name, such as `Player.exe`, because process IDs change at every start.
- **The name shown** is the first of these that exists:
  1. the name the app gave its session, unless it is a resource reference (`@%SystemRoot%\…`);
  2. its package's display name, for a packaged (Store) app;
  3. the executable's file description;
  4. the file name without `.exe`.
- The executable that owns the audio session isn't always the one that shows the window. Some apps play through a helper process, and that helper is what the list shows and what is recorded.
- The app refreshes the list every 2 s while its window shows and nothing is being recorded.
- **Own interop, not NAudio.** NAudio's `AudioSessionManager` registers a session notification on every refresh and leaves its COM objects to the finalizer. The scanner declares the few Core Audio interfaces it needs and releases each object straight after use: 2,000 scans, no handle growth. `TrackTap.Cli locate --repeat 2000` checks that.
- **Nothing is kept between scans.** Windows has one device enumerator per process, and .NET gives everyone who asks for it the same wrapper: the app list, the checklist and the recorder share it.
  - So a scan makes it, uses it and gives back only its own reference, with `ReleaseComObject`. `FinalReleaseComObject` would take it from the others for good.
  - Up to 0.6.3, each scanner kept the enumerator and released it that way when it was done. After a recording ended or the checklist closed, the app list no longer updated. A recording in progress no longer noticed its app restarting.
  - The two lists and the checklist try again at their next tick after any failure. The log notes a failure once, not at every try.

### Process locator

`RecordingSession` follows the chosen executable through restarts.

- **Candidates:** running processes with the chosen file name, never the recorder itself.
- **Choice, each tick:**
  1. Keep the current target while it is alive. Identity is PID plus start time, so a reused PID isn't mistaken for the old process.
  2. Switch only if the current target has no Active session and another candidate has one.
  3. Otherwise prefer a candidate with an Active session, then one with any session, then any. The newest wins a tie.
- Process loopback works on a process that isn't playing yet, and delivers silence until it does. So the engine attaches as soon as the process exists.
- `RecordingOptions.CandidateFilter` limits which PIDs can become the target. The console's self-test uses it to follow only the players it started.

## Capture

`Capture/ProcessLoopbackStream` is ported from Microsoft's ApplicationLoopback sample: `ActivateAudioInterfaceAsync` on `VAD\Process_Loopback`, for one process tree.

- **Format:** 44.1 kHz, 16-bit stereo PCM, with `AUTOCONVERTPCM` and `SRC_DEFAULT_QUALITY`. Windows converts from the audio engine's format.
- The activation's completion handler must be agile (`IAgileObject`).
- Every packet is stamped with QPC time, so it can be lined up with the track events.
- Each stream gets a number (0, 1, 2, …) that is stored with every packet.
- **What scales the capture:** the app's volume in the Windows mixer, and the app's own volume control. The device's master volume and mute don't.

### MMCSS priority

The capture thread runs under MMCSS's "Pro Audio" task at critical priority (`AvSetMmThreadPriority`).

- A 2-hour run had one 34 ms wait while another program streamed video, against the 30–40 ms Windows keeps. So the margin is thin.
- The thread only copies packets and waits on an event, so its priority can't starve anything.
- The stream's thread description in `session.json` says whether it worked: "MMCSS Pro Audio, critical priority".

### Lost-audio detection

- Each packet should start where the stream's previous packet ended. A difference of more than 2 ms is a **timestamp jump**.
- A jump next to quiet audio (below −60 dBFS before or after it) is **benign**. That covers the normal 6–12 ms jumps when the target's stream starts or stops.
- Any other jump is **lost audio**: it is logged, counted and raised as `AudioLost`, and the song it falls in is marked.

### Silent-capture watchdog

Each tick compares the target session's meter (`IAudioMeterInformation`) with the peak captured since the last tick.

- **Rule:** the meter is above −50 dBFS while the capture stays at digital silence, for 5 ticks in a row.
- **Action:** the session raises a warning, and the host stops recording and says why.
- A muted session, or one at zero volume, explains the silence without content protection, so the message says which it is.

### A stalled capture

Process loopback delivers a packet every 10 ms even when the target is silent, or has no audio session at all. A silent `ping.exe` gave 789 packets in 7.9 s. So a running stream that delivers nothing has stalled.

- The writer counts the packets handed to it. On each tick the controller compares the count with the last tick's.
- While it doesn't move, the controller adds up the time since the last tick, at most half the stall timeout per tick. That cap keeps the long gap after sleep, and ticks that bunch up, from setting it off.
- Once the total reaches `RecordingOptions.StallTimeout` (3 s), the controller stops the stream and starts a new one.
- A stream that keeps stalling is restarted less often: after 3, 6, 12, 24, then every 48 s.

### Sleep and resume

The app notes Windows' power events in the session. On resume it asks the controller to restart the capture (`RecordingSession.RestartCapture`) and resets the silence watchdog. The old stream may be dead, or deliver only silence. A song that spans the sleep is incomplete either way.

### Retargeting and faults

| What happens | What the controller does |
|---|---|
| No candidate process | State `WaitingForTarget`; no stream |
| The target exits | Stops its stream, and waits for a candidate |
| A different target is chosen | Stops the old stream, and starts a new stream number on the new PID |
| Activation fails | Logs the error, and retries on each tick |
| The stream fails while running | Restarts it on the same PID on the next tick |
| Writing fails, or the disk is nearly full | Stops capture; state `Faulted` |

## Storage

One folder per recording session:

```
session.json        format, times, the app, streams, chunks and totals; written at start and rewritten at stop
events.jsonl        one JSON object per line: targets, streams, chunks, jumps, warnings, errors
monitor.jsonl       every media-controls event, QPC-stamped
covers/             every cover the media controls gave, with covers.jsonl
songs.jsonl         one line per song: where its MP3 went and what it holds
chunk-0001.wav      44.1 kHz, 16-bit stereo PCM, canonical 44-byte header
chunk-0001.idx      one record per packet in that chunk
```

- **Session frames** are numbered from 0 across the whole session and every stream. Nothing is inserted for lost audio or for the time between streams; the index and the events record both.
- **Chunks** roll every 10 minutes of audio (106 MB), only between packets.
- **Crash safety.** The writer updates the WAV header and flushes the index every second, so a crash loses at most the last second. The reader trusts the file's length over a stale header.
- **New chunks.** A chunk's two headers are flushed as soon as the files are created, and the reader skips a chunk whose headers haven't arrived yet. Otherwise a reader that polls during a chunk change would fail on an empty file.
- **Index record:** 40 bytes, little-endian, after a 32-byte header (`TTAPIDX1`, version, record size, first session frame).

  | Offset | Type | Field |
  |---|---|---|
  | 0 | int64 | session frame of the packet's first frame |
  | 8 | int32 | frames |
  | 12 | uint16 | `AUDCLNT_BUFFERFLAGS` (1 discontinuity, 2 silent, 4 timestamp error) |
  | 14 | uint16 | stream number |
  | 16 | int64 | the packet's QPC position (100 ns) |
  | 24 | int64 | QPC time when `GetBuffer` returned (100 ns) |
  | 32 | uint64 | device position |

- **`PacketTimeline`** maps a QPC time to a session frame by interpolating between the packets around it. It never extrapolates from the start, because the stamps jump when a stream starts or stops.

## Track names

Track names come from Windows' media controls (`Windows.Media.Control`, SMTC): the same information the volume overlay shows. An app's audio process and its media session are separate things in Windows, and nothing links them directly.

- **The setting** is `auto`, `none`, or one media session's app ID (AUMID).
- **Automatic** (`MediaSessionMatcher`) takes a media session as the recorded app's when:
  1. its app ID starts with the recorded process's package family name and `!`. That covers packaged apps, including those whose sound comes from a helper process in the same package;
  2. or its app ID, or the last `\`-separated part of it, is the executable's name with or without `.exe`.
- If several sessions match, the one that is playing wins.
- The package family is only known once the recorded process is found (`GetPackageFamilyName`), so the source chooses again when the target changes, and whenever the sessions change.
- An app whose ID says nothing about its executable isn't matched. The user can pick its session by hand.
- **Covers.** The media controls' thumbnail for each track is kept in the session, so songs can be made again offline with their covers.

## Interpreting the events

`TrackInterpreter` turns media-controls events into song-level events. The rules come from measuring a real player, and are written to hold for others.

- **A new track** is a properties event whose title or artist line differs from the current track's.
- **A duplicate** is the same properties again within 1 s. Some players send every change twice. It is ignored.
- **A restart** is the same properties again, at least 1 s after the previous event, followed within 0.5 s by a timeline reset (position under 1 s, after being 2 s or more). That covers Repeat One, and the same song twice in a row.
- **Nothing playing** is an entry without a title, or the session going away. A title without an artist is a track: a web video, a radio station.
- **Pause and resume** come from the playback status. **Duration** is the latest non-zero timeline duration.
- **Position** is used only to spot seeks. A jump ahead or back by more than 1.5 s is a seek, playing or paused. Falling behind isn't one, because the reported position can lag after a resume.
- **The first event after attaching** names the track that was already loaded. If its position was past 1.5 s, the song joined mid-song.
- **Properties that couldn't be read** change nothing.
- **The artist line.** A player that leaves the album field empty and puts "artist — album" in the artist field has the line split at the first " — ".

## Cutting rules

The media controls' track-change event came within about 5 ms of the real audio boundary at gapless changes, in the player this was measured with. So songs are cut there, and the audio around the event refines the cut. An event is applied once 2 s of audio after it is on disk, so songs finish about 2 s after they end.

1. **Boundary:** B = the frame at the event time + 5 ms, mapped through the packets' own timestamps.
2. **Onset snap:** if in the 50 ms before B a loud onset (above −40 dBFS) follows 10 ms of quiet (below −60 dBFS), both songs are cut at that onset.
3. **Tail extension:** otherwise, if the previous song's sound stops within 50 ms after B and digital silence follows, its end moves to that point.
4. **Leading near-silence:** each song's start is trimmed up to its first sample above −60 dBFS, removing at most 5 s. A player can play seconds of near-silence while it loads a track.
5. **Pauses:** the stretch from where the audio goes silent after a pause to where it returns is cut out. A pause inside a song marks it **altered**.

**The first segment.** The track that was already loaded names the recording's first segment, without a cut, if its event comes within 5 s of the first audio. Later than that, the media session appeared during the recording, and its track starts a segment of its own.

Cut precision is proven only for the player it was measured with, where a test album was cut within 13 ms. Other players may report changes later, so test one before trusting its cuts.

## Song status

A song is **complete** when all of these hold:
- its length after cutting is within 2 s of its duration;
- it neither joined mid-song nor was stopped mid-song by the recording;
- it has no seek;
- no audible audio was lost inside it;
- the capture didn't restart inside it.

A complete song whose pause was cut out is **altered**. Anything else is **incomplete**, with the reasons listed. Segments with less than 1 s of audio, or nothing above −60 dBFS, are dropped: tracks that were loaded and never played.

## Sound without track names

Audio that no track covers is scanned for sound: before the first track, after the session reports nothing, or for a whole recording of an app that reports no tracks.

- The scan reads 20 ms windows. A window above −60 dBFS is sound.
- A run of sound becomes an **untitled** recording, from 0.1 s before its first sound to 0.2 s after its last.
- 10 s of silence ends a run. Shorter silences stay inside it.
- Runs shorter than 5 s are dropped, which clears out notification sounds.
- The scan stays 2 s behind the audio, like the events, and never passes an event that hasn't been applied.
- It uses one buffer for the whole session, so it adds nothing for the garbage collector while the capture runs.
- The offline cut runs the same code, and a test checks that both give the same segments.
- Only two issues apply to an untitled recording: lost audio, and a capture restart.

## Saving songs

`Library/SongExporter` turns finished segments into MP3s on a background queue, so encoding never holds up the recorder.

- A song is encoded and tagged as a temporary file in its destination folder, then renamed to the first unused name. A crash leaves at most a temporary file, never half an MP3.
- Complete and altered songs go to the library. Incomplete songs go to `_Incomplete`, or aren't written, as the settings say. An incomplete song shorter than a set length isn't kept.
- **An untitled recording** is named `<app> yyyy-MM-dd HH.mm.ss`, the local time of its first sound.
  - It goes in a folder named after the app when the song template has folders, otherwise in the library folder itself.
  - Its only tag is that name, as the title.
  - The setting `KeepUntitled` can turn these off.
- Every song gets a line in the session's `songs.jsonl`, written or not.

### Encoder

- **LAME 3.100**, called through the project's own P/Invoke (`Mp3/LameNative.cs`) on `libmp3lame.64.dll`.
- **Settings:** 44.1 kHz in and out, joint stereo, `-q 2`. The default is constant 128 kbps. Presets run from `-V 7` to 320 kbps, and any other bitrate or VBR level works.
- **LAME tag.** The stream starts with LAME's Info or Xing frame, which holds the encoder delay and padding. Players that read it play exactly the recorded samples, so albums play gaplessly.
- **The check:** frames × 1152 − delay − padding = the input's sample count.
- At 128 kbps constant, LAME's output is about 0.45 dB quieter than its input. `-V 5` keeps the level.
- **Volume.** `QuieterDb`, 0 to 12, makes the songs that much quieter than the recording, for players that add volume of their own and cut off the peaks of loud music.
  - `lame_set_scale` does it: LAME scales the samples in floating point before it encodes, so they aren't rounded to 16 bits a second time.
  - The raw recording keeps its level. `songs.jsonl` has the value, and `mp3check` allows for it when it compares levels.

### Tags

ID3v2.3 only, written with TagLibSharp. Text is UTF-16 wherever it isn't plain ASCII.

| Frame | Field | Source |
|---|---|---|
| TIT2 | Title | The media controls |
| TPE1 | Artist | The media controls' artist field |
| TALB | Album | The media controls' album field, or the artist line's second half |
| TPE2 | Album artist | Lookup |
| TRCK | Track number/total | Lookup |
| TPOS | Disc number/total | Lookup |
| TYER | Year | Lookup |
| TCON | Genre | Lookup |
| TCMP | Compilation | Lookup |
| APIC | Front cover | The media controls' thumbnail |

**Covers** (`Tagging/CoverArt`, through WIC):
- A baseline JPEG within 600 px and 200 KB is embedded as it is.
- Anything else is scaled to fit 600 px, flattened onto white, and encoded as a JPEG.
- Progressive JPEGs are re-encoded, because some car stereos can't show them.
- A cover that won't decode is left out, and the song is still written.

### File naming

A template is text with `{field}` placeholders, where `\` separates folders.
- Fields: `title`, `artist`, `album`, `albumartist`, `track`, `tracks`, `disc`, `discs`, `year` and `genre`.
- `{track:00}` pads with zeros. `{disc}` has a value only on an album with more than one disc.
- `[...]` is left out when a field inside it is empty.
- `|` separates alternatives. The first one with all its required fields wins.

```
library:     {albumartist}\{album}\[{disc}-]{track:00} {title} | {artist}\{album}\{title} | {artist} - {title} | {title}
one folder:  {artist} - {title} | {title}
incomplete:  _Incomplete\{artist} - {title} | _Incomplete\{title}
```

- **Cleaning:** characters Windows forbids become `_`, reserved names get a trailing `_`, and each name is limited to 120 characters.
- **Length:** the whole path stays under 260 characters. The longest name is shortened first.
- **Collisions:** a name that is taken gets " (2)", " (3)" and so on. Files are never overwritten.

### Metadata lookup

Optional, and off by default. It fills in the album artist, track and disc numbers, year and genre from Apple's iTunes Search API (`Metadata/ITunesLookup`, `TrackMatcher`).

- **What it sends:** a song's title and artist line, and a storefront country, to `itunes.apple.com`. Nothing else.
- A track without an artist is never looked up. A title alone can't be matched, so it isn't sent.
- **Matching** compares names after Unicode normalization, case folding, and unifying dashes, quotes and spaces.
  - The title must be equal, or equal without bracketed extras such as "(feat. …)".
  - The album must match too, because a track number only means something on the album the song was played from.
  - No acceptable result means no match, and the song keeps the player's fields.
- **Album details:** one request per album gives every track, so an album costs about two requests in all.
- **Cache:** JSON lines on disk. Matches and albums are kept. "No match" answers expire after 7 days.
- **Rate:** at least 3.2 s between requests.

## The app

### What the user sees

- **The main window:**
  - the state, the elapsed time and the songs saved;
  - two lists: the app to record, and where its track names come from, with a sentence under them saying what will happen;
  - the track playing now, with its cover;
  - a stereo level meter, the app's volume in the Windows mixer, and where the track names come from;
  - warnings, and the bar for interrupted recordings;
  - the songs of this recording, newest first, each with a mark: Complete, Altered, Incomplete, No track, Not kept or Failed.
- **The tray icon** shows the state by its colour. Closing the window keeps the app running in the tray.
- **The icons** are one picture, `AppIcons.Emblem`: a dot on a dark disc with a light rim. The tray's and the windows' are drawn at startup in the state's colour. The exe's, `TrackTap.ico`, is the red one at 16–256 px, written by `dotnet run tools/MakeIcon.cs`; Explorer and the Start menu show it.
- **Levels** are polled at 30 Hz and everything else at 4 Hz. The engine's events are posted to the UI thread with `Dispatcher.BeginInvoke`.
- **The settings window** describes each option in at most one sentence. Longer explanations go in `README.md`, which the window links to.

### Settings

`Hosting/RecorderSettings`, kept in `%AppData%\TrackTap\settings.json`. Changes apply to the next recording.

- Missing fields take their defaults, so an older file still loads. A damaged file is set aside as `settings.json.bad`.
- The file is written beside itself first, then swapped in, so a crash can't leave half a file.
- The app to record and the track-name source are saved when they are chosen in the main window.
- **Where the songs go** (`SongsFolder`) is the library folder, except that the "All in one folder" layout can have a folder of its own (`OneFolderPath`). Empty, that is the library folder too.
- Start with Windows is kept in the registry, not in this file.

### Checklist

`Hosting/Checklist` lists the settings that keep a recording a faithful copy of what the app plays. The app shows it before the first recording.

- Most are the recorded player's own settings: crossfade, volume levelling, sound effects, streaming quality and its volume.
- Two are measured every 2 s while the checklist shows: the app's volume in the Windows mixer, and its output device's format.

### Single instance and signals

- A named mutex allows one copy per data folder.
- A second launch signals the first and exits. Plain, it asks the first to show its window. `--exit` asks it to finish saving and exit.
- `--snapshot <folder>` renders each window, filled with sample data, to PNG and exits. It checks a layout without driving the screen.
  - It also presses the buttons that close the checklist and the settings, and the song list's Delete on a sample song with no file, writes the results to `checks.txt`, and exits with 1 if one failed.
  - Those windows are opened with `Show`, so `IsCancel` alone doesn't close them: each closing button needs a `Click` handler.

### Logs

`%LocalAppData%\TrackTap\logs\app-YYYYMMDD.log`, one file a day, deleted after 30 days. It records the app starting and exiting, settings saved, each recording's start and summary, each song's outcome and file, and warnings.

## Disk space

`Hosting/DiskSpace` reads free space with `GetDiskFreeSpaceEx`, working up from a folder that doesn't exist yet to the nearest one that does.

| Drive | Refuse to start below | Warn below | Stop below |
|---|---|---|---|
| Recordings (raw audio, 10.6 MB a minute) | 500 MB | 2 GB | 300 MB |
| Library (MP3s, about 1–2.4 MB a minute) | 100 MB | — | 50 MB |

While recording, the controller calls the check every 10 s. A reason it returns puts the session in `Faulted`, and the app stops, saves the songs and shows the reason.

## Interrupted recordings

A session that ended without `Stop` has a `session.json` without a stop time. That happens after a crash, a power cut or the process being killed. Its audio is all there.

- **Finding them** (`SessionRecovery.Find`): sessions with no stop time, some audio and no `recovery.json`. Sessions that started after the app did are ignored.
- **Saving their songs** (`SessionRecovery.Recover`) cuts the whole session again offline (`Segmenting/SessionReplay`).
  - A song already in `songs.jsonl` as written or not kept is skipped. Two cuts are the same song when they overlap by at least half the shorter one.
  - The rest are saved with the current settings and the session's covers.
  - Untitled recordings are named after the app in that session's `session.json`, and dated by that session's clock.
  - `recovery.json` records what was done, so the session isn't offered again.
- **In the app,** a bar offers **Save its songs** or **Discard** at the next start.
  - A session is offered if the app named a track in it, or, when untitled recordings are kept, if it holds 5 s of audio.
  - The others are set aside without asking.

## Packaging

```
dotnet publish src/TrackTap.App -c Release -r win-x64 -o artifacts/publish/TrackTap
```

- With a runtime identifier, the app publishes self-contained, as one compressed `TrackTap.exe`. WPF can't be trimmed.
- The native libraries stay beside the exe: WPF's `*_cor3.dll` files and `libmp3lame.64.dll`. Bundled, they would be unpacked to `%TEMP%` at every start.
- `README.md`, `LICENSE.txt` and `THIRD-PARTY-NOTICES.md` go beside the exe too.
- The exe carries `TrackTap.ico`. Installing or updating tells the shell the exe and its Start menu shortcut changed, so a new icon isn't hidden behind a cached one.
- A build step writes `TrackTap.files`, the list of the build's files. The installer copies exactly these, and the uninstaller deletes exactly these.
- There is no MSIX and no signing. MSIX needs a certificate the PC trusts, and a per-user install doesn't.

### Install, update, uninstall

`Hosting/Installation` installs per user, with no administrator rights. Its folders and registry keys can be changed, so tests use a temporary folder and a throwaway key.

- **Install** copies the listed files to `%LocalAppData%\Programs\TrackTap`, creates a Start menu entry, and writes the uninstall entry under `HKCU`.
- **The offer** appears only for a published build run from outside the install folder, started without options. A published build is recognised by having no `TrackTap.dll` beside the exe.
- **Update** first asks a running copy to save its songs and exit, and waits up to a minute.
- **Uninstall** removes the entries and deletes only the listed files. It can't delete its own exe while running, so a hidden PowerShell waits for it to exit first. Songs, recordings and settings are kept.
- **Start with Windows** is the value `TrackTap` under `HKCU\…\Run`: `"<exe>" --minimized`.
- A `--data-dir` copy never installs, and never touches the Start menu or the registry.

### Self-check

`TrackTap.exe --check <report.txt>`, or the console's `check`, checks without recording everything that saving a song needs. It exits with 0 when all passed.

| Check | How |
|---|---|
| LAME | Encodes a second of tone at 128 kbps and at `-V 2`, and reads the frames back |
| Covers | WIC turns a generated image into a JPEG |
| Tags | Tags the MP3 with a cover and reads the tags back |
| SMTC | Gets the media-session manager |
| Audio sessions | Scans for apps with audio sessions, and for the chosen app |
| Folders | The settings, data, library and recordings folders are writable |

## Tests

- **Unit tests** (`tests/TrackTap.Tests`, xUnit) cover everything that doesn't need a sound card: the session scan against Windows' own audio API, the controller with a fake scanner and fake streams, the writer and reader, the interpreter and segmenter on synthetic recordings, the encoder, tagger, naming, lookup (against a fake service), settings, recovery and the installer.
- **The installer's tests** use a temporary folder and a throwaway `HKCU\Software\TrackTap-Tests` key, which they delete.
- **`TrackTap.Cli selftest`** plays test-album tracks from a child process into an output device, records it, and compares the recording with the source sample by sample. A virtual audio cable keeps it silent.
- **`TrackTap.Cli split --manifest`** checks a recorded session's cuts against the test album's real boundaries (±50 ms).
- **`TrackTap.Cli mp3check`** checks written MP3s: the LAME tag's exact length, the tags read back, and, with FFmpeg, the decoded audio against the session's.
- **`--snapshot`** renders the windows for a layout check, and checks that their closing buttons close them and that the song list's Delete works.

### The test album

`tools/TestAlbum` generates synthetic tracks at 44.1 kHz, 16-bit stereo, with FFmpeg doing the encoding.
- It saves them as ALAC `.m4a` files with distinct title, artist, album and track tags, so a player shows real metadata. It checks that each file decodes back to the identical samples. `--format aac` makes 256 kbps AAC instead.
- It writes a manifest with exact sample counts and click positions.
- Each track has a one-sample click at its first sample (+0.9) and at the last sample of its tone (−0.9).
- To test a player, import tracks 1–7 into it as local files, record it playing them in order, then run `split --manifest` on the session.

| # | Title | Content | Tests |
|---|---|---|---|
| 1 | Tone A | 30 s, 440 Hz at −12 dBFS, then 2 s of silence | basic cut, level |
| 2 | Tone B | 30 s, 660 Hz, no trailing silence | gapless cut into 3 |
| 3 | Tone C | 30 s, 880 Hz, starts immediately | gapless cut |
| 4 | Short | 5 s, 1 kHz | very short songs |
| 5 | Quiet Middle | 30 s, 550 Hz, with 3 s at −70 dBFS in the middle | no false cut on quiet passages |
| 6 | Sweep | 60 s log sweep from 20 Hz to 20 kHz at −18 dBFS, faded out over the last 100 ms | resampling and filtering |
| 7 | Tone A (on a different album) | 20 s, 330 Hz, then 2 s of silence; same title as track 1 | duplicate titles |
| 8 | Long | 20 minutes of pink noise at −20 dBFS | drift and dropouts |
