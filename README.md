# TrackTap

TrackTap is a Windows app that records the sound of one app, splits it into tracks, and saves each track as a tagged MP3.

You pick the app from a list of those that are making sound. If it reports what it plays to Windows' media controls, each track gets its own file, with its title, artist, album and cover. If it doesn't, its sound is saved as dated recordings.

## A recorder, not a downloader

TrackTap records what your computer already plays, in real time, through Windows' own per-app capture (WASAPI process loopback). It works the way a screen recorder's app-audio capture does.

- It downloads nothing and speaks no streaming protocol.
- It decrypts nothing, and reads none of the recorded app's files.
- It doesn't inject into, patch or debug the recorded app.
- It never plays faster than real time: an hour of music takes an hour to record.
- If Windows hands it silence while the app is playing, it stops and tells you. That can mean the app protects its audio, and TrackTap doesn't try to get around it.

**Terms and consent are yours to check.**
- Recording a streaming service can break that service's terms, even for your own use, and the service may act on your account. Whether a private copy is lawful depends on where you live.
- Recording a call can need the consent of everyone on it.
- TrackTap has no way to upload or share recordings. Keep them for your own use.

None of this is legal advice.

## Privacy

Nothing leaves your PC unless you turn on the metadata lookup.
- The lookup is off by default. Turned on, it sends each song's title and artist to Apple's iTunes Search API, to get the album artist, track number, year and genre. "Metadata lookup" below has the details.
- There are no accounts, no usage statistics and no crash reports.

## Installing it

You need Windows 11. TrackTap may work on Windows 10 version 2004 or later, which has the capture API, but it hasn't been tested there.

**From a published build** (the `TrackTap` folder; unzip it first if it came as a zip, because the exe needs the files beside it):
- Run `TrackTap.exe`. It offers to install itself for your Windows account, in `%LocalAppData%\Programs\TrackTap`, with a Start menu entry. It needs no administrator rights and no .NET.
- Choose **No** to run it from where it is instead.
- **To update,** run a newer build's `TrackTap.exe` and choose **Yes**. A running copy is closed first: if it is recording, it stops and saves its songs.
- **To uninstall,** go to Settings › Apps › Installed apps › TrackTap › Uninstall. Your songs, recordings and settings are kept ("Where files go" says where), so delete those folders yourself if you don't want them.

The build isn't signed, so Windows may warn you the first time you run it.

**Building it yourself** needs the .NET 10 SDK. From the repository's folder:

```powershell
dotnet build
```

Then start `src\TrackTap.App\bin\Debug\net10.0-windows10.0.19041.0\TrackTap.exe`, or run `dotnet run --project src/TrackTap.App`. A build made this way never offers to install itself.

To make a published build, publish into an empty folder:

```powershell
dotnet publish src/TrackTap.App -c Release -r win-x64 -o artifacts\publish\TrackTap
```

The folder then holds `TrackTap.exe`, the native libraries it needs, this README, the license and notices, and `TrackTap.files`, the list of those files that the installer copies.

## Using it

1. **Choose the app** in the **Record** list. An app appears there once it has played a sound, so play something in it first. Your choice is remembered.
2. **Leave Track names on Automatic,** unless the line under the lists says the app isn't reporting tracks (see "Track names" below).
3. Press **Start recording**, then play something in the app.

- The window shows the track playing now, a level meter, and each song once it has been cut and saved, a couple of seconds after it ends. Double-click a saved song to play it. Right-click it to show it in its folder or to delete it: **Delete** (or the Delete key) asks first, then moves the MP3 to the Recycle Bin.
- Closing the window keeps TrackTap running, and recording, in the system tray. Double-click the tray icon to bring the window back.
- To quit, right-click the tray icon and choose **Exit**. If a recording is running, it asks first, then saves the last songs.
- TrackTap records only the app you chose. Other apps' sounds, and Windows' own, aren't in the recording.

**Command-line options:**
- `--minimized` starts in the tray.
- `--start` starts recording at once.
- `--exit` asks the running copy to save its songs and quit.
- `--data-dir <folder>` keeps settings, logs, recordings and the library under one folder. Such a copy never installs, or touches the Start menu or the registry.
- `--check <report.txt>` checks, without recording, everything saving a song needs: the MP3 encoder, tags, cover art, Windows' media controls, the audio-session scan and the folders. It writes a report and exits with 0 if all passed.
- `--install` installs without asking; `--uninstall` uninstalls. With `--quiet` too, neither asks or reports anything.

