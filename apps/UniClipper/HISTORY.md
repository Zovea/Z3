# How UniClipper was made: the choices (DRAFT until the author signs off)

The author built UniClipper by asking AI agents for each change. Each stage below is a choice: the options, the pick, why, and what it cost; where the records name only the pick, the other options are the usual alternatives at that point.

## 1. Scripts (October 2025)
- Need: keep part of an online video.
- Options: a download script, or an app.
- Picked: scripts. A Python wrapper around yt-dlp and a PowerShell download script.
- Cost: the whole video downloads before you can cut it, there is no preview, and it runs from a command line.

## 2. Send a page from the browser (November 2025)
- Need: start a download from the page you are watching.
- Options: a browser extension, or a custom link type that Windows hands to a program.
- Picked: a custom link (`unirip://`) handled by PowerShell, in a sibling app called UniRipper. A bookmark turns the current page into that link.
- Later: UniClipper got its own link type, `uniclipper://`. UniRipper stayed the app for whole files, MP3s and splitting songs into parts.

## 3. A real clipping app, on Tauri (November 24, 2025 to March 2026)
- Need: watch the video and cut only the part you want, without downloading all of it.
- Options:
  - The scripts plus a small Python web server for the screen (named in the first design notes as the thing to avoid).
  - Electron, which bundles its own Chromium browser.
  - Tauri, a Rust backend with the screen drawn by Windows' own WebView.
- Picked: Tauri, started from its React + TypeScript template.
- Why (the first design notes): "stream, preview, then cut" instead of download-and-hope. No Python server: the native backend runs yt-dlp and ffmpeg itself. Keep it light.
- Cost:
  - Every backend change was a Rust rebuild, which needs Rust and Microsoft's C++ build tools installed. The author found it "obnoxious to change and maintain".
  - Agents kept breaking the download steps, so a "read this before changing downloads" checklist was written.
- A second choice inside this stage: copy the video stream as-is at the cut (instant), or re-encode the cut (slower, but the clip starts and ends at the chosen times). Copying gave frozen frames at the cut, and YouTube clips started 0.7 s late, so cuts are re-encoded.
- Left unsolved: Twitter/X clips saved fine but would not play in the preview, because the video player cannot send the headers Twitter requires.

## 4. Rebuild on what? (July to September 2026)
- Options (written down at the time): fix up Tauri, rewrite on Bun (a fast JavaScript runtime), or move to Electron.
- Findings:
  - Bun cannot draw a window. A Bun version would be a local server plus a browser tab, which is a different app.
  - The project lived in OneDrive. OneDrive made a duplicate settings file (`default(1).json`), and the Tauri build refused to start.
- Picked: Electron (September 26, 2026). Everything is JavaScript, there is no Rust toolchain, and electron-builder makes a single portable exe.
- Cost: a few seconds to start, and a larger app than Tauri.

## 5. Keep the project in OneDrive? (October 2026)
- Problem: syncing the tens of thousands of small files in `node_modules` and the build output broke OneDrive.
- Options: move the whole project out of OneDrive, or keep the source in OneDrive and build elsewhere.
- Picked: the source stays in OneDrive; `node_modules` and builds go to a folder outside it.

## 6. The clip editor (November 24, 2026)
- Setting the range: trim handles under the video, plus the I and O keys. The handles snap to frames; the saved clip's exact times come from the re-encode picked in stage 3.
- Who drives it: the screen only, or the screen plus a local control port. Picked the port, so an agent can open a link, set the range and save a clip while the app runs.

## 7. Share it (November 30, 2026)
- Installer or portable exe: picked portable. Nothing to install or uninstall; it runs from any folder.
- Cost: the exe is about 190 MB with the video tools inside, and it unpacks itself to a temporary folder each time it starts.
- Where clips go: a fixed folder, or ask. Picked ask once on the first clip (Downloads, a `Clips` folder next to the app, or a chosen folder) and remember it in a settings file.
- What ships inside: yt-dlp, ffmpeg, ffprobe, and deno, because YouTube started requiring a JavaScript runtime for yt-dlp. Each is pinned to one version.

## The choices, in short
- Script or app (1, 3): app.
- Browser extension or custom link (2): custom link.
- Native backend (Tauri, Rust) or all-JavaScript (Electron) (3, 4): Tauri first, then Electron.
- Copy-cut, fast and inexact, or re-encode, slower and exact (3): re-encode.
- Build inside a synced folder or outside it (5): outside.
- Screen only, or screen plus an agent control port (6): both.
- Installer or portable exe (7): portable.
- A fixed output folder or ask the user (7): ask once.
