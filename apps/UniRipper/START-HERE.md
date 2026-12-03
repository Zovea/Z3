# UniRipper

Save a video or song from a web page as an MP4 or MP3, make an instrumental, or split a song into vocals, drums, bass and the rest. Windows 10 or 11, 64-bit. Source: https://github.com/Zovea/UniRipper-Portable

The scripts and tools in this folder are not signed. `VERSION.txt` lists the commit it was built from and the SHA-256 of each bundled program; check one with `Get-FileHash`.

## Use it from a command window
1. If this came as a zip, right-click it and choose "Extract All". Put the folder anywhere you will keep it.
2. Open the folder, click the address bar, type `cmd` and press Enter.
3. Run `uniripper.cmd help` to see the commands, and `uniripper.cmd doctor` to check that the bundled tools start.
4. Run `uniripper.cmd mp3 "Artist - Song Title"` to search for a song and save it as an MP3, or `uniripper.cmd mp4 <link>` to save a video.

Downloads go to the Downloads folder in your Windows profile (`%USERPROFILE%\Downloads`) and stems to `%USERPROFILE%\Downloads\UniRipper Stems`. The first run creates `%LOCALAPPDATA%\UniRipper` for your settings, logs and job records. Run `uniripper.cmd config` to open your settings file and change `outputs`.

`uniripper.cmd` and the commands below start PowerShell with `-ExecutionPolicy Bypass` for that one process, so the unsigned scripts run without changing your PC's script policy.

Splitting songs uses the large `tools\Demucs` folder. MP4 and MP3 work without it.

## Optional: browser bookmarks and right-click menu
`install\Manage-Integrations.ps1` makes these changes for your Windows user only, and `-Action Uninstall` takes them all back out:
- A `unirip://` link type under `HKEY_CURRENT_USER\Software\Classes\unirip`, so browser bookmarks can hand a page to UniRipper.
- A "UniRipper" right-click menu on audio files (.mp3 .wav .flac .m4a .ogg .wma .aac: Make Instrumental, Rip Stems) and video files (.mp4 .mkv .avi .mov .webm .wmv .flv .m4v: Remux, Make Instrumental, Rip Stems), under `HKEY_CURRENT_USER\Software\Classes`.
- A `uniripper` command: two small files in `%USERPROFILE%\.local\bin`, and that folder added to your user PATH.

In a PowerShell window in this folder (type `powershell` in the address bar), first see what is there now, then install:

    powershell -NoProfile -ExecutionPolicy Bypass -File .\install\Manage-Integrations.ps1 -Action Status
    powershell -NoProfile -ExecutionPolicy Bypass -File .\install\Manage-Integrations.ps1 -Action Install

To remove everything, run the same command with `-Action Uninstall`. If you move this folder, run Install again.

Then make browser bookmarks whose address is one of these lines, and click one on a video page:
- MP4: `javascript:location.href='unirip://mp4/'+encodeURIComponent(location.href)`
- MP3: `javascript:location.href='unirip://audio/'+encodeURIComponent(location.href)`
- Instrumental: `javascript:location.href='unirip://instrumental/'+encodeURIComponent(location.href)`

`README.txt` lists every command. `FOR-YOUR-AGENT.md` and `HISTORY.md` are for an AI agent, if you use one. The programs inside (yt-dlp, ffmpeg, deno, Demucs) and their licenses are listed in `tools\README.md` and `tools\DEPENDENCIES.txt`.
