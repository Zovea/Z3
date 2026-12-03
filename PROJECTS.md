# What belongs in Z3?

One Bun program can search a YouTube video's captions, list the recordings in a folder, and ask an encoder to cut a video. The editor and the Windows mixer still have their own windows. Each folder below owns one part of that setup.

| Project | What fits in the Bun process | What runs beside it |
| --- | --- | --- |
| TranscriptLib | Import captions, search the local SQLite library, return words and timestamps, and write readable transcripts. | The bundled downloader fetches captions for a URL. Local VTT import works offline. |
| UniClipper | Validate a selected range and export a local MP4 using the original editor's encoding settings. | FFmpeg encodes, FFprobe checks the result. The existing Electron portable app provides preview and trim handles. |
| UniRipper | List the media library, save a whole video, or turn it into an MP3. | The media tools download and convert. The full edition also carries the original portable app and Demucs for stems. |
| NoteShot | Read and write a Unicode note inside a PNG. | The portable capture action uses Windows to select a region. OCR, hotkeys and agent-chat delivery belong to the separate desktop version. |
| Navigator | A menu over the shared commands and a file listing for a chosen folder. | The full desktop and cross-system report tools are separate. A person's agent can call Z3 commands directly. |
| SpeakerBlast | Read the running mixer's state over its local control pipe. | The full edition runs the Windows mixer and routing helpers with the recipient's own settings and devices. |

## What else is a fit?

The six folders above ship together. The following projects live outside the download.

- **MusicStreamingManager** can combine two old playlists, remove duplicates and export the result. Mike's request to move one playlist between streaming services was a one-time job. Service work waits until he has moved his complete liked playlist to YouTube. The existing playlist tools stay available separately.
- **SpaceRipper** can answer “what is taking up space in my recordings folder?” with its Bun disk map. Before considering a Z3 merge, Mike wants to test it himself, use it regularly, and ask agents to use it to show him things on his own disk. Development continues in the separate project.
- **HLSEngine.** Its Node code and FFmpeg pipeline save permitted HLS recordings. UniClipper and UniRipper already handle some of those sources. A sensible first comparison is one permitted playlist where the existing clipper falls short. Node-to-Bun compatibility for this engine still needs a real run.
- **Chartism and Cross-System Navigator.** Cross-System Navigator already runs a Bun server. It could display diagrams and reports. Its cross-machine panels depend on the owner's machines and SuperMCP.
- **TranscriptLib2.** There are two versions of the transcript project with different source trees. Z3 ships TranscriptLib. A change from the other version can be proposed in the existing library folder.

## Other projects in the inventory

| Projects | Why they live separately for now |
| --- | --- |
| Weaver, UsageTray, MWB-ScrollCatcher | Native widgets, an account-aware Windows tray app, and input forwarding between PCs each depend on a desktop or configured devices. |
| SuperMCP, Orchestrator, IdleCompact, Rage-Eval | They run a particular agent environment or maintain its history. A friend can use Z3's commands with their own agent. |
| Android and Andriod, FireTV-Game-Hook-Preview, TwitchContinuity | A phone app, TV app and browser extension run in their own hosts. The shared engine could serve them where the project calls for it. |
| Aestra and Lemon-Studio, Puck, Unripper-Extras | The first two are complete native audio workstations. Puck's reusable audio work has an owner in SpeakerBlast. Extras contains earlier work and proposals to evaluate within UniRipper. |
| Audio-Video-File, EpicMafia-Personal, Ultimafia, Reinstall-Manager, If-Hacked, T3Code-Contributions and T3Code-builds | Media studies, game projects, machine-specific recovery work and contributions to other software have independent audiences. |
| Backup, retired folders, build worktrees and support directories | These contain earlier copies, tooling or generated output. The maintained project is the one to contribute to. |

The [decision notes](DECISIONS.md) trace the original Bun question, the choice of editor window, and what goes in the download and where it saves files on a friend's computer. Each example links back to the published history or code.
