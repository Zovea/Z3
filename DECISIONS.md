# Decisions you can borrow

These notes follow two projects from the job someone wanted to do to the choice that shipped. The original histories include alternatives reconstructed after the fact. Where we have Mike's words or a note written at the time, the entry says so. The questions for your project are suggestions you can use with an agent.

<a id="window"></a>

## What kind of window did the editor need?

Imagine scrubbing through a long video for a ten-second moment. The old scripts made you download the video before you could see whether you even wanted it. The November 24, 2025 design note called for "Stream -> Preview -> Direct Remux" and "Do not spawn a Python web server." UniClipper started with Tauri. Windows supplied the built-in browser view that drew the editor. Rust ran the video tools. That note records the goal and the implementation. Mike later said the first choice of Tauri had a specific reason. His original personal comparison of Tauri and Electron is still missing. [UniClipper history, stages 1 and 3](apps/UniClipper/HISTORY.md) · [Tauri's explanation of the Windows view](https://v2.tauri.app/reference/webview-versions/)

By July 11, 2026 the question had changed. Could Bun take over the existing desktop job? The comparison written that day asked how a Bun version would provide a window with menus, open a video link in the app, and preview local files. Its entry for the desktop window lists "WebView2 / system browser / separate shell". A Bun service could use a normal browser tab. A separate Windows WebView2 window was also considered. With that choice, someone would have to build the window, dialogs and link handling. A tab would have been a perfectly reasonable answer for someone who wanted a tab.

The Tauri version had another cost. Changing its backend meant rebuilding Rust, and a project note records that Mike found it "obnoxious to change and maintain." In September, Electron became the supported editor. It supplies its own Chromium browser and let the project use JavaScript for both the window and the work behind it. The price was a bigger app and a slower start. The portable build came later, in November. The record supports a decision about the window **and** the work of maintaining it. It gives no single browser incompatibility as the cause of the switch. [UniClipper history, stages 3, 4 and 7](apps/UniClipper/HISTORY.md) · [The shipped window](apps/UniClipper/main.js) · [Electron's description](https://www.electronjs.org/docs/latest/)

**Ask about your project.** "If a bookmark that opens a browser tab is enough for me, which of Mike's reasons for using Electron still apply? What would change if double-clicking a local file had to open my editor?"

<a id="cut"></a>

## What went wrong with the faster cut?

Copying the video as it was already encoded made a fast export. In UniClipper's history, that method sometimes left the first image frozen, and YouTube cuts were recorded starting 0.7 seconds late. Re-encoding takes longer, but gave the editor control over the beginning of the clip. The portable source shows FFmpeg receiving a video encoder for the export. That is a reason to spend time encoding when the first beat or frame matters. Whether your own clips have this problem is something you can see and hear. [History, stage 3](apps/UniClipper/HISTORY.md) · [Export settings](apps/UniClipper/media_policy.js)

**Try it on your material.** Mark a cut just before a drum hit. Play the exported file from the beginning. Does it open on the picture and sound you marked?

<a id="progress"></a>

## What should a download tell me?

Mike described the problem on September 16, 2026. In his words, "it was just flickering when pointed at a vod which isn't helpful". The question was simple. Was the download actually working? The history also records jobs that appeared to succeed after the downloader had failed.

UniRipper began showing the downloader's own phases, progress and errors. Its source asks for the amount downloaded, total size when known, and the current processing stage. Each job gets a record, so someone can find out what happened after the window closes. This gives a friend or their agent more to work with than "it didn't work." [History, stage 6](apps/UniRipper/HISTORY.md) · [How UniRipper reads progress](apps/UniRipper/Core/UniRipper.YtdlpProgress.ps1) · [Job commands](apps/UniRipper/README.txt)

**Ask about your project.** "My app says it's finished. What result could I open to check that? If it failed, what would still be there for me to read?"

<a id="sharing"></a>

## What goes in the download?

UniRipper's song splitter uses Demucs and Python. Asking a friend to install those would give them several setup jobs before they could hear the drums. The portable version ships them together. The history puts the cost at about 1.5 GB for that part. Saving a regular MP3 or MP4 works without it. The history lists an online service as another possible approach. It gives no account of Mike trying one for this decision. [UniRipper history, stages 4 and 8](apps/UniRipper/HISTORY.md) · [Bundled tools](apps/UniRipper/tools/README.md)

Personal settings were a separate decision. In his November 30 request about handing someone a binary, Mike asked for the "Windows user profile downloads folder or the local embed" and for the person to be able to choose. UniClipper asks for a destination on the first clip and remembers it. UniRipper starts in the recipient's Downloads folder and lets them change it. Someone can copy the app and use their own folders. [UniClipper's first save](apps/UniClipper/START-HERE.md) · [UniRipper's default folders](apps/UniRipper/defaults/settings.default.json)

**Ask about your project.** "My friend only wants a whole MP3. Which parts of this package would they need? Which would only help if they later wanted separate vocals or drums?"

<a id="bun"></a>

## Which parts could share Bun?

In an October 10 conversation, Mike asked whether "a single bun instance can power most if not all of the stack?" He also asked whether the tools could keep different interfaces. UniRipper's history records a working Windows Bun port and the separate PowerShell version that ships. On the phone, saving a shared link directly as an MP3 was still an open goal. [UniRipper history, stage 3](apps/UniRipper/HISTORY.md) · [How the shared Windows version starts](apps/UniRipper/FOR-YOUR-AGENT.md)

A December 2 check ran two existing functions in one Bun process. UniRipper listed two sample videos while TranscriptLib found a caption at 0:03. Separately, a Bun phone controller can talk to SpeakerBlast's Windows mixer. Those examples explain why a combined program is plausible. The broader idea includes the media library, the clipper, NoteShot's annotated screenshots, SpeakerBlast's audio controls and Navigator. The current Z3 builds and included project folders are described in the [project list](PROJECTS.md).

**Ask about your project.** "Which of my tasks could share the same running program? Which one actually needs its own window or a device on my computer?"

## Where the accounts came from

- **Mike's own questions.** The October 10 runtime question comes from the Dot conversation at 04:58 Pacific. The September 16 UniRipper progress conversation records the flickering-window complaint. On November 30 at 15:51 and 17:04 Pacific, Mike asked for portable defaults and for the histories to explain the choices. His wording at 17:04 was "the design path choices and features that I made were the point of the history."
- **Notes written during development.** The November 24, 2025 UniClipper design note is `ARCHITECTURE.md` at `3f792f3` in the original Tauri project. The window comparison is the July 11, 2026 `BUN-VERDICT.md`, with its September 25 correction. The original project instructions, `CLAUDE.md` under Tauri Maintenance, report the maintenance complaint. The public history summarizes these records. Short excerpts appear above so a reader can use them without access to the development archive.
- **The published histories and code.** Both history files say they are drafts and explain how some alternatives were reconstructed. The code shows how the published tool works. It cannot tell us which alternatives Mike personally considered before he chose it. [UniClipper history](apps/UniClipper/HISTORY.md) · [UniRipper history](apps/UniRipper/HISTORY.md)
