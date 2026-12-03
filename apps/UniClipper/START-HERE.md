# UniClipper

Cut a short clip out of a video, from a link or a file on your PC, without downloading the whole video first. Windows 10 or 11, 64-bit. Source: https://github.com/Zovea/UniClipper-Portable

1. Copy this folder anywhere on your PC (if it came as a zip, right-click it and choose "Extract All" first).
2. `UniClipper.exe` is not signed, so Windows may warn that it does not recognize the app. To check your copy is the one that was built, run `Get-FileHash .\UniClipper.exe` in PowerShell in this folder and compare it with the SHA-256 in `VERSION.txt`.
3. Double-click `UniClipper.exe`. Nothing is installed. It takes a few seconds to open.
4. Paste a video link or drop a video file on the window. Links are read by yt-dlp, which handles most public video sites; sites that need you to be logged in, such as Vimeo, will not open.
5. Play to the start of the part you want and press **I**. Play to the end and press **O**. You can also drag the two handles under the video.
6. Press **Clip It**. The first time, UniClipper asks where to keep clips: your Downloads folder, a `Clips` folder next to `UniClipper.exe`, or a folder you choose. Then it asks for the clip's name.

To change the clip folder later, edit `clipFolder` in `%APPDATA%\electronclipper\settings.json`, or delete that file and you will be asked again.

To close UniClipper, middle-click its icon in the tray (by the clock).

`FOR-YOUR-AGENT.md` and `HISTORY.md` are for an AI agent, if you use one. The programs inside UniClipper (yt-dlp, ffmpeg, ffprobe, deno, Electron) and their licenses are listed in `THIRD-PARTY.md`.