## Track names

TrackTap learns what is playing from Windows' media controls: the same information Windows shows when you press a volume or media key. An app that appears there, with its title and artist, can have its sound split into tracks.

- **Automatic** uses the chosen app's own entry in the media controls. The line under the lists says which entry that is, and what it shows now.
- **A named entry** uses that one, whatever app you record. Pick it when Automatic finds nothing: some apps, some web browsers among them, don't name themselves in a way that can be matched.
- **None** turns track names off.

**How good the cuts are depends on the app.** TrackTap cuts where the app says the track changed, then refines the cut from the audio. With the player it was developed against, cuts on a test album landed within 13 ms. An app that reports changes late will be cut late, so check a few songs before you rely on a new app.

**Without track names,** TrackTap saves the app's sound as dated recordings:
- a recording starts with the first sound, and ends when the app has been silent for 10 seconds;
- sounds shorter than 5 seconds are dropped;
- each file is named after the app and the time, such as `Player 2026-12-13 20.15.02.mp3`, in a folder named after the app.

That also happens to sound that comes before the first track, or after the app stops reporting one.

## Before the first recording

The first time you press Start, TrackTap shows a checklist of settings that keep each recording a faithful copy of what the app plays. Most are the app's own settings, and it may name them differently or not have them.
- **Crossfade:** off. It overlaps songs, so they can't be split cleanly.
- **Volume levelling (normalization):** off, to keep each song's own level.
- **Equalizer and sound effects:** off. They change the audio.
- **Streaming quality:** high. A recording can't be better than what the app plays. Rates above 44.1 kHz gain nothing, because TrackTap records at 44.1 kHz.
- **The app's own volume:** maximum.
- **The Windows volume mixer:** set the app to 100%, because both volumes scale the recording. TrackTap measures the mixer volume and shows it.
- **The output device:** 44.1 kHz is best. At another rate, Windows converts the app's audio to that rate and back. TrackTap shows the device and its rate.
- **Speakers:** the speakers' own volume and mute don't matter, so you can record silently.

The **Checklist** button shows it again at any time.

## Settings

Settings apply from the next recording. They are kept in `%AppData%\TrackTap\settings.json`.

### Library folder

Where the MP3s go. The default is `Music\TrackTap` in your user folder.

### Audio quality

| Preset | Encoding | Typical bitrate | Size a minute | Good for |
|---|---|---|---|---|
| Small | VBR `-V 7` | about 100 kbps | 0.75 MB | Speech, or many songs on a small player |
| Standard (default) | 128 kbps constant | 128 kbps | 0.96 MB | Anything; plays everywhere |
| Efficient | VBR `-V 5` | about 130 kbps | 0.98 MB | Standard's size, usually better sound |
| High | VBR `-V 2` | about 190 kbps | 1.43 MB | Transparent for most music |
| High, constant | 192 kbps constant | 192 kbps | 1.44 MB | Players that mishandle variable bitrate |
| Very high | VBR `-V 0` | about 245 kbps | 1.84 MB | LAME's best variable bitrate |
| Maximum | 320 kbps constant | 320 kbps | 2.40 MB | The largest, most faithful files |

- **Custom** allows any constant bitrate from 32 to 320 kbps, or any VBR level from `-V 0` (largest) to `-V 9` (smallest).
- **Limits:** MP3 can't go above 320 kbps. Below 32 kbps it would need a lower sample rate, which suits speech, not music.
- **The source sets the ceiling:** a streaming app's own stream is often AAC at about 256 kbps. A higher MP3 bitrate loses less of that stream, but can't be better than it.
- **Variable bitrate (VBR)** spends bits where the music needs them, so sizes vary from song to song. On one recorded song, `-V 2` came out at 171 kbps and `-V 0` at 256 kbps.
- **Level:**
  - Constant 128 kbps comes out about 0.45 dB quieter than the source, because LAME's encoder rounds slightly down at that rate.
  - Constant 192 kbps comes out about 0.3 dB quieter.
  - Constant 320 kbps and the VBR presets keep the source's level.
  - "Volume" below can make the songs quieter still.
