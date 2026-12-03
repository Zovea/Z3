# Z3

Z3 brings independent tools into one portable Windows program. Start with a recording: find it in your media library, search its captions, and cut the part you want to share. Each tool has its own folder, and Z3 runs the shared commands in one Bun process.

## Open it

Download **Z3.exe** from [Releases](https://github.com/Zovea/Z3/releases). Put it in any folder and double-click it. The menu can open the original UniClipper editor, export a clip, import or search captions, and work with notes inside PNG pictures. The download includes Bun and the media tools. Windows users can also choose **Z3-full.exe** for the SpeakerBlast mixer and UniRipper's full portable commands, including stems.

The first time you choose a feature that uses a native tool, Z3 unpacks that tool into your Windows profile. The library and settings also belong to your profile. Moving the executable leaves your library in place. Set `PORTABLE_TOOLS_DATA` to choose another data folder. A source ZIP from GitHub contains the project files for developers.

## Use it with an agent

Ask: “I have a video from rehearsal. Show me how to keep seconds 2 through 4, then show me the library command that finds the new file.” The menu and command line use the same functions.

```text
Z3.exe media list "C:\My Recordings"
Z3.exe clipper cut "C:\My Recordings\rehearsal.mp4" 2 4 "C:\My Recordings\drum-fill.mp4"
Z3.exe library search "count silently"
Z3.exe noteshot read "C:\My Pictures\take.png"
```

A person who wants to see and adjust the cut can choose **Open the UniClipper editor** instead. The [decision notes](DECISIONS.md) explain why the editor kept its own window and what happened when it tried to make faster cuts.

## Work on one project

| Folder | What a change there affects |
| --- | --- |
| [TranscriptLib](apps/TranscriptLib) | Caption import, search and readable transcripts |
| [UniClipper](apps/UniClipper) | Preview, cuts and export |
| [UniRipper](apps/UniRipper) | Whole recordings, media listing, MP3 and stems |
| [NoteShot](apps/NoteShot) | Region capture and notes stored in PNGs |
| [Navigator](apps/Navigator) | The menu and local file listing |
| [SpeakerBlast](apps/SpeakerBlast) | Windows playback, routing and mixer state |

Fork the repo, change the folder you care about, and open a pull request describing the behavior you want. For example, a new caption search option belongs under `apps/TranscriptLib` and a different local encoding choice belongs under `apps/UniClipper`. Each app exposes its own entry point. The root `main.ts` connects them. The [project list](PROJECTS.md) explains what already runs together and which Dev 2 and D-local projects would be useful next.

## Run from source

With Bun installed, run `bun main.ts` for the menu. A source-only checkout can list local media, import local VTT captions, search a library, and read or write PNG notes. For example, change into `apps/TranscriptLib` and run `bun index.ts list` to use that project alone. Screenshots require Windows. Native actions in the combined program use the packaged assets.

To rebuild the download from your fork, run the matching release executable with `build-assets assets` from the source folder. This copies the embedded native packages into that folder. Use a clean assets folder so no existing packages are overwritten. Then run `bun build/rebuild.ts` or `bun build/rebuild.ts --full`. The result goes in `dist`. A change to a native app also needs a new native package. Use UniClipper's [build guide](apps/UniClipper/FOR-YOUR-AGENT.md) or SpeakerBlast's `build.ps1`. The root `build/pack.ps1` accepts the built clipper folder, the portable ripper ZIP and the built mixer folder, packages them and builds the executable.

On December 3, a copy of the Windows executable running in a new folder with no Bun on the command path imported local captions, found a phrase at 0:03, exported two seconds of a video, and listed that new clip without restarting. A separate check wrote and read back a Unicode note in a PNG. Testing used local sample files. Audio playback on physical speakers and a live region capture are unverified in this distribution.

The original public versions of [UniClipper](https://github.com/Zovea/UniClipper-Portable/tree/d6141d4619638338673b28982f85c378d125579e) and [UniRipper](https://github.com/Zovea/UniRipper-Portable/tree/9a7f573c63533779de839913e1bcb649765d72b7) remain available independently.
