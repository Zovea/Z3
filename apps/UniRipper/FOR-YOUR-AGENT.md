# For your agent: how UniRipper is built

Read `HISTORY.md` first. `README.txt` is the full command guide. The source is https://github.com/Zovea/UniRipper-Portable; a shared UniRipper folder is that repository plus the bundled programs in `tools\`, and its `VERSION.txt` names the commit.

- Plain PowerShell, no build step. `uniripper.cmd` calls `UniRipper.ps1`, which routes each command through `UniRipper.Dispatcher.ps1` to `UniRip.ps1` (downloads and MP3s), `StemRip.ps1` (Demucs stems and instrumentals) or `uniremux.ps1` (local video remux). Shared code is in `Core\`.
- Tools resolve inside this folder: `tools\yt-dlp.exe`, `tools\ffmpeg.exe`, `tools\ffprobe.exe`, `tools\deno\deno.exe` (YouTube needs a JavaScript runtime for yt-dlp) and `tools\Demucs\python\python.exe`. The repository holds none of them; `tools\README.md` names each one and its source.
- Settings and runtime data live outside this folder, in `%LOCALAPPDATA%\UniRipper` (`config.json`, logs, jobs, history, cache, temp). The first run copies `defaults\settings.default.json` there; later runs add any new default keys and keep the user's values.
- Windows integration (`unirip://` protocol, right-click menus, PATH shim) is described in `install\integrations.json` and applied by `install\Manage-Integrations.ps1`, under the current user only (`HKCU`).
- Every request gets a job ID; `uniripper.cmd jobs` and `uniripper.cmd job <id>` show what happened, including yt-dlp's own phases and errors.
- Releases: the author develops in a private repository and publishes each release to the public one as one commit; the shared folder is built from that commit.