- **Older players:** some old car stereos show the wrong length for VBR files, or seek badly in them. A constant bitrate avoids that.

Every MP3 records the encoder's delay and padding (in its LAME tag), so players that read it play each song at exactly its recorded length. Albums then play gaplessly.

### Volume

Songs are saved at the level they were recorded. You can make them 3, 6, 9 or 12 dB quieter instead.

- **When that helps:** a lot of music is mastered right up to the loudest level a file can hold. If a player then adds volume of its own, with an equalizer for example, the peaks are cut off, and loud songs sound harsh. Quieter files leave room for it.
- **How much:** as many dB as the player adds. If you don't know, try 6, then 9 if it still sounds harsh.
- **What it changes:** only the volume, so turn the player up to hear the songs as loud as before. The encoder lowers it as it makes the MP3, so the sound isn't rounded a second time, and the raw recording keeps its level.

### File names

- **In artist and album folders** (the default):
  - With the metadata lookup, songs go to `Album Artist\Album\03 Title.mp3`, with a disc number on multi-disc albums: `2-05 Title.mp3`.
  - Without the lookup there's no album artist or track number, so songs go to `Artist\Album\Title.mp3`.
  - Without an album, they go to `Artist - Title.mp3`. With a title only, as for a web video, the file is `Title.mp3`.
- **All in one folder:** every song goes straight into one folder as `Artist - Title.mp3`, with all the artists the app shows.
  - The box beside the option sets that folder: type a path, or choose one with **Browse**.
  - Left empty, it is the library folder, which the box shows in grey.
  - The folder is used only with this option. Incomplete songs (`_Incomplete`) and recordings without track names go under it too.
- **Custom template:** the name is built from fields in braces.
  - The fields are `{title}`, `{artist}`, `{album}`, `{albumartist}`, `{track}`, `{tracks}`, `{disc}`, `{discs}`, `{year}` and `{genre}`.
  - `{track:00}` pads a number with zeros.
  - `{disc}` has a value only on albums with more than one disc.
  - Text in `[ ]` is left out when a field inside it is empty.
  - `|` separates alternatives; the first whose fields all have values is used.
  - `\` separates folders.
  - The default, for example, is `{albumartist}\{album}\[{disc}-]{track:00} {title} | {artist}\{album}\{title} | {artist} - {title} | {title}`.
  - If none of a template's alternatives has all its fields, the song is named as the default layout would name it. A template using `{track}` without the metadata lookup, for example, falls back to the default.

**How names are kept safe:**
- Characters Windows doesn't allow in names (`< > : " / \ | ? *`) become `_`, so "AC/DC" can't create a folder.
- Names Windows reserves, such as `CON`, get an `_` added.
- Long names are shortened, so the whole path stays under 260 characters.
- A name that's already taken gets " (2)", " (3)" and so on, so nothing is overwritten. Each Repeat One loop, for example, becomes its own file.

In every layout, incomplete songs go to the `_Incomplete` folder (see below).

### Incomplete songs

A song is **incomplete** when it wasn't recorded whole:
- recording joined it mid-song, or stopped before it ended;
- it was skipped, so it's shorter than the song;
- it stalled, so it's longer than the song;
- you jumped within it;
- some audio was lost, or the capture restarted;
- the app gave no length for it.

A song you paused counts as whole: the pause is cut out, and it is marked **altered** instead.

Incomplete songs are kept in `_Incomplete` if they're at least the length you set (30 seconds by default), so the fragments left by skipping through songs don't pile up. You can also choose not to keep them at all.

### Sound without track names

Ticked (the default), sound the app named no track for is kept as dated recordings, as "Track names" above describes. They are marked **No track** in the list.
- They go in a folder named after the app. With "All in one folder", they go in that one folder itself.
- Unticked, that sound isn't saved. It is still listed, as **Not kept**.

### Metadata lookup

An app gives only a song's title, artist and album. The lookup fills in the album artist, track and disc numbers, year and genre from Apple's iTunes Search API, so albums sort and group properly in players.

