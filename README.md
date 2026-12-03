# Z3

I put these tools in one repo so I could send a friend one link. Say your rehearsal video is online. From one Windows menu you can save the whole recording as an MP3 or open the clip editor and keep just the two bars before the drums come in. Bun is the JavaScript runtime packed inside the download. It runs the menu and calls each tool. The clip editor has its own window, and FFmpeg does the video encoding. If you only want one of those ideas, its source and history are here to take apart.

## What can I do with it?

| What you want to do | Where to start | In Z3.exe or Z3-full.exe? |
| --- | --- | --- |
| Find the moment somebody said “bring the keys back” in a YouTube video. | Import that video's captions in **TranscriptLib**, or a saved `.vtt` caption file for it, then search for the words. Each match gives the time and a link that opens the video at that moment. | Both. |
| Save a recording, or cut a piece for somebody to hear. | **UniRipper** saves a recording from a link as an MP3 from the menu, or as a video with `Z3.exe ripper video <link>`. **UniClipper** lets you mark the start and end, saves the clip, and opens the folder that holds it. | Both. Z3-full.exe also splits a song into parts such as vocals and drums. |
| Show a collaborator the mixer setting you changed. | **NoteShot** saves a comment inside a PNG. Send the picture and the note travels with it. | Both include notes and Windows screen capture. Writing and reading a note in an existing PNG passed the release check. Capturing a new region still needs a live check. |
| See which speakers a mix is going to. | Open **SpeakerBlast** to choose outputs and levels. With the mixer already open, an agent can read its current state. | Only Z3-full.exe includes the mixer. Listening through physical speakers still needs a live check in this release. |

**Navigator** draws the menu and lists the files in a folder.

When I downloaded a long video, my complaint to the agent was “it was just flickering when pointed at a vod which isn't helpful”. UniRipper now records what the downloader was doing and any error it returned. You can read the complaint, see what changed, and ask how your own tool could tell you whether a job finished. [Why the progress display changed](DECISIONS.md#progress)

## Open it

Download **Z3.exe** from [Releases](https://github.com/Zovea/Z3/releases). Put it in any folder and double-click it. The menu can open the original UniClipper editor, export a clip, import or search captions, and work with notes inside PNG pictures. The download includes Bun and the media tools. Windows users can also choose **Z3-full.exe** for the SpeakerBlast mixer and UniRipper's full portable commands, including stems.

The first time you choose a feature that uses a native tool, Z3 unpacks that tool into your Windows profile. The library and settings also belong to your profile. Moving the executable leaves your library in place. Set `PORTABLE_TOOLS_DATA` to choose another data folder. A source ZIP from GitHub contains the project files for developers.

## Use it with an agent

Give your agent this repo link and ask, **“I have a video of a keys rehearsal. How would Mike keep just the two bars I want to send the drummer? Walk me through the menu. Then show me what went wrong when he tried making cuts faster.”** You can do the same thing yourself. Open the UniClipper editor from the menu, mark the start with **I** and the end with **O**, press **Clip It**, and play the start of the saved file. [What went wrong with the faster cut?](DECISIONS.md#cut) · [UniClipper's history](apps/UniClipper/HISTORY.md)

If you'd rather start with a song, ask, **“Which download lets me hear my drum part on its own? Show me what comes bundled and where the files go.”** UniClipper and UniRipper each keep the guide from their original portable repo, notes for your agent on how the app is built, and a history of what changed. The guides describe the standalone apps. [UniRipper's guide](apps/UniRipper/START-HERE.md) · [UniRipper's agent notes](apps/UniRipper/FOR-YOUR-AGENT.md) · [UniClipper's guide](apps/UniClipper/START-HERE.md) · [UniClipper's agent notes](apps/UniClipper/FOR-YOUR-AGENT.md)

For a read-only audio example, ask **“Which outputs does the running mixer report, and at what level?”** The command is `Z3.exe speakerblast state`. If the mixer is closed, there is no reading. Control playback, outputs and volume in the SpeakerBlast window.

To try these examples, put Z3.exe, your rehearsal.mp4 and your annotated take.png in one folder and open Command Prompt there. The first command saves seconds 2 through 4 as a new video. The next lists media in that folder. The last two search captions you've imported and print the note in your picture.

```text
Z3.exe clipper cut "rehearsal.mp4" 2 4 "drum-fill.mp4"
Z3.exe media list "."
Z3.exe library search "count silently"
Z3.exe noteshot read "take.png"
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

To try a different idea, copy or fork the repo and start in the folder that owns the job. A caption search option belongs in TranscriptLib. A different way to cut a video belongs in UniClipper. Each folder has an entry point you can run independently. The root `main.ts` connects those entry points to the menu. To share a change back, fork the repo, put one change on its own branch, and open a pull request that tells the reviewer what you tried, what they should open, and what result you saw. The [project list](PROJECTS.md) shows what ships and which ideas still live in their own projects.

## Run from source

With Bun installed, run `bun main.ts` for the menu. A source-only checkout can list local media, import local VTT captions, search a library, and read or write PNG notes. For example, change into `apps/TranscriptLib` and run `bun index.ts list` to use that project alone. Screenshots require Windows. Native actions in the combined program use the packaged assets.

To rebuild the download from your fork, run the matching release executable with `build-assets assets` from the source folder. This copies the embedded native packages into that folder. Use a clean assets folder so no existing packages are overwritten. Then run `bun build/rebuild.ts` or `bun build/rebuild.ts --full`. The result goes in `dist`. A change to a native app also needs a new native package. Use UniClipper's [build guide](apps/UniClipper/FOR-YOUR-AGENT.md) or SpeakerBlast's `build.ps1`. The root `build/pack.ps1` accepts the built clipper folder, the portable ripper ZIP and the built mixer folder, packages them and builds the executable.

On December 3, a copy of the Windows executable running in a new folder with no Bun on the command path imported local captions, found a phrase at 0:03, exported two seconds of a video, and listed that new clip without restarting. A separate check wrote and read back a Unicode note in a PNG. Testing used local sample files. Audio playback on physical speakers and a live region capture are unverified in this distribution.

The original public versions of [UniClipper](https://github.com/Zovea/UniClipper-Portable/tree/d6141d4619638338673b28982f85c378d125579e) and [UniRipper](https://github.com/Zovea/UniRipper-Portable/tree/9a7f573c63533779de839913e1bcb649765d72b7) remain available independently.
