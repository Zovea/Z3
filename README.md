# Z3

These are tools I built with AI agents over the past year. I wanted to show a friend how I use them. I gave his free ChatGPT a link to the project, and he could ask his own questions about the same files I use to explain it. This repo puts two of those projects side by side. You can read or work on either one on its own.

**Try this with your own agent.** “I have a video of band practice. I want to keep the ten seconds where the drummer changes the beat. Which tool would I use? Walk me through it like I've never opened the app. Then show me where you found the instructions.”

## Pick a job

| What you want to do | Where to start |
| --- | --- |
| Keep ten seconds of a video | [UniClipper’s instructions](apps/UniClipper/START-HERE.md). Drop a file into the Windows app or paste a link. Play to the start of the moment, press **I**, play to the end, press **O**, then choose **Clip It**. |
| Save a whole song or video, or hear just the drums | [UniRipper’s instructions](apps/UniRipper/START-HERE.md). It can save the whole recording as an MP3 or MP4. Its stem tool separates tracks such as vocals, bass and drums. |

Those instructions describe the portable Windows apps. The folders here contain their source and guides. GitHub’s **Download ZIP** gives you that source. The portable builds include the programs that do the media work. Each agent guide lists what its app needs.

## How the two projects were built

UniClipper started with an irritating extra step. To keep a few seconds, I had to wait for the whole video to download. The editor lets me preview the source and choose the part I want. A later decision concerned the first frame. The quick way to cut could start in the wrong place. Re-encoding the selected part took longer and gave me the cut I asked for. [Read the clipping history](apps/UniClipper/HISTORY.md).

UniRipper grew out of a different habit. Sometimes I want the whole song so I can pull apart the drums or vocals. The song splitter brings a lot of files with it. That led to a very ordinary decision about sharing the app. A friend's browser could download one ZIP, even when downloading the whole folder ran into a file-count limit. [Read the ripping history](apps/UniRipper/HISTORY.md).

## Build something of your own

Open the folder of whichever app interests you. Each one has a guide for the person using it, a history of the decisions, instructions for an agent, and the source those instructions describe. The original history files mark their reconstructions as drafts. An agent can point to the current source when you want to check a detail. [Inside UniClipper](apps/UniClipper/FOR-YOUR-AGENT.md) · [Inside UniRipper](apps/UniRipper/FOR-YOUR-AGENT.md)

Here’s a question that works even if you've never written code. “What happens the first time I save a file? Show me where the app decides which folder to use.” UniClipper asks you and remembers your choice. UniRipper starts with your Downloads folder. Either choice might suit the thing you want to make. [UniClipper’s folder picker](apps/UniClipper/main.js) · [UniRipper’s defaults](apps/UniRipper/defaults/settings.default.json)

If your idea is a tool for marking good takes at band practice, start by telling your agent what you actually do today. Give it one recording and tell it what you want to be able to find after rehearsal. Ask which existing part it would reuse, what would have to be new, and how you'd know the result was right. You can build that idea in its own folder here.

## Where Bun fits

I want the option to open one program and get to my library, UniRipper, UniClipper, NoteShot, SpeakerBlast and Navigator. Bun would run the shared parts. Each tool would keep the code and controls specific to its job. NoteShot can keep a comment inside the screenshot it describes. SpeakerBlast handles which speakers play and how loud they are. Navigator gives me a place to use those tools from a screen or an agent. Friends would use their own files and devices.

Two small pieces have already run side by side in one Bun process. UniRipper listed two sample videos while TranscriptLib searched captions and found a line three seconds into a video. A separate Bun project already talks to the Windows SpeakerBlast mixer. A single executable for the whole collection is still an idea. The two complete public source snapshots below are independent of that work.

## What’s in this snapshot

On December 3, 2026, these were the published sources I gathered here. Each folder matches its linked version. My personal working copies live separately.

| Folder | Published source |
| --- | --- |
| [apps/UniClipper](apps/UniClipper) | [UniClipper-Portable at d6141d4](https://github.com/Zovea/UniClipper-Portable/tree/d6141d4619638338673b28982f85c378d125579e) |
| [apps/UniRipper](apps/UniRipper) | [UniRipper-Portable at 9a7f573](https://github.com/Zovea/UniRipper-Portable/tree/9a7f573c63533779de839913e1bcb649765d72b7) |