- **What it sends:** each song's title and artist line, and the storefront, to `itunes.apple.com`. The request carries no account or personal details, but it does tell Apple which songs were looked up from your address.
- **What it never sends:** a track that has no artist, such as a web video's title, and sound without track names.
- **Why it's off by default:** it sends what you play to a third party, and Apple's terms for the Search API are written for websites that promote its store, not for tagging files.
- **Which entry it accepts:** only one on the same album. A track number from a compilation or another edition would be wrong for your copy. A song the catalogue doesn't have, or names differently, keeps the tags the app gave.
- **Rate and cache:** it makes at most one request every 3.2 seconds. Answers are cached in `%LocalAppData%\TrackTap\lookup-cache`, so an album usually takes two requests in all.
- **Storefront:** the country codes of the stores to search, such as `us`, or `us, jp` to try both. It defaults to your Windows region.

### Raw recordings

While recording, TrackTap writes the raw audio to the recordings folder (`%LocalAppData%\TrackTap\sessions` by default), at about 10.6 MB a minute.
- Once every song of a recording is saved, the raw audio is deleted, unless you choose to keep it.
- It is always kept if a song couldn't be saved, or the capture reported an error, so nothing is lost.
- You only need it to cut a recording again, with the console's `split` command.

The recording's small files stay either way: its event logs, its list of songs and its cover art.

### Start with Windows

Ticked, TrackTap starts in the tray when you sign in to Windows. It doesn't record until you press Start. The setting starts the copy you set it from, and the installer moves it to the installed copy. It is a value named `TrackTap` under `HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run`.

## When recording stops by itself

- **Silent capture:** if Windows hands TrackTap silence while the app is playing, TrackTap stops recording and tells you. That can mean the app protects its audio, and TrackTap doesn't try to get around it.
- **A full disk:**
  - Recording doesn't start with less than 500 MB free where recordings go, or 100 MB where the library is.
  - With less than 2 GB free, the window says how many minutes of recording that leaves.
  - While recording, TrackTap checks every 10 seconds. It stops by itself when less than 300 MB is left for the recording, or 50 MB for the library, and saves the songs finished so far.
- **A capture failure,** such as the disk failing, also stops the recording. The songs finished before it are kept.

What TrackTap recovers from by itself:
- **If the app closes,** TrackTap waits for it, and picks up its audio again once it plays.
- **Sleep:** when the PC wakes, TrackTap restarts its capture. A song that was playing when the PC went to sleep is incomplete.
- **A capture that goes quiet:** Windows normally delivers audio every 10 ms, even silence. If nothing arrives for 3 seconds, TrackTap restarts the capture, and the song it falls in is marked incomplete.

## If TrackTap stops while recording

If TrackTap, or Windows, stops while a recording is running, the raw audio recorded until then is still on disk. That happens after a crash, a power cut, or ending TrackTap in Task Manager.
- The next time TrackTap starts, it shows a bar: **Save its songs** or **Discard**.
- **Save its songs** cuts the recording into songs again, as it would have live, and saves the ones that weren't saved before it stopped. It uses the current settings. The song that was playing when it stopped is incomplete.
- **Discard** gives up on those songs and deletes the raw audio (unless you keep raw recordings).
- Until you choose, the bar comes back at each start. A recording with nothing worth saving is set aside without asking.

## Where files go

| What | Where |
|---|---|
| TrackTap, when installed | `%LocalAppData%\Programs\TrackTap` |
| Your MP3s | The library folder (`Music\TrackTap` by default), or the folder set for "All in one folder" |
| Settings | `%AppData%\TrackTap\settings.json` |
| Logs | `%LocalAppData%\TrackTap\logs`, one file a day, deleted after 30 days |
| Recordings in progress, and kept raw audio | `%LocalAppData%\TrackTap\sessions` |
| The lookup's cache | `%LocalAppData%\TrackTap\lookup-cache` |

## For developers

- `docs/architecture.md` explains how it works and why.
- `CLAUDE.md` lists the code's layout and the commands.
- The console host, `tools/TrackTap.Cli`, runs the same engine without the window. Run it with no command to list its commands; `apps` shows what the two lists in the window would offer.
- `dotnet test` runs the unit tests, which need no sound card.

## License

TrackTap is under the MIT License; see `LICENSE`. It uses LAME and TagLibSharp, which are under the LGPL, and other software listed in `THIRD-PARTY-NOTICES.md`.
