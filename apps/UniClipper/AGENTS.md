# UniClipper agent instructions

UniClipper is an Electron app that previews a video from a link or a file and saves a clip of the part you pick. yt-dlp reads links, ffmpeg cuts.

- `main.js`: main process (windows, tray, `uniclipper://` links, clip jobs, local control port). `preload.js` bridges to the screen.
- `src/`: the React screen (player, trimmer, clip controls).
- `bin/`: yt-dlp.exe, ffmpeg.exe, ffprobe.exe and deno.exe (yt-dlp needs deno for YouTube). They are downloaded, not kept in git; `bin/THIRD-PARTY.md` lists versions, licenses and sources.
- Run from source: `npm install`, `npm run build`, `npm run start:app`. Tests: `npm test`.
- Portable exe: `npm run build`, then `npx electron-builder --win portable`; the exe lands in `dist_electron`.
- Releases. Development happens in the private repository; the public one, https://github.com/Zovea/UniClipper-Portable, gets one commit per release, and the shared folder is built from that public commit. `START-HERE.md`, `FOR-YOUR-AGENT.md` and `HISTORY.md` at the root are for the person and agent who receive it. To release:
  1. Commit the change in the private repository.
  2. Run `powershell -File scripts\Update-Share.ps1` on a machine with git, gh signed in as the repository owner, Node.js, and the tools in `bin\` at the hashes in `scripts\share-tools.json`.
  3. The script exports the commit without the files marked export-ignore in `.gitattributes`, refuses if the export holds a personal path, name, email or ID, commits it to the public repository and pushes, clones that public commit fresh, builds the exe from the clone, checks the tools packed inside it, and publishes `share\UniClipper-<public commit>`.
  4. `share\` is ignored by git and holds one version. An older version is removed only after OneDrive reports every file of the new one uploaded.
- The clip folder is `clipFolder` in `%APPDATA%\electronclipper\settings.json`; the first save asks for it.
- Download steps: leave format choice to yt-dlp; re-encode remote cuts (copying without re-encoding gives frozen frames at the cut).
- If `AGENTS.local.md` exists, read it too. It holds the owner's own rules and is not in git.
