SpeakerBlast uses the unchanged standalone WdlResampler.cs from NAudio v2.2.1.
Source: https://raw.githubusercontent.com/naudio/NAudio/v2.2.1/NAudio.Core/Dsp/WdlResampler.cs
NAudio MIT license: NAudio-license.txt (Copyright 2020 Mark Heath).
The WDL/Cockos redistribution and attribution notice remains in WdlResampler.cs.
Source SHA256: 185b3e3e3a810db6b0180db01b79061e1873dca412488a0ac51328fdcc4abbaf
License SHA256: 303e01786b271eb464b3f43d18a375f2f17d37bc708a37c2fdf45b289fb5bfaa

Selected because it compiles with installed .NET Framework C# 5 and can change
resampling rates without discarding packet history. No complete NAudio package,
new driver, recording microphone, or external audio runtime was installed.
Other researched implementations (Mixxx, PortAudio) informed design only; no
code from those projects is included.

Windows timing scope: WASAPI capture packet positions/QPC map common source
frames to WinMM reported played frames through a resampling history ledger.
The original playback source keeps its native timing and leads the routed path.
TV/Bluetooth receiver processing and acoustic arrival times are unmeasured.
