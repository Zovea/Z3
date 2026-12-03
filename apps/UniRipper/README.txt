UniRipper - User Guide
======================

UniRipper is a Windows media helper that downloads web media, remuxes local video, creates instrumentals, and separates stems. Personal settings and runtime data stay outside this folder, in %LOCALAPPDATA%\UniRipper.

Core Entry Points
-----------------

From this folder:

    .\uniripper.cmd <command> [input] [flags]

Or directly:

    powershell -NoProfile -ExecutionPolicy Bypass -File ".\UniRipper.ps1" <command> [input] [flags]

Useful help:

    .\uniripper.cmd help
    .\uniripper.cmd doctor
    .\uniripper.cmd discover "Artist - Song Title"
    .\uniremux.ps1 -Help

Runtime Requirements
--------------------

- `yt-dlp.exe`, `ffmpeg.exe`, and `ffprobe.exe` must be available through the configured Tools folder.
- Current YouTube extraction may require a JavaScript runtime. UniRipper prefers bundled `tools\deno\deno.exe`, then PATH `deno`/`node`/`bun`, and passes `--js-runtimes RUNTIME:PATH` to yt-dlp.
- Stem separation uses `tools\Demucs\python\python.exe` beneath this app folder by default.

Commands
--------

    rip <url|file|query>                    Download video/audio. Default mode is MP4 video.
    mp4 <url|file|query>                    MP4/video intent.
    mp3 <url|file|query>                    Download or extract audio to MP3.
    audio <url|file|query>                  Alias for mp3.
    stem <url|file|query> [stems...]        Separate stems. Stems: vocals, drums, bass, instruments/other.
    instrumental <url|file|query>           Strip vocals and create an instrumental MP3.
    vocals|drums|bass|instruments <input>   Shortcut for one stem.
    remux <file>                            Remux/transcode local video.

Input Forms
-----------

UniRipper accepts:

- Direct URLs, for example `https://www.youtube.com/watch?v=...`
- Local media paths, for example `%USERPROFILE%\Music\song.mp3`
- Plain search text, for example `Artist - Song Title`
- Explicit search prefixes: `query:`, `search:`, `song:`, `track:`, `album:`, `lp:`
- Raw yt-dlp search specs such as `ytsearch1:Artist Song`
- Browser protocol URLs such as `unirip://mp4/<encoded-url>`

Browser Bookmarklets
--------------------

Create bookmarks with these URL values:

MP4/video:

    javascript:location.href='unirip://mp4/'+encodeURIComponent(location.href)

MP3/audio:

    javascript:location.href='unirip://audio/'+encodeURIComponent(location.href)

Instrumental:

    javascript:location.href='unirip://instrumental/'+encodeURIComponent(location.href)

Specific stems:

    javascript:location.href='unirip://stem/'+encodeURIComponent(location.href)+'?stems=vocals,drums'

Bookmarks need the `unirip://` link type from Manage-Integrations (see START-HERE.md). They go to the folder that was installed last.

Flags
-----

    -Audio                 Extract audio only in UniRip.
    -OutputPath <folder>   Override the final output folder for this run only.
    -NoOpen                Batch/no-folder-spam mode. Do not open or focus output folders.
                          Normal reveals try to reuse an already-open output folder window.

Examples
--------

Download MP4:

    .\uniripper.cmd mp4 "https://www.youtube.com/watch?v=VIDEO_ID"

Download MP3 from a URL:

    .\uniripper.cmd audio "https://www.youtube.com/watch?v=VIDEO_ID"

Download MP3 from search text:

    .\uniripper.cmd audio "Artist - Song Title"

Create an instrumental from search text:

    .\uniripper.cmd instrumental "Artist - Song Title"

Rip all stems from a local file without opening Explorer:

    .\uniripper.cmd stem "%USERPROFILE%\Music\song.mp3" 1 -NoOpen

Rip only vocals and drums from search text:

    .\uniripper.cmd stem "Artist - Song Title" vocals drums -NoOpen

Remux a local video:

    .\uniripper.cmd remux "%USERPROFILE%\Videos\clip.mkv"

Override output for one run:

    .\uniripper.cmd audio "Artist - Song Title" -OutputPath "%USERPROFILE%\Desktop\UniRipper"

Inspect recent jobs and one complete job record:

    .\uniripper.cmd jobs
    .\uniripper.cmd job <id-or-prefix>

Show or change user-facing behavior:

    .\uniripper.cmd settings
    .\uniripper.cmd settings open-folder on
    .\uniripper.cmd settings hold-on-error on

Configuration and Runtime Data
------------------------------

Run `uniripper config` to open `%LOCALAPPDATA%\UniRipper\config.json`. Safe defaults use standard user folders; edit the personal config to choose other destinations. Logs, history, jobs, cache, temp, and state live beside that config, never in this app folder. `uniripper settings` handles the common open-folder and hold-on-error toggles without requiring manual JSON edits.

Every request gets a job ID; `uniripper.cmd jobs` lists them. Saved job records leave out the query part of signed links. A finished job's window closes; a failed one stays open when `hold-on-error` is on.

Instrumental mode separates vocals with Demucs, cleans leftover vocals out of the rest, and saves it as an MP3.

Right-Click Menu and Link Type
------------------------------

`install\Manage-Integrations.ps1` adds them for the current user only, under `HKCU\Software\Classes`, from the list in `install\integrations.json`.

    powershell -NoProfile -ExecutionPolicy Bypass -File ".\install\Manage-Integrations.ps1" -Action Install
    powershell -NoProfile -ExecutionPolicy Bypass -File ".\install\Manage-Integrations.ps1" -Action Status
    powershell -NoProfile -ExecutionPolicy Bypass -File ".\install\Manage-Integrations.ps1" -Action Uninstall

It adds the `unirip://` link type, the `uniripper` command on your user PATH, and a `UniRipper` right-click menu on seven audio and eight video file types. Audio offers Make Instrumental and Rip Stems; video adds Remux. Installing again replaces UniRipper's own entries.

Limits
------

- Playlists are not downloaded; each link saves one item.
- For an important stem job, download first, then run `stem` on the downloaded file.
