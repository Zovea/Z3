// SpeakerBlast Windows output adapter. Built-in MMDevice, WinMM and System.Speech only.
// Native IDs select outputs; neither default devices nor system volume are changed.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpeakerBlast {
  public static class WindowsAudio {
    const int Rate = 24000;
    const uint QueryId = 0x0811, QueryIdSize = 0x0812;
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static volatile bool cancelled;
    static void Emit(object value) { Console.Out.WriteLine(Json.Serialize(value)); Console.Out.Flush(); }
    static void Hr(int value) { Marshal.ThrowExceptionForHR(value); }
    static void Mm(uint value, string operation) { if (value != 0) throw new InvalidOperationException(operation + " failed (WinMM " + value + ")"); }
    static void Release(object value) { if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
    static string Text(Dictionary<string, object> r, string key) { object v; return r.TryGetValue(key, out v) && v is string ? (string)v : ""; }
    static void CheckCancel() { if (cancelled) throw new OperationCanceledException("Stopped by the caller or caller disconnected."); }

    [MTAThread]
    public static int Main() {
      Console.InputEncoding = new System.Text.UTF8Encoding(false);
      Console.OutputEncoding = new System.Text.UTF8Encoding(false);
      return Run(Console.ReadLine());
    }

    public static int Run(string requestJson) {
      try {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Windows audio requires 64-bit Windows.");
        if (String.IsNullOrEmpty(requestJson) || requestJson.Length > 32768) throw new ArgumentException("Invalid request size.");
        var r = Json.Deserialize<Dictionary<string, object>>(requestJson);
        if (Text(r, "action") == "outputs") {
          var endpointErrors = new List<object>(); var known = Inventory(endpointErrors); var outputs = known.FindAll(e=>e.state=="active"); var errors = new List<object>();
          Emit(new { type = "inventory", host = Environment.MachineName, outputs = outputs, unavailableOutputs = known.FindAll(e=>e.state!="active"), endpointErrors = endpointErrors, sessions = Sessions(outputs, errors), sessionErrors = errors, readOnly = true, observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
          return 0;
        }
        if (Text(r, "action") != "play") throw new ArgumentException("Unknown action.");
        if (!String.Equals(Text(r, "host"), Environment.MachineName, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Selected host does not match this Windows host.");
        cancelled = false;
        var cancelReader = new Thread(delegate() { try { Console.In.ReadLine(); } finally { cancelled = true; } });
        cancelReader.IsBackground = true;
        cancelReader.Start(); // Any second input line, or EOF from a lost parent, cancels this one operation.
        Play(r);
        return 0;
      } catch (OperationCanceledException ex) { Emit(new { type = "stopped", error = ex.Message, audibleVerified = false }); return 2; }
      catch (Exception ex) { Emit(new { type = "error", error = ex.Message, audibleVerified = false }); return 1; }
    }

    public sealed class Endpoint {
      public string id { get; set; }
      public string name { get; set; }
      public string host { get; set; }
      public string state { get; set; }
      public bool routable { get; set; }
    }

    static List<Endpoint> Inventory(List<object> errors) {
      IMMDeviceEnumerator enumerator = null; IMMDeviceCollection collection = null;
      var result = new List<Endpoint>();
      try {
        enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        Hr(enumerator.EnumAudioEndpoints(0, 15, out collection)); // Include exact unavailable identities for saved selections.
        uint count; Hr(collection.GetCount(out count));
        for (uint i = 0; i < count; i++) {
          IMMDevice device = null; IPropertyStore store = null; IntPtr id = IntPtr.Zero; string endpointId = null, name = null; uint state = 0;
          try {
            Hr(collection.Item(i, out device));
            Hr(device.GetId(out id)); endpointId = Marshal.PtrToStringUni(id);
            Hr(device.GetState(out state));
            Hr(device.OpenPropertyStore(0, out store));
            var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            PropVariant value; Hr(store.GetValue(ref key, out value));
            try { name = value.vt == 31 ? Marshal.PtrToStringUni(value.pointer) : endpointId; }
            finally { PropVariantClear(ref value); }
            result.Add(new Endpoint { id = endpointId, name = name ?? endpointId, host = Environment.MachineName, state = state==1?"active":state==2?"disabled":state==4?"not present":"unplugged", routable = state==1&&FindWaveDevice(endpointId) >= 0 });
          } catch (Exception ex) {
            errors.Add(new { endpointId = endpointId, endpointIndex = i, error = ex.Message });
            if(endpointId!=null)result.Add(new Endpoint { id=endpointId, name=name??endpointId, host=Environment.MachineName, state="unavailable", routable=false });
          } finally { if (id != IntPtr.Zero) Marshal.FreeCoTaskMem(id); Release(store); Release(device); }
        }
        return result;
      } finally { Release(collection); Release(enumerator); }
    }

    // Read-only snapshots, on explicit inventory requests. COM method order follows
    // audiopolicy.h and EarTrumpet's MMDeviceAPI declarations; no volume/mute setters.
    static List<object> Sessions(List<Endpoint> endpoints, List<object> errors) {
      var rows = new List<object>(); IMMDeviceEnumerator enumerator = null;
      try {
        enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        foreach (var endpoint in endpoints) {
          IMMDevice device = null; object manager = null; ISessionEnumerator sessions = null;
          try {
            Hr(enumerator.GetDevice(endpoint.id, out device)); Guid iid = typeof(ISessionManager2).GUID;
            Hr(device.Activate(ref iid, 23, IntPtr.Zero, out manager));
            Hr(((ISessionManager2)manager).GetSessionEnumerator(out sessions)); int count; Hr(sessions.GetCount(out count));
            for (int i = 0; i < count; i++) {
              object control = null;
              try {
                Hr(sessions.GetSession(i, out control)); var session = (ISessionControl2)control;
                string instance, identifier, display; uint pid; int state;
                Hr(session.GetSessionInstanceIdentifier(out instance)); Hr(session.GetSessionIdentifier(out identifier));
                Hr(session.GetProcessId(out pid)); Hr(session.GetState(out state)); Hr(session.GetDisplayName(out display));
                bool system = session.IsSystemSoundsSession() == 0; string processName = null, description = null, processStartedAt = null;
                if (pid != 0) try { using (var process = Process.GetProcessById((int)pid)) {
                  processName = process.ProcessName;
                  try { processStartedAt = process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture); } catch { }
                  try { description = process.MainModule.FileVersionInfo.FileDescription; } catch { }
                }} catch { }
                if (!String.IsNullOrWhiteSpace(display) && display.StartsWith("@", StringComparison.Ordinal)) {
                  var resolved = new System.Text.StringBuilder(2048);
                  if (SHLoadIndirectString(display, resolved, (uint)resolved.Capacity, IntPtr.Zero) == 0) display = resolved.ToString();
                }
                string name = !String.IsNullOrWhiteSpace(display) ? display : system ? "System sounds" : !String.IsNullOrWhiteSpace(description) ? description : !String.IsNullOrWhiteSpace(processName) ? processName : "Process " + pid;
                float volume; bool mute; var level = (ISimpleAudioVolume)control;
                Hr(level.GetMasterVolume(out volume)); Hr(level.GetMute(out mute));
                rows.Add(new { endpointId = endpoint.id, endpointName = endpoint.name, sessionInstanceId = instance, sessionId = identifier, processId = pid, processStartedAt = processStartedAt, processName = processName, name = name, displayName = display, systemSounds = system, state = state == 0 ? "inactive" : state == 1 ? "active" : "expired", volume = volume, mute = mute });
              } catch (Exception ex) { errors.Add(new { endpointId = endpoint.id, sessionIndex = i, error = ex.Message }); }
              finally { Release(control); }
            }
          } catch (Exception ex) { errors.Add(new { endpointId = endpoint.id, error = ex.Message }); }
          finally { Release(sessions); Release(manager); Release(device); }
        }
        return rows;
      } finally { Release(enumerator); }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int SHLoadIndirectString(string source, System.Text.StringBuilder output, uint length, IntPtr reserved);
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface ISessionManager2 {
      [PreserveSig] int GetAudioSessionControl(IntPtr id, uint flags, out object control);
      [PreserveSig] int GetSimpleAudioVolume(IntPtr id, uint flags, out object volume);
      [PreserveSig] int GetSessionEnumerator(out ISessionEnumerator sessions);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface ISessionEnumerator {
      [PreserveSig] int GetCount(out int count);
      [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object control);
    }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface ISessionControl2 {
      [PreserveSig] int GetState(out int state);
      [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
      [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
      [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
      [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
      [PreserveSig] int GetGroupingParam(out Guid id);
      [PreserveSig] int SetGroupingParam(IntPtr id, IntPtr context);
      [PreserveSig] int RegisterAudioSessionNotification(IntPtr callback);
      [PreserveSig] int UnregisterAudioSessionNotification(IntPtr callback);
      [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
      [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
      [PreserveSig] int GetProcessId(out uint pid);
      [PreserveSig] int IsSystemSoundsSession();
    }
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface ISimpleAudioVolume {
      [PreserveSig] int SetMasterVolume(float volume, IntPtr context);
      [PreserveSig] int GetMasterVolume(out float volume);
      [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
      [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // Documented MMDevice->waveOut mapping; friendly names and list positions never select sound.
    static string WaveEndpoint(IntPtr deviceOrHandle) {
      IntPtr size = Marshal.AllocHGlobal(IntPtr.Size), buffer = IntPtr.Zero;
      try {
        Marshal.WriteInt64(size, 0); // allocation is at least 8 bytes in the supported x64 launcher.
        if (waveOutMessage(deviceOrHandle, QueryIdSize, size, UIntPtr.Zero) != 0) return null;
        int bytes = Marshal.ReadInt32(size);
        if (bytes < 2 || bytes > 65536 || bytes % 2 != 0) return null;
        buffer = Marshal.AllocHGlobal(bytes);
        if (waveOutMessage(deviceOrHandle, QueryId, buffer, new UIntPtr((uint)bytes)) != 0) return null;
        return Marshal.PtrToStringUni(buffer);
      } finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); Marshal.FreeHGlobal(size); }
    }
    static int FindWaveDevice(string id) {
      uint count = waveOutGetNumDevs();
      for (uint i = 0; i < count; i++) if (String.Equals(WaveEndpoint(new IntPtr(i)), id, StringComparison.OrdinalIgnoreCase)) return (int)i;
      return -1;
    }
    static void RequireActive(string id) {
      IMMDeviceEnumerator enumerator = null; IMMDevice device = null;
      try {
        enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator(); Hr(enumerator.GetDevice(id, out device));
        uint state; Hr(device.GetState(out state)); if (state != 1) throw new InvalidOperationException("Selected output is no longer active: " + id);
      } finally { Release(device); Release(enumerator); }
    }

    static byte[] Signal(string kind, string text) {
      if (kind == "tone") {
        byte[] pcm = new byte[Rate * 6 * 2];
        for (int i = 0; i < pcm.Length / 2; i++) {
          double phase = (i % Rate) / (double)Rate;
          double envelope = phase < .15 ? Math.Min(1, Math.Min(phase / .01, (.15 - phase) / .01)) : 0;
          short sample = (short)(Math.Sin(2 * Math.PI * 660 * i / Rate) * 2500 * envelope);
          pcm[2 * i] = (byte)sample; pcm[2 * i + 1] = (byte)(sample >> 8);
        }
        return pcm;
      }
      if (kind != "tts" || String.IsNullOrWhiteSpace(text) || text.Length > 1000) throw new ArgumentException("TTS requires 1-1000 characters.");
      using (var stream = new MemoryStream()) using (var synth = new SpeechSynthesizer()) {
        // Synthesize to PCM memory only. Never use SetOutputToDefaultAudioDevice or SAPI output-token guessing.
        synth.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(Rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        synth.Volume = 30; // This synthesis gain does not modify an endpoint or system volume.
        using (var completed = new ManualResetEvent(false)) {
          Exception failure = null;
          synth.SpeakCompleted += delegate(object sender, SpeakCompletedEventArgs args) { failure = args.Error; completed.Set(); };
          synth.SpeakAsync(text);
          var timeout = Stopwatch.StartNew();
          while (!completed.WaitOne(20)) {
            if (cancelled || timeout.ElapsedMilliseconds > 60000) { synth.SpeakAsyncCancelAll(); CheckCancel(); throw new TimeoutException("Local speech synthesis exceeded 60 seconds."); }
          }
          if (failure != null) throw failure;
        }
        synth.SetOutputToNull(); CheckCancel();
        if (stream.Length == 0 || stream.Length > Rate * 2 * 120) throw new InvalidOperationException("Speech output is empty or exceeds two minutes.");
        return stream.ToArray();
      }
    }

    sealed class Output : IDisposable {
      public string Id; public int Delay; public IntPtr Handle, Header, Data;
      bool prepared;
      public Output(string id, int delay, byte[] pcm) {
        Id = id; Delay = delay;
        try {
          RequireActive(id); int waveId = FindWaveDevice(id);
          if (waveId < 0) throw new InvalidOperationException("Selected endpoint has no exact waveOut mapping: " + id);
          var format = new WaveFormat { tag = 1, channels = 1, samplesPerSec = Rate, avgBytesPerSec = Rate * 2, blockAlign = 2, bitsPerSample = 16, extraSize = 0 };
          Mm(waveOutOpen(out Handle, (uint)waveId, ref format, IntPtr.Zero, IntPtr.Zero, 0), "Open selected output");
          // waveOutMessage accepts a device ID, NOT an open handle. Resolve the handle with waveOutGetID first.
          uint openedId; Mm(waveOutGetID(Handle, out openedId), "Resolve opened output ID");
          if (!String.Equals(WaveEndpoint(new IntPtr(openedId)), id, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Opened output identity could not be verified; no audio queued.");
          Mm(waveOutPause(Handle), "Pause output for scheduling");
          int silenceBytes = checked(delay * Rate / 1000 * 2);
          byte[] delayed = new byte[checked(pcm.Length + silenceBytes)]; Buffer.BlockCopy(pcm, 0, delayed, silenceBytes, pcm.Length);
          Data = Marshal.AllocHGlobal(delayed.Length); Marshal.Copy(delayed, 0, Data, delayed.Length);
          var header = new WaveHeader { data = Data, bufferLength = (uint)delayed.Length };
          Header = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WaveHeader))); Marshal.StructureToPtr(header, Header, false);
          Mm(waveOutPrepareHeader(Handle, Header, (uint)Marshal.SizeOf(typeof(WaveHeader))), "Prepare selected output"); prepared = true;
          Mm(waveOutWrite(Handle, Header, (uint)Marshal.SizeOf(typeof(WaveHeader))), "Queue selected output");
        } catch { Dispose(); throw; }
      }
      public bool Done { get { return (((WaveHeader)Marshal.PtrToStructure(Header, typeof(WaveHeader))).flags & 1) != 0; } }
      public void Dispose() {
        var errors = new List<string>(); bool mayFree = !prepared;
        if (Handle != IntPtr.Zero) {
          uint reset = waveOutReset(Handle); if (reset != 0) errors.Add("reset=" + reset);
          if (prepared) {
            uint unprepare = waveOutUnprepareHeader(Handle, Header, (uint)Marshal.SizeOf(typeof(WaveHeader)));
            mayFree = unprepare == 0;
            if (!mayFree) errors.Add("unprepare=" + unprepare + "; queued native memory retained until process exit");
          }
          uint close = waveOutClose(Handle); if (close != 0) errors.Add("close=" + close); else Handle = IntPtr.Zero;
        }
        // A failed unprepare may mean the driver still owns both buffers. Never free them in that state.
        if (mayFree) {
          if (Header != IntPtr.Zero) { Marshal.FreeHGlobal(Header); Header = IntPtr.Zero; }
          if (Data != IntPtr.Zero) { Marshal.FreeHGlobal(Data); Data = IntPtr.Zero; }
        }
        if (errors.Count != 0) throw new InvalidOperationException("Windows output cleanup failed for " + Id + ": " + String.Join(", ", errors));
      }
    }

    static void Play(Dictionary<string, object> r) {
      object raw; if (!r.TryGetValue("outputs", out raw) || !(raw is IList)) throw new ArgumentException("Select outputs.");
      var requested = (IList)raw; if (requested.Count < 1 || requested.Count > 32) throw new ArgumentException("Select 1-32 outputs.");
      var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var selections = new List<KeyValuePair<string, int>>();
      foreach (object item in requested) {
        var output = item as Dictionary<string, object>; if (output == null) throw new ArgumentException("Invalid output selection.");
        string id = Text(output, "id"); object delayValue;
        if (id.Length == 0 || id.Length > 4096 || !ids.Add(id) || !output.TryGetValue("delayMs", out delayValue)) throw new ArgumentException("Invalid or repeated native endpoint ID.");
        double delay = Convert.ToDouble(delayValue);
        if (Double.IsNaN(delay) || delay < 0 || delay > 5000 || delay != Math.Floor(delay)) throw new ArgumentException("Output delay must be a whole number from 0 to 5000 ms.");
        RequireActive(id); selections.Add(new KeyValuePair<string, int>(id, (int)delay));
      }
      Emit(new { type = "preparing", host = Environment.MachineName, audibleVerified = false });
      byte[] pcm = Signal(Text(r, "kind"), Text(r, "text")); CheckCancel();
      var outputs = new List<Output>();
      try {
        foreach (var selection in selections) { CheckCancel(); outputs.Add(new Output(selection.Key, selection.Value, pcm)); }
        // All selected outputs have opened and queued successfully while paused. A failure starts none.
        long target = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
        Emit(new { type = "scheduled", targetStartTime = target, durationMs = pcm.Length * 1000L / (Rate * 2), audibleVerified = false });
        var wait = Stopwatch.StartNew(); while (wait.ElapsedMilliseconds < 1000) { CheckCancel(); Thread.Sleep(5); }
        foreach (var output in outputs) RequireActive(output.Id);
        foreach (var output in outputs) {
          CheckCancel(); Mm(waveOutRestart(output.Handle), "Start selected output");
          Emit(new { type = "submitted", endpointId = output.Id, delayMs = output.Delay, submittedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), audibleVerified = false });
        }
        var deadline = Stopwatch.StartNew(); int deadlineMs = checked((int)(pcm.Length * 1000L / (Rate * 2) + 10000));
        while (true) {
          CheckCancel(); bool done = true;
          foreach (var output in outputs) { RequireActive(output.Id); if (!output.Done) done = false; }
          if (done) break;
          if (deadline.ElapsedMilliseconds > deadlineMs) throw new TimeoutException("Windows output did not finish within the expected duration.");
          Thread.Sleep(25);
        }
      } finally {
        var cleanupErrors = new List<string>();
        foreach (var output in outputs) { try { output.Dispose(); } catch (Exception ex) { cleanupErrors.Add(ex.Message); } }
        if (cleanupErrors.Count != 0) throw new InvalidOperationException(String.Join("; ", cleanupErrors));
      }
      // Completion is emitted only after all headers and device handles were released successfully.
      Emit(new { type = "rendered", host = Environment.MachineName, audibleVerified = false });
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IMMDeviceEnumerator {
      [PreserveSig] int EnumAudioEndpoints(int flow, uint state, out IMMDeviceCollection devices);
      [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
      [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
      [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
      [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IMMDeviceCollection {
      [PreserveSig] int GetCount(out uint count);
      [PreserveSig] int Item(uint index, out IMMDevice device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IMMDevice {
      [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr activation, [MarshalAs(UnmanagedType.IUnknown)] out object result);
      [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
      [PreserveSig] int GetId(out IntPtr id);
      [PreserveSig] int GetState(out uint state);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IPropertyStore {
      [PreserveSig] int GetCount(out uint count);
      [PreserveSig] int GetAt(uint index, out PropertyKey key);
      [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
      [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
      [PreserveSig] int Commit();
    }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr pointer; }
    [StructLayout(LayoutKind.Sequential, Pack = 2)] struct WaveFormat { public ushort tag, channels; public uint samplesPerSec, avgBytesPerSec; public ushort blockAlign, bitsPerSample, extraSize; }
    [StructLayout(LayoutKind.Sequential)] struct WaveHeader { public IntPtr data; public uint bufferLength, bytesRecorded; public UIntPtr user; public uint flags, loops; public IntPtr next; public UIntPtr reserved; }
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
    [DllImport("winmm.dll")] static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll")] static extern uint waveOutMessage(IntPtr device, uint message, IntPtr p1, UIntPtr p2);
    [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr handle, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern uint waveOutGetID(IntPtr handle, out uint id);
    [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutPause(IntPtr handle);
    [DllImport("winmm.dll")] static extern uint waveOutRestart(IntPtr handle);
    [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr handle);
  }
}
