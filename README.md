# Z3

Z3 is a list of features attached to one Bun runtime. I make small tools for the things I do every day and use them with agents: save audio from a link, pull a video's transcript, search it, cut a clip, keep a note inside a screenshot, and send sound to my speakers. Here they live in one repo. You can run them all from one executable, or build and change any one of them on its own. This probably isn't the ideal way to build software. It is a feasible way to build around, and each project keeps the history of why it ended up the way it is.

## What it does

The way I use these is to tell an agent what I want, and the agent runs the command. You can run the same commands yourself, or pick them from the menu.

| Feature | What I tell an agent | Command |
| --- | --- | --- |
| Save audio or video from a link | "Go get this song off YouTube as an MP3." | `Z3.exe ripper mp3 <link>` or `Z3.exe ripper video <link>` |
| Pull a YouTube video's captions into a local library | "Dump the transcript for this video." | `Z3.exe library import <YouTube link>`, or `library captions <YouTube link> <file.vtt>` for a caption file you already saved |
| Write a readable transcript | "Make me a guide from that video." The agent works from the transcript Z3 writes. | `Z3.exe library readable <video id>` |
| Find words in the library. Each match comes back with a time and a link that opens the video at that moment. | | `Z3.exe library search <words>` |
| List the media in a folder | | `Z3.exe media list [folder]` |
| Cut a clip | | `Z3.exe clipper cut <video> <start seconds> <end seconds> <new.mp4>`, or `clipper open` for the editor |
| Keep a note inside a PNG | The note travels with the picture. | `Z3.exe noteshot annotate <png> <new.png> <note>`, `noteshot read <png>`, `noteshot capture <new.png> [note]` |
| Open the speaker mixer, or read what it's doing | | `Z3.exe speakerblast open`, `speakerblast state` |
| List the files in a folder | | `Z3.exe navigator files [folder]` |

Run `Z3.exe help` for the full list. Open Z3.exe with no arguments for the menu.

## What runs where

The goal is for everything to run out of the one executable once it's built. Today Bun runs the menu, the transcript library, media listing, MP3 and video saving, clip cutting, PNG notes, file listing and reading the mixer's state. Some parts still run beside it:

- The clip editor is UniClipper's Electron app. Z3 opens it in its own window.
- The SpeakerBlast mixer is a C# Windows app. Z3 opens it and reads its state over its local control pipe.
- NoteShot's region capture runs a PowerShell script.
- UniRipper's full portable commands, including splitting a song into stems, run its original PowerShell app.
- FFmpeg, yt-dlp and Demucs are bundled tools that Z3 calls.

## Open it

Download **Z3.exe** from [Releases](https://github.com/Zovea/Z3/releases). Put it in any folder and double-click it. **Z3-full.exe** adds the SpeakerBlast mixer and UniRipper's full portable commands, including stems.

The first time you choose a feature that uses a native tool, Z3 unpacks that tool into your Windows profile. The library and settings also belong to your profile. Moving the executable leaves your library in place. Set `PORTABLE_TOOLS_DATA` to choose another data folder. A source ZIP from GitHub contains the project files for developers.

To try the commands, put Z3.exe, a video and a PNG in one folder and open Command Prompt there:

```text
Z3.exe clipper cut "video.mp4" 2 4 "clip.mp4"
Z3.exe media list "."
Z3.exe library search "your words"
Z3.exe noteshot read "screenshot.png"
```

The first line saves seconds 2 through 4 as a new video. The search only finds captions you've already imported.

## Why it's built this way

Each project keeps its history: what I asked for, what went wrong and what changed. That's the part worth pointing an agent at. You can ask it about a choice and get an answer from what actually happened instead of a guess.

- [Why the clip editor moved from Tauri to Electron](DECISIONS.md#window)
- [Why cuts are re-encoded instead of copied](DECISIONS.md#cut)
- [Why UniRipper shows the downloader's progress and errors](DECISIONS.md#progress). My complaint at the time was “it was just flickering when pointed at a vod which isn't helpful”.
- [What goes in the download](DECISIONS.md#sharing)
- [Which parts could share Bun](DECISIONS.md#bun)

UniClipper and UniRipper also keep the guide from their original portable repos, notes for your agent on how each app is built, and a history of what changed. The guides describe the standalone apps. [UniRipper's guide](apps/UniRipper/START-HERE.md) · [UniRipper's agent notes](apps/UniRipper/FOR-YOUR-AGENT.md) · [UniRipper's history](apps/UniRipper/HISTORY.md) · [UniClipper's guide](apps/UniClipper/START-HERE.md) · [UniClipper's agent notes](apps/UniClipper/FOR-YOUR-AGENT.md) · [UniClipper's history](apps/UniClipper/HISTORY.md)

## Work on one project

| Folder | What a change there affects |
| --- | --- |
| [TranscriptLib](apps/TranscriptLib) | Caption import, search and readable transcripts |
| [UniClipper](apps/UniClipper) | Preview, cuts and export |
| [UniRipper](apps/UniRipper) | Whole recordings, media listing, MP3 and stems |
| [NoteShot](apps/NoteShot) | Region capture and notes stored in PNGs |
| [Navigator](apps/Navigator) | The menu and local file listing |
| [SpeakerBlast](apps/SpeakerBlast) | Windows playback, routing and mixer state |

To try a different idea, copy or fork the repo and start in the folder that owns the job. A caption search option belongs in TranscriptLib. A different way to cut a video belongs in UniClipper. Each folder has an entry point you can run independently. The root `main.ts` connects those entry points to the menu. To share a change back, fork the repo, put one change on its own branch, and open a pull request that says what you tried, what the reviewer should open, and what result you saw. The [project list](PROJECTS.md) shows what ships and which projects are still developed on their own.

## Run from source

With Bun installed, run `bun main.ts` for the menu. A source-only checkout can list local media, import local VTT captions, search a library, and read or write PNG notes. For example, change into `apps/TranscriptLib` and run `bun index.ts list` to use that project alone. Screenshots require Windows. Native actions in the combined program use the packaged assets.

To rebuild the download from your fork, run the matching release executable with `build-assets assets` from the source folder. This copies the embedded native packages into that folder. Use a clean assets folder so no existing packages are overwritten. Then run `bun build/rebuild.ts` or `bun build/rebuild.ts --full`. The result goes in `dist`. A change to a native app also needs a new native package. Use UniClipper's [build guide](apps/UniClipper/FOR-YOUR-AGENT.md) or SpeakerBlast's `build.ps1`. The root `build/pack.ps1` accepts the built clipper folder, the portable ripper ZIP and the built mixer folder, packages them and builds the executable.

On December 3, a copy of the Windows executable running in a new folder with no Bun on the command path imported local captions, found a phrase at 0:03, exported two seconds of a video, and listed that new clip without restarting. A separate check wrote and read back a Unicode note in a PNG. Testing used local sample files. Audio playback on physical speakers and a live region capture are unverified in this distribution.

The original public versions of [UniClipper](https://github.com/Zovea/UniClipper-Portable/tree/d6141d4619638338673b28982f85c378d125579e) and [UniRipper](https://github.com/Zovea/UniRipper-Portable/tree/9a7f573c63533779de839913e1bcb649765d72b7) remain available independently.
