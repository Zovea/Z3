# How UniRipper was made: the choices (DRAFT until the author signs off)

The author built UniRipper by asking AI agents for each change; its sibling app, UniClipper, has its own history. Each stage below is a choice: the options, the pick, why, and what it cost; where the records name only the pick, the other options are the usual alternatives at that point.

## 1. Scripts (October 2025)
- Need: save a song or video from the web.
- Options: a download site, a download app, or a script around yt-dlp.
- Picked: scripts. A Python wrapper and a PowerShell script.
- Cost: you copy the link into a command line every time.

## 2. A link the browser can hand over (November 17, 2025)
- Need: start a download from the page you are on.
- Options: a browser extension, or a custom link type that Windows hands to a program.
- Picked: a `unirip://` link handled by PowerShell, with bookmarks that turn the current page into that link.
- Why PowerShell: the author was new to programming and wanted a simple folder of scripts that share one set of tools.

## 3. Port to another language? (November 2025 to October 2026)
- Options: keep PowerShell, port to C# (tried November 2025), or port to Bun, a fast JavaScript runtime (tried December 2025 and again October 2026).
- Why Bun: run all the author's apps on one Bun runtime without a separate interface for each, on the PC and on the phone. The phone goal: share a link from the phone and get an MP3 in Downloads.
- Outcome: on December 31, 2025, one entry point (`uniripper.cmd`) replaced the separate launchers and the C# and Bun ports were archived. The October 2026 Bun core and desktop exe were built, but the phone app is not finished. The PowerShell version is the one that ships.

## 4. Split songs into parts (stems)
- Need: vocals, drums, bass and instruments as separate files, and instrumentals.
- Options:
  - Ask the user to install Python and Demucs.
  - Use an online service.
  - Ship Demucs with its own Python inside the folder.
- Picked: ship it inside, about 1.5 GB, so the user does not install Python or Demucs.
- Cost: a big folder. MP4 and MP3 don't need it.

## 5. Where tools and personal data live (July 2026)
- Need: hand the app to someone and have it work.
- Tools: on the user's PATH, or inside the app folder. Picked inside the app folder.
- Personal settings, logs, cookies and job records: in the app folder, or in the user's profile. Picked `%LOCALAPPDATA%\UniRipper`, so the app folder can be copied or replaced without them.

## 6. Say what yt-dlp is really doing (September 2026)
- Problem: the job window flickered or showed success when a download had failed.
- Options: trust yt-dlp's exit, or show what it printed.
- Picked: show yt-dlp's own phases, progress and errors. Every job gets an ID and a record. The window stays open on an error and closes on success.

## 7. Keep up with YouTube (2026)
- Problem: YouTube started returning errors (403) and then required a JavaScript runtime before yt-dlp could read it.
- Picked: ship deno inside `tools` for yt-dlp to use, and replace `tools\yt-dlp.exe` with a newer release when YouTube changes.

## 8. Share it (November 30, 2026)
- Output folders default to the Downloads folder in each user's profile; each user changes them in their own config.
- A folder or a zip: OneDrive's browser download stops at 10,000 files and this folder holds about 21,000, most of them Demucs. Picked one zip that opens to the files, with no folder wrapped around them.
- Browser capture is left out of the shared copy: it needs a build step and a developer-mode Chrome extension.

## The choices, in short
- Script or app (1): script.
- Browser extension or custom link (2): custom link.
- PowerShell or a language that needs installing (2, 3): PowerShell.
- Port, or keep what works (3): keep what works.
- Make the user install big dependencies, or ship them inside (4): ship them inside.
- Personal data in the app folder, or in the user's profile (5): the user's profile.
- Trust the tool's exit, or show what the tool really said (6): show it.
- Folder or zip for sharing (8): zip.
