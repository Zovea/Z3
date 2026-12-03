# What belongs in Z3?

Mike's October 20 Dev 3 project record calls for one Bun backend and controls for each app. For the first download, the useful slice is a library that finds something and an editor that can cut it. One person can also change the library or the clipper without rebuilding the other project's source.

| Project | What fits in the Bun process | What runs beside it |
| --- | --- | --- |
| TranscriptLib | Import captions, search the local SQLite library, return words and timestamps, and write readable transcripts. | The bundled downloader fetches captions for a URL. Local VTT import works offline. |
| UniClipper | Validate a selected range and export a local MP4 using the original editor's encoding settings. | FFmpeg encodes, FFprobe checks the result. The existing Electron portable app provides preview and trim handles. |
| UniRipper | List the media library, save a whole video, or turn it into an MP3. | The media tools download and convert. The full edition also carries the original portable app and Demucs for stems. |
| NoteShot | Read and write a Unicode note inside a PNG. | The portable capture action uses Windows to select a region. OCR, hotkeys and agent-chat delivery belong to the separate desktop version. |
| Navigator | A menu over the shared commands and a file listing for a chosen folder. | The full desktop and cross-system report tools are separate. A person's agent can call Z3 commands directly. |
| SpeakerBlast | Read the running mixer's state over its local control pipe. | The full edition runs the Windows mixer and routing helpers with the recipient's own settings and devices. |

## What else is a fit?

The December 3 pass covered the project directories in Dev 2 and the D-local working copies. These are candidates in order of how directly they extend the first release.

- **MusicStreamingManager.** Its plain JavaScript already reads local playlists, removes duplicates, merges tracks and exports playlists. This is the closest next library feature. Its service-account transfers are a separate project, with live provider writes still unresolved.
- **SpaceRipper.** The disk map is already a Bun app. Its useful addition here would be answering “what is taking up space in my media folder?” Reuse the scanner against the folder the person chooses. The existing archive and file-management operations deserve their own explicit controls.
- **HLSEngine.** Its Node code and FFmpeg pipeline save permitted HLS recordings. UniClipper and UniRipper already handle some of those sources. A sensible first comparison is one permitted playlist where the existing clipper falls short. Node-to-Bun compatibility for this engine still needs a real run.
- **Chartism and Cross-System Navigator.** Reading or displaying a diagram or report is feasible. D-local Navigator already runs a Bun server. Its cross-machine panels depend on the owner's machines and SuperMCP.
- **TranscriptLib2.** D-local contains two transcript checkouts with different source trees. This build uses the Dev 2 library. Comparing useful changes would improve the existing module without creating a second library for users.

## Other projects in the inventory

| Projects | Why they live separately for now |
| --- | --- |
| Weaver, UsageTray, MWB-ScrollCatcher | Native widgets, an account-aware Windows tray app, and input forwarding between PCs each depend on a desktop or configured devices. |
| SuperMCP and its D-local working copies, Orchestrator, IdleCompact, Rage-Eval | They run a particular agent environment or maintain its history. A friend can use Z3's commands with their own agent. |
| Android and Andriod, FireTV-Game-Hook-Preview, TwitchContinuity | A phone app, TV app and browser extension run in their own hosts. The shared engine could serve them where the project calls for it. |
| Aestra and Lemon-Studio, Puck, Unripper-Extras | The first two are complete native audio workstations. Puck's reusable audio work has an owner in SpeakerBlast. Extras contains earlier work and proposals to evaluate within UniRipper. |
| Audio-Video-File, EpicMafia-Personal, Ultimafia, Reinstall-Manager, If-Hacked, T3Code-Contributions and T3Code-builds | Media studies, game projects, machine-specific recovery work and contributions to other software have independent audiences. |
| Backup, retired folders, build worktrees and support directories | These contain earlier copies, tooling or generated output. The maintained project is the one to contribute to. |

The project definitions come from the October 13 Bun framework case, Dev 3 requirements 9–11, the UniClipper version lineage, and the UniRipper, TranscriptLib, NoteShot, SpeakerBlast and Navigator case records. The candidate descriptions come from each project's own source or project record. The personal case files and personal libraries stay outside this distribution.
