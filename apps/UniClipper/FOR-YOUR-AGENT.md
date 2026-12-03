# For your agent: how UniClipper is built

Read `HISTORY.md` first, then `AGENTS.md`. Paths below are relative to the repository, https://github.com/Zovea/UniClipper-Portable; a shared UniClipper folder holds the same files in `source\`, and its `VERSION.txt` names the commit.

- Electron 43 desktop app. The main process is `main.js`; the screen is React + TypeScript in `src` (built with Vite); `preload.js` connects them.
- Links: `yt-dlp` finds the video stream. YouTube also needs `deno`, which yt-dlp finds because UniClipper puts its `bin` folder first on PATH.
- Cuts: `ffmpeg` re-encodes the chosen range so the clip starts and ends at the chosen times.
- `uniclipper://` links from a browser bookmark open a video straight in the app.
- Settings: `%APPDATA%\electronclipper\settings.json` (`clipFolder`).
- Rebuild:
  1. Install Node.js and git.
  2. Put the four tools in `bin`, at the versions in `bin\THIRD-PARTY.md`: yt-dlp.exe, ffmpeg.exe, ffprobe.exe, deno.exe.
  3. Run `npm ci`, `npm run build`, `npx electron-builder --win portable`.
  4. The exe lands in `dist_electron`.
- Tests: `npm test` (Node's built-in test runner). The media tests make their own 10-second test video with `bin\ffmpeg.exe`. Some tests start Electron and take longer.
- Author's tools, not needed to run or rebuild the app: `bin\manage_uniclipper.ps1` and `.bat` (install and restart helper on the author's PCs) and its test.
- Releases: the author develops in a private repository and publishes each release here as one commit; the shared folder is built from that commit.
