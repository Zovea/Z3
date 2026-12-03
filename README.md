# Why I Built It This Way

I was showing a friend how I use two tools I built. We gave his free ChatGPT the project, and he could ask about the part that interested him. He could learn how to cut a video, then ask why making a simple clip needed a desktop app in the first place.

I kept the source and the history together so you can do that here. Use an app, find the decision behind it, or take the idea in a different direction. On November 30, when I asked for these histories, I said the point was to "present the options as choices and navigate the choices through the history."

## Start with a question

| If you're wondering... | Start here |
| --- | --- |
| Would a browser tab work for my idea? Why did the clipper switch from Tauri to Electron? | [What kind of window did the editor need?](DECISIONS.md#window) |
| Why would I wait longer for a ten-second clip to save? | [What went wrong with the faster cut?](DECISIONS.md#cut) |
| How would I know whether my app is actually doing anything? | [What should a download tell me?](DECISIONS.md#progress) |
| What should I send a friend so it works on their PC? | [What goes in the download?](DECISIONS.md#sharing) |
| Can I build one tool on its own and decide later whether to combine it with others? | [Which parts could share Bun?](DECISIONS.md#bun) |

**Try asking your agent** "I'm making a tool that marks good takes during band practice. A browser tab would be fine for rehearsal. Read the window decision here. What work would I save by using a tab? What might I miss if I later wanted to open a recording straight from my desktop? Show me what came from the project and which part is your advice."

## Use either tool

**UniClipper** keeps part of a video. In the portable Windows app, drop in a file or paste a link. Play to the start of the moment and press **I**. At the end press **O**, then choose **Clip It**. [Instructions](apps/UniClipper/START-HERE.md) · [Project history](apps/UniClipper/HISTORY.md) · [Guide for an agent](apps/UniClipper/FOR-YOUR-AGENT.md)

**UniRipper** keeps a whole recording as audio or video. Its stem tool can split a song into vocals, drums, bass and other instruments. If the only thing you want is an MP3, you can skip the song splitter. [Instructions](apps/UniRipper/START-HERE.md) · [Project history](apps/UniRipper/HISTORY.md) · [Guide for an agent](apps/UniRipper/FOR-YOUR-AGENT.md)

Each folder contains the complete published source for that tool. The GitHub source ZIP contains the code and guides. The portable Windows builds also include the programs that process the media. You can work on either source folder independently.

## Add your own idea

Start with one moment from using it. What were you trying to do? Which options did you actually try? What happened that made you pick one? Save your words, the result and the tradeoff beside the code while you still remember them. If an agent suggests another option later, date that suggestion so the next reader knows when it entered the picture. That gives them something specific to ask about when their circumstances differ from yours.

## The versions collected here

This December 3, 2026 snapshot includes [UniClipper at d6141d4](https://github.com/Zovea/UniClipper-Portable/tree/d6141d4619638338673b28982f85c378d125579e) and [UniRipper at 9a7f573](https://github.com/Zovea/UniRipper-Portable/tree/9a7f573c63533779de839913e1bcb649765d72b7). The [decision notes](DECISIONS.md) sit beside the original histories, which retain their authors' draft labels.
