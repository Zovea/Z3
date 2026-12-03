# Bundled tools

A release contains these paths:

- `yt-dlp.exe`
- `ffmpeg.exe`
- `ffprobe.exe`
- `deno\deno.exe` (YouTube JS runtime for yt-dlp)
- `Demucs\python\python.exe` plus the bundled Demucs environment

`build\Update-Share.ps1` requires the bundled copies here before it will package the app. It writes the exact version and SHA-256 of each one into `VERSION.txt`, and every Python package inside `Demucs` with its version and stated license into `tools\DEPENDENCIES.txt`.

## Licenses

| Tool | Variant in this copy | License | Source |
|---|---|---|---|
| yt-dlp.exe | 2026.08.27.231323, Windows exe built with PyInstaller | yt-dlp's own code is Unlicense; the PyInstaller exe bundles GPLv3+ code, so the exe as a whole is GPLv3+ | https://github.com/yt-dlp/yt-dlp |
| ffmpeg.exe, ffprobe.exe | 2025-03-27 git-114fccc4a5 essentials build from gyan.dev | GPL version 3 or later (built with --enable-gpl --enable-version3) | https://www.gyan.dev/ffmpeg/builds/ and https://ffmpeg.org/download.html#get-sources |
| deno.exe | 2.3.7, x86_64-pc-windows-msvc | MIT | https://github.com/denoland/deno/releases/tag/v2.3.7 |
| Python | 3.12.8, embedded in `Demucs\python` | PSF License | https://www.python.org |
| Demucs and its packages | Demucs 4.0.1, PyTorch 2.4.1+cpu and the rest listed in `DEPENDENCIES.txt` | Each package's own license, listed in `DEPENDENCIES.txt`; Demucs is MIT, PyTorch BSD-3-Clause, lameenc LGPL | https://github.com/facebookresearch/demucs |

GPL text: https://www.gnu.org/licenses/gpl-3.0.txt. The ffmpeg build's source code is available from the gyan.dev page above.
