// Native routing: Windows endpoint volume is authoritative; owned PCM has unity gain except the route LED ramp.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpeakerBlast {
 public static class LiveAudio {
  static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
  static readonly object Gate = new object();
  static volatile bool stopping;
  static volatile bool syncEnabled=true;
  static bool syncPlanChanged;
  static string routeId;
  static int sourceLatencyMs;
  static readonly Queue<Dictionary<string,object>> Controls=new Queue<Dictionary<string,object>>();
  // Endpoint opens finished on a worker thread, adopted by the capture loop (guarded by Gate).
  sealed class Opened { public string Token; public List<Output> Outputs; public Exception Error; }
  static readonly Queue<Opened> OpenedOutputs=new Queue<Opened>();
  static readonly HashSet<string> Opening=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  static void Emit(object v) { lock(Gate) { Console.WriteLine(Json.Serialize(v)); Console.Out.Flush(); } }
  static void Hr(int v) { Marshal.ThrowExceptionForHR(v); }
  static void Mm(uint v) { if(v!=0) throw new InvalidOperationException("WinMM failed: "+v); }
  static void Release(object v) { if(v!=null && Marshal.IsComObject(v)) Marshal.ReleaseComObject(v); }
  static string Text(Dictionary<string,object> r,string key) { object v; return r.TryGetValue(key,out v) && v is string ? (string)v : ""; }
  [MTAThread] public static int Main() {
   try {
    var r=Json.Deserialize<Dictionary<string,object>>(Console.ReadLine() ?? "");
    if(Text(r,"action")=="probe") { Probe(); return 0; }
    if(Text(r,"action")=="endpoint") {
     string endpointId=Text(r,"id");if(endpointId=="$master")endpointId=DefaultId();
     using(var panel=new WindowsPanel()){
      var state=panel.SetAsync(endpointId,r.ContainsKey("volume")?(double?)Convert.ToDouble(r["volume"]):null,r.ContainsKey("enabled")?(bool?)Convert.ToBoolean(r["enabled"]):null).GetAwaiter().GetResult();
      Emit(new{type="endpoint",host=Environment.MachineName,state=state});
     }return 0;
    }
    if(Text(r,"action")!="live" || !String.Equals(Text(r,"host"),Environment.MachineName,StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Invalid live request or host.");
    routeId=Text(r,"requestId");stopping=false;syncEnabled=!r.ContainsKey("syncEnabled")||(r["syncEnabled"] is bool&&(bool)r["syncEnabled"]);
    var reader=new Thread(delegate() {
     try { string line; while((line=Console.ReadLine())!=null) {
      if(line=="stop") break;
      var command=Json.Deserialize<Dictionary<string,object>>(line);
      string action=Text(command,"action");
      if(action!="output"&&action!="sync"&&action!="delay"&&action!="master"&&action!="latency"&&action!="membership") break;
      lock(Gate) Controls.Enqueue(command);
     }} catch {} finally { stopping=true; }
    }); reader.IsBackground=true; reader.Start();
    Run(r); Emit(new {type="stopped",host=Environment.MachineName,ownedStreamsClosed=true,originalTransportUnchanged=true,audibleVerified=false}); return 0;
   } catch(Exception ex) { Emit(new {type="error",error=ex.Message,audibleVerified=false}); return 1; }
  }
  static string Id(IDevice device) { IntPtr p; Hr(device.GetId(out p)); try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); } }
  static string DefaultId() { IEnum e=null; IDevice d=null; try { e=(IEnum)new Enumerator(); Hr(e.GetDefaultAudioEndpoint(0,1,out d)); return Id(d); } finally { Release(d); Release(e); } }
  static IDevice GetDevice(string id) { IEnum e=null; try { e=(IEnum)new Enumerator(); IDevice d; Hr(e.GetDevice(id,out d)); uint state; Hr(d.GetState(out state)); if(state!=1) { Release(d); throw new InvalidOperationException("Endpoint no longer active: "+id); } return d; } finally { Release(e); } }
  static void Probe() {
   string primary=DefaultId(); var peaks=new List<object>(); IEnum e=null; ICollection c=null;
   try {
    e=(IEnum)new Enumerator(); Hr(e.EnumAudioEndpoints(0,1,out c)); uint n; Hr(c.GetCount(out n));
    for(uint i=0;i<n;i++) { IDevice d=null; object meter=null;
     try { Hr(c.Item(i,out d)); string id=Id(d); float peak=0; Guid iid=typeof(IMeter).GUID;
      try { Hr(d.Activate(ref iid,23,IntPtr.Zero,out meter)); Hr(((IMeter)meter).GetPeakValue(out peak)); } catch {}
      using(var level=new SourceControl(id))peaks.Add(new {id=id,peak=peak,endpoint=level.EndpointState(),isDefault=String.Equals(id,primary,StringComparison.OrdinalIgnoreCase)});
     } finally { Release(meter); Release(d); }
    }
   } finally { Release(c); Release(e); }
   Emit(new {type="probe",host=Environment.MachineName,sourceId=primary,peaks=peaks,observedAt=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),audibleVerified=false});
  }
  sealed class Packet { public byte[] Pcm; public long At,SourceFrame; public Packet(byte[] pcm,long at,long sourceFrame) { Pcm=pcm;At=at;SourceFrame=sourceFrame; } }
  sealed class Buffer {
   public IntPtr Header,Data; public int Frames; public bool Prepared;
   public Buffer(byte[] pcm) {
    try { Frames=pcm.Length/4; Data=Marshal.AllocHGlobal(pcm.Length); Marshal.Copy(pcm,0,Data,pcm.Length);
     Header=Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Header))); Marshal.StructureToPtr(new Header { data=Data,bufferLength=(uint)pcm.Length },Header,false);
    } catch { Free(); throw; }
   }
   public bool Done { get { return (((Header)Marshal.PtrToStructure(Header,typeof(Header))).flags & 1)!=0; } }
   public void Free() { if(Header!=IntPtr.Zero) { Marshal.FreeHGlobal(Header);Header=IntPtr.Zero; } if(Data!=IntPtr.Zero) { Marshal.FreeHGlobal(Data);Data=IntPtr.Zero; } }
  }
  sealed class Output : IDisposable {
   public string Id; public int Delay,ManualDelay,Latency,Compensation,ClockCompensation,OffsetUpdates; public long Submitted,Completed; public int Drops; public IntPtr Handle;public bool Enabled=true,Available,FixedDelayOnly;public string UnavailableReason;public double Peak,LagMs,ErrorMs;public double Volume{get{try{return Endpoint==null?0:Endpoint.Level();}catch{return 0;}}}public SourceControl Endpoint;public bool ClockValid;public readonly DriftController Controller=new DriftController();
   public bool SaturationRepicked,Saturated;public long SettleUntil;
   readonly List<Buffer> buffers=new List<Buffer>();readonly Queue<Packet> pending=new Queue<Packet>();readonly int rate;
   readonly FrameLedger ledger=new FrameLedger();readonly MedianClock lagFilter=new MedianClock();readonly NAudio.Dsp.WdlResampler resampler=new NAudio.Dsp.WdlResampler();
   long epochSubmitted,lastInputEnd;double sourceCursor,enabledGain=1;bool feedStarted;uint previousRaw;long wraps;public int GapResets;public long EpochFrames {get{return epochSubmitted;}}
   public Output(string id,int delay,int sampleRate){
    Id=id;Delay=ManualDelay=delay;rate=sampleRate;
    resampler.SetMode(true,2,false);resampler.SetFeedMode(true);resampler.SetRates(rate,rate);
    CheckAvailability();
   }
   void OpenExact(){
    var device=GetDevice(Id);Release(device);string id=Id;
    int waveId=-1;for(uint i=0;i<waveOutGetNumDevs();i++)if(String.Equals(WaveId(i),id,StringComparison.OrdinalIgnoreCase)){waveId=(int)i;break;}
    if(waveId<0)throw new InvalidOperationException("No exact native render mapping: "+id);
    var format=new Format{tag=1,channels=2,rate=(uint)rate,avg=(uint)(rate*4),align=4,bits=16};
    Mm(waveOutOpen(out Handle,(uint)waveId,ref format,IntPtr.Zero,IntPtr.Zero,0));NameOwnSessions(id);
    try{uint opened;Mm(waveOutGetID(Handle,out opened));if(!String.Equals(WaveId(opened),id,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Opened endpoint identity mismatch.");}
    catch{Dispose();throw;}
    try{Endpoint=new SourceControl(id);}catch{Dispose();throw;}
    ledger.Clear();lagFilter.Clear();resampler.Reset();feedStarted=false;epochSubmitted=0;previousRaw=0;wraps=0;Submitted=Completed=0;ClockCompensation=0;ClockValid=false;Controller.Reset();Available=true;UnavailableReason=null;
   }
   public void Unavailable(Exception error){Available=false;UnavailableReason=error.Message;pending.Clear();ClockValid=false;ClockCompensation=0;Peak=0;Controller.Reset();try{Dispose();}catch(Exception cleanup){UnavailableReason+="; "+cleanup.Message;}}
   public void CheckAvailability(){try{var device=GetDevice(Id);Release(device);if(!Available){Dispose();OpenExact();}}catch(Exception error){Unavailable(error);}}
   public object EndpointState(){if(!Available||Endpoint==null)return null;try{return Endpoint.EndpointState();}catch(Exception error){Unavailable(error);return null;}}
   public void PumpAvailable(long now){if(!Available)return;try{Pump(now);}catch(Exception error){Unavailable(error);}}
   public void Enqueue(Packet p){if(!Available)return;pending.Enqueue(p);if(pending.Count>1500)throw new InvalidOperationException("Capture queue exceeded bounded delay storage.");}
   // Mute the PCM, retaining the output handle, queue, ledger and resampler timeline.
   public void SetEnabled(bool enabled){Enabled=enabled;}
   // A delay change keeps the device queue, ledger and playback clock. A longer delay holds the feed (silence for the
   // difference); a shorter one skips the difference from the pending queue. Either way the next audio ramps in from zero.
   // waveOutReset here flushed queued audio and invalidated the clock, so every correction re-measured and re-corrected (10-19).
   public void SetDelay(int ms,long now){if(ms==Delay)return;Delay=ms;while(pending.Count>1&&pending.Peek().At<now-Delay){pending.Dequeue();Drops++;}enabledGain=0;lagFilter.Clear();SettleUntil=now+2500;}
   public void ClearLag(){lagFilter.Clear();}
   public void ObserveClock(double sourceNow){
    if(!Available||epochSubmitted<rate/5){ClockValid=false;return;}
    var time=new MmTime{type=2};uint result=waveOutGetPosition(Handle,ref time,(uint)Marshal.SizeOf(typeof(MmTime)));
    if(result!=0){ClockValid=false;return;}
    if(time.value<previousRaw&&previousRaw-time.value>0x80000000)wraps+=4294967296L;previousRaw=time.value;
    long raw=wraps+time.value,frame;
    if(time.type==2)frame=raw;else if(time.type==4)frame=raw/4;else if(time.type==1)frame=(long)(raw*rate/1000.0);else{ClockValid=false;return;}
    double played;ClockValid=ledger.SourceAt(frame,out played);if(ClockValid)LagMs=lagFilter.Push((sourceNow-played)*1000.0/rate);
   }
   public void Pump(long now){
    Reap();
    while(pending.Count>0&&pending.Peek().At+Delay<=now){
     // Endpoint capture cannot hold back the original speaker. Keep the native render queue
     // within 100 ms (PDR Part 2a): 50 ms dropped Hisense packets 7 per 30 s on 10-29, rather than allowing a 333 ms
     // backlog after a render stall. Discard incoming stale copies while that queue drains;
     // never reset the device or flush audio already queued to it.
     if(Submitted-Completed>rate/10){pending.Dequeue();Drops++;continue;}
     var p=pending.Dequeue();int inputFrames=p.Pcm.Length/4;
     if(!feedStarted||Math.Abs(p.SourceFrame-lastInputEnd)>4){if(feedStarted)GapResets++;resampler.Reset();sourceCursor=p.SourceFrame;feedStarted=true;}
     lastInputEnd=p.SourceFrame+inputFrames;double outputRate=rate*(1+Controller.Ppm/1000000.0);resampler.SetRates(rate,outputRate);
     float[] input;int offset;int requested=resampler.ResamplePrepare(inputFrames,2,out input,out offset);if(requested!=inputFrames)throw new InvalidOperationException("Resampler input size mismatch.");
     for(int i=0;i<inputFrames*2;i++)input[offset+i]=(short)(p.Pcm[i*2]|(p.Pcm[i*2+1]<<8))/32768.0f;
     int capacity=(int)Math.Ceiling(inputFrames*outputRate/rate)+16;float[] converted=new float[capacity*2];int count=resampler.ResampleOut(converted,0,inputFrames,capacity,2);if(count==0)continue;
     byte[] pcm=new byte[count*4];double target=Enabled?1:0,rampStep=1.0/Math.Max(1,rate/100);
     for(int frame=0;frame<count;frame++){
      enabledGain+=Math.Max(-rampStep,Math.Min(rampStep,target-enabledGain));
      double gain=enabledGain;
      for(int channel=0;channel<2;channel++){int i=frame*2+channel;double v=Math.Max(-1,Math.Min(1,converted[i]*gain));Peak=Math.Max(Peak,Math.Abs(v));short value=(short)Math.Round(v*32767);pcm[i*2]=(byte)value;pcm[i*2+1]=(byte)(value>>8);}
     }
     var buffer=new Buffer(pcm);double step=rate/outputRate;ledger.Add(epochSubmitted,count,sourceCursor,step);sourceCursor+=count*step;
     try{Mm(waveOutPrepareHeader(Handle,buffer.Header,(uint)Marshal.SizeOf(typeof(Header))));buffer.Prepared=true;buffers.Add(buffer);Mm(waveOutWrite(Handle,buffer.Header,(uint)Marshal.SizeOf(typeof(Header))));Submitted+=count;epochSubmitted+=count;}
     catch{if(!buffer.Prepared)buffer.Free();throw;}
    }
   }
   void Reap(){for(int i=buffers.Count-1;i>=0;i--)if(buffers[i].Done){var b=buffers[i];Mm(waveOutUnprepareHeader(Handle,b.Header,(uint)Marshal.SizeOf(typeof(Header))));Completed+=b.Frames;b.Free();buffers.RemoveAt(i);}}
   public void Dispose(){if(Endpoint!=null){try{Endpoint.Dispose();}finally{Endpoint=null;}}if(Handle==IntPtr.Zero)return;var errors=new List<string>();uint reset=waveOutReset(Handle);if(reset!=0)errors.Add("reset="+reset);for(int i=buffers.Count-1;i>=0;i--){var b=buffers[i];uint result=waveOutUnprepareHeader(Handle,b.Header,(uint)Marshal.SizeOf(typeof(Header)));if(result==0){b.Free();buffers.RemoveAt(i);}else errors.Add("unprepare="+result);}pending.Clear();uint close=waveOutClose(Handle);if(close==0)Handle=IntPtr.Zero;else errors.Add("close="+close);if(errors.Count>0)throw new InvalidOperationException("Cleanup "+Id+": "+String.Join(", ",errors));}
  }

  sealed class SourceControl : IDisposable {
   public readonly string Id; object volumeObject; IEndpointVolume endpoint;
   static Guid context=new Guid("db9626af-c7f7-4853-851f-2a7fb61f2f89");
   public SourceControl(string id) {Id=id;var device=GetDevice(id);try {Guid iid=typeof(IEndpointVolume).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out volumeObject));endpoint=(IEndpointVolume)volumeObject;}finally{Release(device);}}
   public float Level(){float value;Hr(endpoint.GetMasterVolumeLevelScalar(out value));return value;}
   public bool Muted(){bool value;Hr(endpoint.GetMute(out value));return value;}
   public object EndpointState(){return new{volume=Level(),enabled=!Muted()};}
   public object State(){float level=Level();bool enabled=!Muted();return new{id=Id,enabled=enabled,volume=level,endpointVolume=level,endpointEnabled=enabled,latencyMs=sourceLatencyMs,effectiveGain=1,scope="windowsEndpoint",restoresOnStop=false};}
   // Windows user controls persist. Only ProcessSource owns a temporary handover mute.
   public object RestoreSettings(){return EndpointState();}
   public void Apply(Dictionary<string,object> command){
    if(command.ContainsKey("enabled")){if(!(command["enabled"] is bool))throw new ArgumentException("enabled must be boolean.");Hr(endpoint.SetMute(!(bool)command["enabled"],ref context));}
    if(command.ContainsKey("volume")){float value=Convert.ToSingle(command["volume"]);if(Single.IsNaN(value)||Single.IsInfinity(value)||value<0||value>1)throw new ArgumentException("Volume must be 0-1.");Hr(endpoint.SetMasterVolumeLevelScalar(value,ref context));}
   }
   public void Dispose(){if(endpoint==null)return;Release(volumeObject);volumeObject=null;endpoint=null;}
  }
  static object MasterState(){try{using(var endpoint=new SourceControl(DefaultId()))return endpoint.State();}catch{return null;}}
  static object SourceState(SourceControl source){try{return source==null?null:source.State();}catch{return null;}}
  static object OutputState(Output o){var endpoint=o.EndpointState();return new{id=o.Id,available=o.Available,unavailableReason=o.UnavailableReason,enabled=o.Enabled,volume=o.Volume,delayMs=o.ManualDelay,latencyMs=o.Latency,fixedDelayOnly=o.FixedDelayOnly,compensationMs=o.Compensation,bufferDelayMs=o.Delay,clockCompensationMs=o.ClockCompensation,endpoint=endpoint,effectiveGain=o.Available&&o.Enabled?1:0,scope="ownedStream"};}
  static List<object> OutputStates(List<Output> outputs){var result=new List<object>();foreach(var o in outputs)result.Add(OutputState(o));return result;}
  // LED state does not alter any output's timing plan.
  // Manual delay and the cast-TV latency knob only. No latency equalization and no sync padding.
  static void Rebuffer(List<Output> outputs,long now){
   int earliest=0;foreach(var o in outputs)if(o.Available)earliest=Math.Min(earliest,o.ManualDelay+(o.FixedDelayOnly?o.Latency:0));
   int shift=-earliest;
   foreach(var o in outputs){
    o.Compensation=0;
    if(!o.Available)continue;
    int delay=Math.Max(0,o.ManualDelay+(o.FixedDelayOnly?o.Latency:0)+shift)+o.ClockCompensation;
    if(delay!=o.Delay)o.SetDelay(delay,now);
   }
  }
  static int Milliseconds(Dictionary<string,object> value,string key){double v=Convert.ToDouble(value[key]);if(Double.IsNaN(v)||Double.IsInfinity(v)||v!=Math.Floor(v)||v<(key=="delayMs"?-1000:0)||v>(key=="delayMs"?300:1000))throw new ArgumentException(key+" must be "+(key=="delayMs"?"-1000 to 300":"0 to 1000")+" whole milliseconds.");return (int)v;}
  // A joining output takes the current common shift; healthy peers keep their buffers and
  // compensation (docs/sync-volume-design.md "Device membership"). A lower newcomer offset is
  // clamped at 0 until the next full Rebuffer (availability change) rather than moving peers.
  static void JoinDelay(List<Output> outputs,Output joined,long now){
   int earliest=0;foreach(var o in outputs)if(o!=joined&&o.Available)earliest=Math.Min(earliest,o.ManualDelay+(o.FixedDelayOnly?o.Latency:0));
   if(joined.Available)joined.SetDelay(Math.Max(0,joined.ManualDelay+(joined.FixedDelayOnly?joined.Latency:0)-earliest),now);
  }
  static void AdoptOpened(List<Output> outputs,long now){
   while(true){Opened done;lock(Gate){if(OpenedOutputs.Count==0)return;done=OpenedOutputs.Dequeue();foreach(var o in done.Outputs)Opening.Remove(o.Id);}
    if(done.Error!=null){Emit(new{type="controlError",commandId=done.Token,id="$outputs",error=done.Error.Message});continue;}
    if(stopping){foreach(var o in done.Outputs)try{o.Dispose();}catch{}continue;}
    int added=0;foreach(var o in done.Outputs){if(outputs.Exists(x=>String.Equals(x.Id,o.Id,StringComparison.OrdinalIgnoreCase))){try{o.Dispose();}catch{}continue;}outputs.Add(o);JoinDelay(outputs,o,now);added++;}
    Emit(new{type="control",requestId=routeId,commandId=done.Token,id="$outputs",state=new{added=added,count=outputs.Count},outputs=OutputStates(outputs),audibleVerified=false});
   }
  }
  static void ApplyControls(List<Output> outputs,SourceControl source,int rate,long now) {
   AdoptOpened(outputs,now);
   while(true){Dictionary<string,object> command;lock(Gate){if(Controls.Count==0)return;command=Controls.Dequeue();}
    string id=Text(command,"id"),token=Text(command,"commandId");
    try {
     if(Text(command,"requestId")!=routeId)throw new ArgumentException("Route changed.");
     if(token.Length<8||token.Length>128||id.Length==0)throw new ArgumentException("Invalid control identity.");
     if(Text(command,"action")=="membership"){
      if(id!="$outputs")throw new ArgumentException("Invalid output membership control.");
      var rows=command.ContainsKey("outputs")?command["outputs"] as IList:null;if(rows==null||rows.Count<1||rows.Count>31)throw new ArgumentException("Select 1-31 output additions.");
      var additions=new List<Dictionary<string,object>>();var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach(var output in outputs)ids.Add(output.Id);
      // Validate the entire request before opening anything. Existing identities are idempotent:
      // no handle, queue, enabled state, manual delay or drift controller is touched.
      foreach(object item in rows){var row=item as Dictionary<string,object>;if(row==null)throw new ArgumentException("Invalid output addition.");string outputId=Text(row,"id");
       if(outputId.Length==0||outputId.Length>4096||(source!=null&&String.Equals(outputId,source.Id,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("Choose an additional output endpoint.");
       Milliseconds(row,"delayMs");if(row.ContainsKey("latencyMs"))Milliseconds(row,"latencyMs");
       if(row.ContainsKey("enabled")&&!(row["enabled"] is bool)||row.ContainsKey("fixedDelayOnly")&&!(row["fixedDelayOnly"] is bool))throw new ArgumentException("Output flags must be boolean.");
       bool opening;lock(Gate)opening=Opening.Contains(outputId);
       if(ids.Add(outputId)&&!opening)additions.Add(row);
      }
      if(ids.Count>31)throw new ArgumentException("Select at most 31 additional outputs.");
      if(additions.Count==0){Emit(new{type="control",requestId=routeId,commandId=token,id="$outputs",state=new{added=0,count=outputs.Count},outputs=OutputStates(outputs),audibleVerified=false});continue;}
      // waveOutOpen on a slow or faulty driver must not stall capture for every other output.
      lock(Gate)foreach(var row in additions)Opening.Add(Text(row,"id"));
      ThreadPool.QueueUserWorkItem(delegate{
       var opened=new List<Output>();Exception failure=null;
       try{foreach(var row in additions){var output=new Output(Text(row,"id"),Milliseconds(row,"delayMs"),rate);opened.Add(output);
         if(row.ContainsKey("enabled"))output.SetEnabled((bool)row["enabled"]);
         if(row.ContainsKey("latencyMs"))output.Latency=Milliseconds(row,"latencyMs");
         if(row.ContainsKey("fixedDelayOnly"))output.FixedDelayOnly=(bool)row["fixedDelayOnly"];
        }}catch(Exception ex){failure=ex;foreach(var output in opened)try{output.Dispose();}catch{}}
       lock(Gate){if(failure!=null)foreach(var row in additions)Opening.Remove(Text(row,"id"));OpenedOutputs.Enqueue(new Opened{Token=token,Outputs=failure==null?opened:new List<Output>(),Error=failure});}
      });continue;
     }
     if(Text(command,"action")=="sync"){if(!(command["enabled"] is bool))throw new ArgumentException("Sync enabled must be boolean.");syncEnabled=(bool)command["enabled"];Emit(new{type="control",requestId=routeId,commandId=token,id="$sync",state=new{enabled=syncEnabled,scope="windowsTimeline"}});continue;}
     if(command.ContainsKey("enabled")&&!(command["enabled"] is bool))throw new ArgumentException("enabled must be boolean.");
     if(command.ContainsKey("volume")){double v=Convert.ToDouble(command["volume"]);if(Double.IsNaN(v)||Double.IsInfinity(v)||v<0||v>1)throw new ArgumentException("Volume must be 0-1.");}
     object state;
     if(id=="$master"){
      using(var endpoint=new SourceControl(DefaultId())){endpoint.Apply(command);state=endpoint.State();}
     }else if(source!=null&&String.Equals(id,source.Id,StringComparison.OrdinalIgnoreCase)){
      if(command.ContainsKey("delayMs"))throw new ArgumentException("Use Main latency to align copies with the original speaker.");
      if(command.ContainsKey("latencyMs")){sourceLatencyMs=Milliseconds(command,"latencyMs");syncPlanChanged=true;foreach(var output in outputs){output.ClockCompensation=0;output.Controller.Reset();}Rebuffer(outputs,now);}
      source.Apply(command);state=source.State();
     }else{
      Output output=outputs.Find(o=>String.Equals(o.Id,id,StringComparison.OrdinalIgnoreCase));if(output==null)throw new ArgumentException("Output is not in the current route.");
      if(command.ContainsKey("volume")){if(output.Endpoint==null)throw new InvalidOperationException("Output is unavailable.");output.Endpoint.Apply(new Dictionary<string,object>{{"volume",command["volume"]}});}
      if(command.ContainsKey("enabled"))output.SetEnabled((bool)command["enabled"]);
      if(command.ContainsKey("delayMs"))output.ManualDelay=Milliseconds(command,"delayMs");
      if(command.ContainsKey("latencyMs"))output.Latency=Milliseconds(command,"latencyMs");
      if(command.ContainsKey("fixedDelayOnly")){if(!(command["fixedDelayOnly"] is bool))throw new ArgumentException("fixedDelayOnly must be boolean.");bool value=(bool)command["fixedDelayOnly"];if(value!=output.FixedDelayOnly){output.FixedDelayOnly=value;output.ClockCompensation=0;output.Controller.Reset();syncPlanChanged=true;}}
      if(command.ContainsKey("delayMs")||command.ContainsKey("latencyMs")||command.ContainsKey("fixedDelayOnly"))Rebuffer(outputs,now);state=OutputState(output);
     }
     Emit(new{type="control",requestId=routeId,commandId=token,id=id,state=state,master=MasterState(),sourceControl=SourceState(source),outputs=OutputStates(outputs),audibleVerified=false});
    }catch(Exception ex){Emit(new{type="controlError",commandId=token,id=id,error=ex.Message});}
   }
  }


  sealed class SyncEngine {
   readonly int rate;double reference=Double.NaN,lastUpdate,warmUntil=1800;int good;bool wasEnabled=true,degraded;long waitingSince=-1,clockSampleElapsedMs=-1;HashSet<string> members=new HashSet<string>();public double Spread,SourceAgeMs;public string Phase="measuring";public double ReferenceLag{get{return reference;}}
   public SyncEngine(int sampleRate){rate=sampleRate;}
   public void Update(List<Output> outputs,long frame,ulong qpc,long fallbackFrame,ulong fallbackQpc,long elapsed){
    // With Auto sync off, no WinMM clock observation, clock filtering or membership allocations.
    if(!syncEnabled){if(wasEnabled){reference=Double.NaN;good=0;foreach(var output in outputs)output.Controller.Reset();wasEnabled=false;}Phase="off";return;}
    if(!wasEnabled){wasEnabled=true;warmUntil=Math.Max(warmUntil,elapsed+1000);}
    var current=new HashSet<string>(outputs.FindAll(o=>o.Available).ConvertAll(o=>o.Id));bool membershipChanged=!current.SetEquals(members);
    // A plan change re-measures everyone. A membership change re-picks the reference only; outputs that stay keep
    // their rate correction and compensation, and only an arrival starts from zero.
    if(syncPlanChanged||membershipChanged){bool plan=syncPlanChanged;syncPlanChanged=false;reference=Double.NaN;good=0;warmUntil=Math.Max(warmUntil,elapsed+1500);foreach(var output in outputs){if(plan||!members.Contains(output.Id)){output.Controller.Reset();output.OffsetUpdates=0;}if(membershipChanged){output.SaturationRepicked=false;output.Saturated=false;}}}members=current;
    // Packets without a usable device timestamp still carry audio. Their receipt time is a noisier timeline (median-filtered
    // per output); it shifts every lag equally, so a switch between the two re-picks the reference. 10-17/18: endpoint
    // 4c35c576 kept the old gate shut for hours while audio flowed and the copies drifted ~250 ms apart.
    ulong now=QpcNow();SourceAgeMs=((double)now-qpc)/10000.0;bool fresh=qpc>0&&Math.Abs(SourceAgeMs)<100;
    bool usable=fresh||(fallbackQpc>0&&Math.Abs(((double)now-fallbackQpc)/10000.0)<100);
    if(!usable){
     // No packets: hold reference, compensation and rate correction; after 5 s stop correcting rate on stale data.
     if(waitingSince<0)waitingSince=elapsed;else if(elapsed-waitingSince>5000)foreach(var output in outputs)output.Controller.Reset();
     warmUntil=Math.Max(warmUntil,elapsed+1000);Phase="waiting for source clock";return;
    }
    waitingSince=-1;
    // Packets queued under the previous frame origin keep playing until each output's delay plus its device queue drains.
    if(!fresh!=degraded){degraded=!fresh;reference=Double.NaN;good=0;int longest=0;foreach(var output in outputs)longest=Math.Max(longest,output.Delay);warmUntil=Math.Max(warmUntil,elapsed+1500+longest+400);foreach(var output in outputs){output.ClearLag();output.OffsetUpdates=0;}}
    double sourceNow=fresh?SourceClock.At(frame,qpc,now,rate):SourceClock.At(fallbackFrame,fallbackQpc,now,rate);foreach(var output in outputs)output.ObserveClock(sourceNow);
    if(elapsed-lastUpdate<250)return;double seconds=lastUpdate==0?.25:Math.Min(1,(elapsed-lastUpdate)/1000.0);lastUpdate=elapsed;
    var enabled=outputs.FindAll(o=>o.Available);if(enabled.Count==0){Phase="waiting for routed outputs";reference=Double.NaN;Spread=0;foreach(var output in outputs)output.Controller.Reset();return;}
    // A cast/Miracast output can lack a readable playback clock. It keeps its fixed delay and receiver latency
    // and is left out of drift correction instead of resetting every other output.
    var active=enabled.FindAll(o=>o.ClockValid&&!o.FixedDelayOnly);foreach(var o in enabled)if(!o.ClockValid||o.FixedDelayOnly){o.Controller.Reset();o.OffsetUpdates=0;}
    string untimed=active.Count<enabled.Count?" ("+(enabled.Count-active.Count)+" output(s) use fixed delay only)":"";
    // One clock-valid copy is still a usable timeline. In endpoint mode the original
    // speaker is outside this pipeline; a fixed-delay TV or a departed virtual endpoint
    // must not freeze the remaining copy's controller or leave a stale spread on screen.
    if(active.Count==0){Phase="waiting for playback clocks"+untimed;reference=Double.NaN;Spread=0;good=0;warmUntil=Math.Max(warmUntil,elapsed+1000);return;}
    if(elapsed<warmUntil){Phase="measuring";return;}
    // Median-filtered base lags retain applied clock compensation, excluding manual delay.
    double min=Double.MaxValue,max=Double.MinValue;foreach(var o in active){double baseLag=o.LagMs-(o.Delay-o.ClockCompensation)+o.Latency;min=Math.Min(min,baseLag);max=Math.Max(max,baseLag);}
    // A re-pick keeps every output's compensation and waits until no correction is still playing out.
    if(Double.IsNaN(reference)){if(active.Exists(o=>elapsed<o.SettleUntil)){Phase="measuring";return;}reference=sourceLatencyMs>0?sourceLatencyMs:max;}
    Spread=max-min;clockSampleElapsedMs=elapsed;bool repick=false;
    foreach(var o in active){
     o.ErrorMs=o.LagMs-(o.Delay-o.ClockCompensation)+o.Latency-reference;
     // A correction is not repeated until its effect has reached the speaker and been measured.
     if(elapsed<o.SettleUntil)continue;
     if(Math.Abs(o.ErrorMs)<=20){o.Saturated=false;o.OffsetUpdates=0;o.Controller.Update(o.ErrorMs,seconds);continue;}
     // Saturation only holds while compensation is still at its 500 ms limit; normalization can free headroom.
     if(o.ClockCompensation<500){o.Saturated=false;o.SaturationRepicked=false;}
     if(o.Saturated){o.Controller.Reset();continue;}
     o.Controller.Reset();int direction=o.ErrorMs<0?-1:1;o.OffsetUpdates=Math.Sign(o.OffsetUpdates)==direction?o.OffsetUpdates+direction:direction;
     if(Math.Abs(o.OffsetUpdates)<8)continue;o.OffsetUpdates=0;
     if(direction>0){
      if(o.ClockCompensation>0){int reduced=Math.Min(o.ClockCompensation,(int)Math.Round(o.ErrorMs));o.ClockCompensation-=reduced;Rebuffer(outputs,elapsed);o.Controller.Reset();Emit(new{type="syncCorrect",id=o.Id,addedMs=-reduced,reason="offset"});}
      else if(sourceLatencyMs==0){repick=true;Emit(new{type="syncCorrect",id=o.Id,reason="repick"});}
      continue;
     }
     if(o.ClockCompensation==500){
      if(!o.SaturationRepicked){o.SaturationRepicked=true;repick=true;Emit(new{type="syncCorrect",id=o.Id,reason="saturated"});}
      else o.Saturated=true;
      continue;
     }
     int before=o.ClockCompensation;o.ClockCompensation=Math.Max(0,Math.Min(500,o.ClockCompensation+(int)Math.Round(-o.ErrorMs)));
     Rebuffer(outputs,elapsed);o.Controller.Reset();Emit(new{type="syncCorrect",id=o.Id,addedMs=o.ClockCompensation-before,reason="offset"});
    }
    if(repick){reference=Double.NaN;good=0;}
    if(Spread<=5&&!repick)good++;else good=0;
    // Compensation every copy shares is latency behind the unmeasured main speaker. Once aligned and settled, and only when
    // it is worth one ramped skip (>=50 ms), remove it and move the reference with it. 10-19: doing this at every re-pick
    // without moving the reference skipped ~500 ms every ~3.5 s.
    if(sourceLatencyMs==0&&good>=8&&active.TrueForAll(o=>o.ClockCompensation>=50&&elapsed>=o.SettleUntil)){int smallest=Int32.MaxValue;foreach(var o in active)smallest=Math.Min(smallest,o.ClockCompensation);foreach(var o in active){o.ClockCompensation-=smallest;Emit(new{type="syncCorrect",id=o.Id,addedMs=-smallest,reason="normalize"});}reference-=smallest;good=0;Rebuffer(outputs,elapsed);}Phase=(active.Exists(o=>o.Saturated)?"offset beyond 500 ms correction limit":sourceLatencyMs>0&&active.Exists(o=>o.ErrorMs>20&&o.ClockCompensation==0)?"copy arrives after main; increase Main latency":active.Exists(o=>Math.Abs(o.ErrorMs)>20)?"correcting offset":good>=8?(sourceLatencyMs>0?"aligned to main latency setting":active.Count==1?"one timed copy (main latency unset)":"copies aligned (main latency unset)"):"aligning")+untimed+(degraded?" (degraded: source timestamps unusable)":"");
   }
   public object State(List<Output> outputs){var reports=new List<object>();foreach(var o in outputs)reports.Add(new{id=o.Id,clockValid=o.ClockValid,fixedDelayOnly=o.FixedDelayOnly,alignmentIncluded=syncEnabled&&o.Available&&o.ClockValid&&!o.FixedDelayOnly,lagMs=o.LagMs,baseLagMs=o.LagMs-(o.Delay-o.ClockCompensation),manualDelayMs=o.ManualDelay,latencyMs=o.Latency,compensationMs=o.Compensation,bufferDelayMs=o.Delay,clockCompensationMs=o.ClockCompensation,estimatedArrivalMs=o.LagMs+o.Latency,phaseErrorMs=o.ErrorMs,rateCorrectionPpm=o.Controller.Ppm,sourceGapResets=o.GapResets});return new{enabled=syncEnabled,phase=Phase,referenceLagMs=Double.IsNaN(reference)?(double?)null:reference,spreadMs=Spread,clockSampleElapsedMs=clockSampleElapsedMs,acousticVerified=false,sourceClockAgeMs=SourceAgeMs,clockMethod="WinMM played samples mapped to WASAPI source-frame/QPC history",outputs=reports};}
  }
  static ulong QpcNow(){return (ulong)(Stopwatch.GetTimestamp()*(10000000.0/Stopwatch.Frequency));}

  static string WaveId(uint device) {
   IntPtr size=Marshal.AllocHGlobal(8),p=IntPtr.Zero;
   try { Marshal.WriteInt64(size,0);if(waveOutMessage(new IntPtr(device),0x0812,size,UIntPtr.Zero)!=0)return null;int n=Marshal.ReadInt32(size);if(n<2||n>65536||n%2!=0)return null;
    p=Marshal.AllocHGlobal(n);if(waveOutMessage(new IntPtr(device),0x0811,p,new UIntPtr((uint)n))!=0)return null;return Marshal.PtrToStringUni(p);
   } finally { if(p!=IntPtr.Zero)Marshal.FreeHGlobal(p);Marshal.FreeHGlobal(size); }
  }
  static byte[] ConvertPcm(IntPtr p,uint frames,uint flags,int channels,int align,int bits,bool floating,out double peak) {
   peak=0;byte[] pcm=new byte[checked((int)frames*4)];if((flags&2)!=0)return pcm;
   byte[] raw=new byte[checked((int)frames*align)];Marshal.Copy(p,raw,0,raw.Length);int sampleBytes=bits/8;
   for(int f=0;f<(int)frames;f++)for(int ch=0;ch<2;ch++) {
    int offset=f*align+Math.Min(ch,channels-1)*sampleBytes;double v;
    if(floating)v=BitConverter.ToSingle(raw,offset);
    else if(bits==16)v=BitConverter.ToInt16(raw,offset)/32768.0;
    else if(bits==24) { int x=raw[offset]|(raw[offset+1]<<8)|(raw[offset+2]<<16);if((x&0x800000)!=0)x|=unchecked((int)0xff000000);v=x/8388608.0; }
    else v=BitConverter.ToInt32(raw,offset)/2147483648.0;
    if(Double.IsNaN(v)||Double.IsInfinity(v))v=0;peak=Math.Max(peak,Math.Abs(v));short s=(short)Math.Round(Math.Max(-1,Math.Min(1,v))*32767);
    pcm[f*4+ch*2]=(byte)s;pcm[f*4+ch*2+1]=(byte)(s>>8);
   }return pcm;
  }
  static void Run(Dictionary<string,object> r) {
   string source=Text(r,"sourceId"),sessionInstance=Text(r,"sourceSessionInstanceId");bool processMode=sessionInstance.Length>0||r.ContainsKey("sourceProcessId");
   sourceLatencyMs=r.ContainsKey("sourceLatencyMs")?Milliseconds(r,"sourceLatencyMs"):0;
   if(processMode&&(sessionInstance.Length==0||!r.ContainsKey("sourceProcessId")||!r.ContainsKey("replaceOriginal")||!(r["replaceOriginal"] is bool)))throw new ArgumentException("Select an application process and session, and explicitly choose replaceOriginal true or false.");
   bool replaceOriginal=processMode&&(bool)r["replaceOriginal"];if(source.Length==0)throw new ArgumentException("Select a source endpoint.");
   string originalDefault=DefaultId();IList selections=r.ContainsKey("outputs")?r["outputs"] as IList:null;
   if(selections==null||selections.Count<1||selections.Count>31)throw new ArgumentException("Select 1-31 additional outputs.");
   var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var choices=new List<KeyValuePair<string,int>>();
   foreach(object item in selections) { var row=item as Dictionary<string,object>;if(row==null)throw new ArgumentException("Invalid output.");
    string id=Text(row,"id");int delay=Milliseconds(row,"delayMs");if(id.Length==0||id.Length>4096||!ids.Add(id)||(!processMode&&String.Equals(id,source,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("Primary capture endpoint cannot receive fan-out; unique outputs and -1000 to 300ms offsets required.");
    choices.Add(new KeyValuePair<string,int>(id,delay));
   }
   Exception runError=null;
   IDevice device=null;object clientObject=null,captureObject=null;IAudioClient client=null;ICapture capture=null;IntPtr mix=IntPtr.Zero;var outputs=new List<Output>();SourceControl sourceControl=null;ProcessSource processSource=null;AutoResetEvent audioReady=null;bool started=false;
   try {
    if(processMode) {
     processSource=new ProcessSource(source,sessionInstance,Convert.ToUInt32(r["sourceProcessId"]),Text(r,"sourceProcessStartedAt"));
     clientObject=ActivateProcess(processSource.ProcessId);client=(IAudioClient)clientObject;
     mix=Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(Format)));
     Marshal.StructureToPtr(new Format{tag=1,channels=2,rate=48000,avg=192000,align=4,bits=16},mix,false);
    } else {
     device=GetDevice(source);Guid iid=typeof(IAudioClient).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out clientObject));client=(IAudioClient)clientObject;Hr(client.GetMixFormat(out mix));
    }
    int tag=(ushort)Marshal.ReadInt16(mix,0),channels=(ushort)Marshal.ReadInt16(mix,2),rate=Marshal.ReadInt32(mix,4),align=(ushort)Marshal.ReadInt16(mix,12),bits=(ushort)Marshal.ReadInt16(mix,14);
    bool floating=tag==3;if(tag==65534) { var sub=(Guid)Marshal.PtrToStructure(IntPtr.Add(mix,24),typeof(Guid));floating=sub==new Guid("00000003-0000-0010-8000-00aa00389b71");if(!floating && sub!=new Guid("00000001-0000-0010-8000-00aa00389b71"))throw new InvalidOperationException("Unsupported mix subformat."); }
    else if(tag!=1 && tag!=3)throw new InvalidOperationException("Unsupported mix format.");
    if(channels<1||channels>8||rate<8000||rate>192000||align!=channels*bits/8||(floating?bits!=32:(bits!=16&&bits!=24&&bits!=32)))throw new InvalidOperationException("Unsupported mix dimensions.");
    Hr(client.Initialize(0,processMode?0x80060000u:0x20000u,processMode?0:1000000,0,mix,IntPtr.Zero));
    if(processMode){audioReady=new AutoResetEvent(false);Hr(client.SetEventHandle(audioReady.SafeWaitHandle.DangerousGetHandle()));}
    Guid captureIid=typeof(ICapture).GUID;Hr(client.GetService(ref captureIid,out captureObject));capture=(ICapture)captureObject;
    foreach(var choice in choices) {
     var output=new Output(choice.Key,choice.Value,rate);outputs.Add(output);
     foreach(object item in selections){var row=(Dictionary<string,object>)item;if(Text(row,"id")!=choice.Key)continue;
      if(row.ContainsKey("volume")){double v=Convert.ToDouble(row["volume"]);if(Double.IsNaN(v)||Double.IsInfinity(v)||v<0||v>1)throw new ArgumentException("Volume must be 0-1.");/* Legacy request levels are observations only; Start never writes Windows volume. */}
      if(row.ContainsKey("enabled")){if(!(row["enabled"] is bool))throw new ArgumentException("enabled must be boolean.");output.SetEnabled((bool)row["enabled"]);}
      if(row.ContainsKey("latencyMs"))output.Latency=Milliseconds(row,"latencyMs");
      if(row.ContainsKey("fixedDelayOnly")){if(!(row["fixedDelayOnly"] is bool))throw new ArgumentException("fixedDelayOnly must be boolean.");output.FixedDelayOnly=(bool)row["fixedDelayOnly"];}
     }
    } // Keep exact unavailable selections pending while available outputs route.
    if(!outputs.Exists(o=>o.Available&&o.Enabled))throw new InvalidOperationException("No selected enabled output is available; original playback is unchanged.");
    if(!processMode)sourceControl=new SourceControl(source);
    Rebuffer(outputs,0);
    if(stopping)return;Hr(client.Start());started=true;NameOwnSessions(source);
    Emit(new {type="live",requestId=routeId,host=Environment.MachineName,sourceId=source,sourceSessionInstanceId=sessionInstance,captureMode=processMode?"processTree":"endpointMix",sourceProcessId=processMode?processSource.ProcessId:0,replaceOriginal=replaceOriginal,originalDefaultId=originalDefault,sampleRate=rate,sourceChannels=channels,bits=bits,floating=floating,outputs=OutputStates(outputs),master=MasterState(),controlsVersion=3,nativeRevision="3.4",membershipVersion=1,restoreSource=sourceControl==null?null:sourceControl.RestoreSettings(),sourceControl=sourceControl==null?null:sourceControl.State(),originalPlaybackUntouched=!replaceOriginal,audibleVerified=false});
    var clock=Stopwatch.StartNew();long nextReport=1000,captured=0,lastCaptureAt=0,timestampErrorPackets=0;uint lastCaptureFlags=0;int glitches=0;double maxPeak=0;long sourceFrame=0,expectedFrame=0;ulong sourceQpc=0,receiptQpc=0;var sync=new SyncEngine(rate);
    while(!stopping) {
     uint count;Hr(capture.GetNextPacketSize(out count));
     while(count>0&&!stopping) {
      IntPtr data;uint frames,flags;ulong pos,qpc;Hr(capture.GetBuffer(out data,out frames,out flags,out pos,out qpc));
      lastCaptureAt=clock.ElapsedMilliseconds;lastCaptureFlags=flags;if((flags&4)!=0)timestampErrorPackets++;
      byte[] pcm;double peak;try { pcm=ConvertPcm(data,frames,flags,channels,align,bits,floating,out peak); } finally { Hr(capture.ReleaseBuffer(frames)); }
      captured+=frames;maxPeak=Math.Max(maxPeak,peak);
      if(replaceOriginal&&processSource!=null&&peak>0&&!stopping)processSource.Handoff();if((flags&1)!=0)glitches++;
      if((flags&4)==0&&qpc>0){sourceFrame=(long)pos;sourceQpc=qpc;}
      long packetFrame=(flags&4)==0?(long)pos:expectedFrame;expectedFrame=packetFrame+frames;receiptQpc=QpcNow();
      var packet=new Packet(pcm,clock.ElapsedMilliseconds,packetFrame);foreach(var o in outputs)o.Enqueue(packet);
      Hr(capture.GetNextPacketSize(out count));
     }
     ApplyControls(outputs,sourceControl,rate,clock.ElapsedMilliseconds);foreach(var o in outputs)o.PumpAvailable(clock.ElapsedMilliseconds);sync.Update(outputs,sourceFrame,sourceQpc,expectedFrame,receiptQpc,clock.ElapsedMilliseconds);
     if(clock.ElapsedMilliseconds>=nextReport) {
      if(processSource!=null)processSource.Check();var check=GetDevice(source);Release(check);bool availabilityChanged=false;foreach(var o in outputs){bool available=o.Available;o.CheckAvailability();availabilityChanged|=available!=o.Available;}if(availabilityChanged)Rebuffer(outputs,clock.ElapsedMilliseconds);
      var reports=new List<object>();foreach(var o in outputs) { var endpoint=o.EndpointState();reports.Add(new {id=o.Id,available=o.Available,unavailableReason=o.UnavailableReason,delayMs=o.ManualDelay,latencyMs=o.Latency,fixedDelayOnly=o.FixedDelayOnly,compensationMs=o.Compensation,bufferDelayMs=o.Delay,clockCompensationMs=o.ClockCompensation,submittedFrames=o.Submitted,returnedFrames=o.Completed,droppedPackets=o.Drops,enabled=o.Enabled,volume=o.Volume,endpoint=endpoint,effectiveGain=o.Available&&o.Enabled?1:0,renderPeak=o.Peak});o.Peak=0; }
      Emit(new {type="meter",requestId=routeId,capturedFrames=captured,captureIdleMs=clock.ElapsedMilliseconds-lastCaptureAt,timestampErrorPackets=timestampErrorPackets,lastCaptureFlags=lastCaptureFlags,peak=maxPeak,discontinuities=glitches,elapsedMs=clock.ElapsedMilliseconds,outputs=reports,sourceControl=SourceState(sourceControl),originalRenderSuppressed=processSource!=null&&processSource.HandedOff,master=MasterState(),controlsVersion=3,nativeRevision="3.4",sync=sync.State(outputs),audibleVerified=false});maxPeak=0;nextReport=clock.ElapsedMilliseconds+1000;
     }if(audioReady!=null)audioReady.WaitOne(4);else Thread.Sleep(4);
    }
   } catch(Exception ex) { runError=ex;throw; } finally {
    try {
    var errors=new List<string>();if(processSource!=null)try{processSource.Dispose();}catch(Exception ex){errors.Add("Original session restore: "+ex.Message);}if(started) { try { Hr(client.Stop()); } catch(Exception ex) { errors.Add(ex.Message); } }
    if(sourceControl!=null)try{sourceControl.Dispose();}catch(Exception ex){errors.Add(ex.Message);}
    foreach(var o in outputs)try{o.Dispose();}catch(Exception ex){errors.Add(ex.Message);}
    if(audioReady!=null)audioReady.Dispose();Release(captureObject);if(mix!=IntPtr.Zero)Marshal.FreeCoTaskMem(mix);Release(clientObject);Release(device);
    if(errors.Count>0)throw new InvalidOperationException("Live cleanup failed: "+String.Join("; ",errors));
    } catch(Exception cleanupError) {
     // Main emits Message only; preserve the original failure (including consent revocation).
     if(runError!=null)throw new InvalidOperationException(runError.Message+" Cleanup failed: "+cleanupError.Message,runError);
     throw;
    }
   }
  }

  // Supported Windows process-loopback activation; same IAudioClient/PCM pipeline.
  // Reference: Microsoft's ApplicationLoopback sample (Windows build 20348+).
  [StructLayout(LayoutKind.Explicit,Size=24)]struct ActivationVariant {
   [FieldOffset(0)]public ushort Type;[FieldOffset(8)]public uint Size;[FieldOffset(16)]public IntPtr Data;
  }
  [ComImport,Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface IActivationOperation {
   [PreserveSig]int GetActivateResult(out int result,[MarshalAs(UnmanagedType.IUnknown)]out object client);
  }
  [ComVisible(true),Guid("41D949AB-9862-444A-80F6-C261334DA5EB"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface IActivationCompletion {
   [PreserveSig]int ActivateCompleted(IActivationOperation operation);
  }
  [ComVisible(true),Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface IAgileObject {}
  [ComVisible(true),ClassInterface(ClassInterfaceType.None)]public sealed class ActivationCompletion : IActivationCompletion,IAgileObject {
   readonly object gate=new object();readonly ManualResetEvent done=new ManualResetEvent(false);
   object client;Exception error;bool abandoned,complete;
   public IntPtr PendingData;public IActivationOperation PendingOperation;
   public bool IsAbandoned{get{lock(gate)return abandoned;}}
   public int ActivateCompleted(IActivationOperation operation) {
    object result=null;Exception failure=null;
    try{int code;Hr(operation.GetActivateResult(out code,out result));Hr(code);}catch(Exception ex){failure=ex;}
    lock(gate){if(abandoned){Release(result);Release(PendingOperation);if(PendingData!=IntPtr.Zero)Marshal.FreeHGlobal(PendingData);done.Dispose();}else{client=result;error=failure;complete=true;done.Set();}}
    return 0;
   }
   public object Wait() {
    var timeout=Stopwatch.StartNew();
    while(!done.WaitOne(25))if(stopping||timeout.ElapsedMilliseconds>=5000){lock(gate){if(complete)break;abandoned=true;}throw new InvalidOperationException(stopping?"Process capture cancelled.":"Windows process capture activation timed out.");}
    lock(gate){done.Dispose();if(error!=null){Release(client);client=null;throw error;}if(client==null)throw new InvalidOperationException("Windows returned no process capture interface.");var value=client;client=null;return value;}
   }
  }
  [DllImport("Mmdevapi.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]static extern int ActivateAudioInterfaceAsync(string device,ref Guid iid,ref ActivationVariant parameters,IActivationCompletion callback,out IActivationOperation operation);
  static object ActivateProcess(uint processId) {
   IntPtr data=Marshal.AllocHGlobal(12);IActivationOperation operation=null;var completion=new ActivationCompletion();
   try {
    Marshal.WriteInt32(data,0,1);Marshal.WriteInt32(data,4,unchecked((int)processId));Marshal.WriteInt32(data,8,0);
    var parameters=new ActivationVariant{Type=65,Size=12,Data=data};var iid=typeof(IAudioClient).GUID;
    Hr(ActivateAudioInterfaceAsync("VAD\\Process_Loopback",ref iid,ref parameters,completion,out operation));
    completion.PendingData=data;completion.PendingOperation=operation;return completion.Wait();
   } finally {if(!completion.IsAbandoned){Release(operation);Marshal.FreeHGlobal(data);}GC.KeepAlive(completion);}
  }

  static void NameOwnSessions(string endpoint) {
   IDevice device=null;object manager=null;ISessionEnumerator list=null;IntPtr name=IntPtr.Zero,icon=IntPtr.Zero;
   try {
    device=GetDevice(endpoint);Guid iid=typeof(ISessionManager2).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out manager));Hr(((ISessionManager2)manager).GetSessionEnumerator(out list));
    name=Marshal.StringToCoTaskMemUni("SpeakerBlast routing");icon=Marshal.StringToCoTaskMemUni(System.IO.Path.GetFullPath(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","assets","speakerblast.ico")));
    int count;Hr(list.GetCount(out count));uint own=(uint)Process.GetCurrentProcess().Id;
    for(int i=0;i<count;i++){object control=null;try{Hr(list.GetSession(i,out control));var session=(ISessionControl2)control;uint pid;Hr(session.GetProcessId(out pid));if(pid!=own)continue;Hr(session.SetDisplayName(name,IntPtr.Zero));Hr(session.SetIconPath(icon,IntPtr.Zero));}finally{Release(control);}}
   }catch(Exception ex){Emit(new{type="warning",operation="session identity",message=ex.Message});}
   finally{if(name!=IntPtr.Zero)Marshal.FreeCoTaskMem(name);if(icon!=IntPtr.Zero)Marshal.FreeCoTaskMem(icon);Release(list);Release(manager);Release(device);}
  }

  // Own exact session instances, not a PID/name/default endpoint substitution.
  // Process capture is explicitly process-tree scope. Mute only that tree's original
  // render sessions after capture yields audio; Stop restores only unchanged owned mutes.
  sealed class ProcessSource : IDisposable {
   public readonly uint ProcessId;public bool HandedOff;
   readonly string endpointId,instanceId;readonly Process process;
   readonly List<OwnedSession> sessions=new List<OwnedSession>();
   sealed class OwnedSession {
    public string Endpoint,Instance;public object Control;public bool Applied,OriginalMute;
    public ISimpleAudioVolume Volume{get{return (ISimpleAudioVolume)Control;}}
   }
   static readonly Guid Context=new Guid("6a1aaac8-f87a-4464-85c1-05f41a51a8be");
   public ProcessSource(string endpoint,string instance,uint pid,string startedAt) {
    if(pid==0||pid==(uint)Process.GetCurrentProcess().Id||startedAt.Length==0)throw new InvalidOperationException("Choose an available application with an inspectable process lifetime.");
    ProcessId=pid;endpointId=endpoint;instanceId=instance;
    process=Process.GetProcessById(checked((int)pid));
    try {if(process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture)!=startedAt)throw new InvalidOperationException("Selected application process changed. Refresh and select it explicitly.");Check();}
    catch{Dispose();throw;}
   }
   public void Check() {
    if(process.HasExited)throw new InvalidOperationException("Selected application exited; no replacement process is captured.");
    var tree=ProcessTree(ProcessId);bool chosen=false;IEnum e=null;ICollection endpoints=null;
    try {
     e=(IEnum)new Enumerator();Hr(e.EnumAudioEndpoints(0,1,out endpoints));uint count;Hr(endpoints.GetCount(out count));
     for(uint n=0;n<count;n++) {IDevice device=null;object manager=null;ISessionEnumerator enumeration=null;
      try {
       Hr(endpoints.Item(n,out device));string endpoint=Id(device);Guid iid=typeof(ISessionManager2).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out manager));Hr(((ISessionManager2)manager).GetSessionEnumerator(out enumeration));int size;Hr(enumeration.GetCount(out size));
       for(int i=0;i<size;i++) {object control=null;
        try {
         Hr(enumeration.GetSession(i,out control));var session=(ISessionControl2)control;int state;uint pid;string instance;
         Hr(session.GetState(out state));if(state==2)continue;Hr(session.GetProcessId(out pid));if(!tree.Contains(pid))continue;Hr(session.GetSessionInstanceIdentifier(out instance));
         if(endpoint==endpointId&&instance==instanceId&&pid==ProcessId)chosen=true;
         var owned=sessions.Find(x=>x.Endpoint==endpoint&&x.Instance==instance);
         if(owned==null){bool mute;Hr(((ISimpleAudioVolume)control).GetMute(out mute));owned=new OwnedSession{Endpoint=endpoint,Instance=instance,Control=control,OriginalMute=mute};sessions.Add(owned);control=null;if(HandedOff)Mute(owned);}
        }finally{Release(control);}
       }
      }finally{Release(enumeration);Release(manager);Release(device);}
     }
    }finally{Release(endpoints);Release(e);}
    if(!chosen)throw new InvalidOperationException("Selected audio session is unavailable; no other instance is selected.");
    if(HandedOff)foreach(var owned in sessions){bool muted;Hr(owned.Volume.GetMute(out muted));if(!muted)throw new InvalidOperationException("Original application audio was unmuted outside this route. Routing stopped to preserve that change.");}
   }
   void Mute(OwnedSession owned) {
    bool current;Hr(owned.Volume.GetMute(out current));owned.OriginalMute=current;
    if(!current){owned.Applied=true;var context=Context;Hr(owned.Volume.SetMute(true,ref context));}
   }
   public void Handoff(){if(HandedOff)return;Check();foreach(var owned in sessions)Mute(owned);HandedOff=true;}
   public void Dispose() {
    var errors=new List<string>();
    foreach(var owned in sessions)try{if(owned.Applied){bool current;Hr(owned.Volume.GetMute(out current));if(current){var context=Context;Hr(owned.Volume.SetMute(owned.OriginalMute,ref context));}}}catch(Exception ex){errors.Add(ex.Message);}finally{Release(owned.Control);}
    sessions.Clear();if(process!=null)process.Dispose();if(errors.Count>0)throw new InvalidOperationException(String.Join("; ",errors));
   }
  }
  [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]struct ProcessEntry {
   public uint size,usage,processId;public UIntPtr heap;public uint module,threads,parent;public int priority;public uint flags;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]public string file;
  }
  [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr CreateToolhelp32Snapshot(uint flags,uint process);
  [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool Process32FirstW(IntPtr snapshot,ref ProcessEntry entry);
  [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool Process32NextW(IntPtr snapshot,ref ProcessEntry entry);
  [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr handle);
  static HashSet<uint> ProcessTree(uint root) {
   var rows=new Dictionary<uint,uint>();var snapshot=CreateToolhelp32Snapshot(2,0);if(snapshot==new IntPtr(-1))throw new System.ComponentModel.Win32Exception();
   try{var entry=new ProcessEntry{size=(uint)Marshal.SizeOf(typeof(ProcessEntry))};if(!Process32FirstW(snapshot,ref entry))throw new System.ComponentModel.Win32Exception();do{rows[entry.processId]=entry.parent;}while(Process32NextW(snapshot,ref entry));}
   finally{CloseHandle(snapshot);}var result=new HashSet<uint>{root};bool changed;do{changed=false;foreach(var row in rows)if(result.Contains(row.Value)&&result.Add(row.Key))changed=true;}while(changed);return result;
  }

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
      [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
      [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
  [StructLayout(LayoutKind.Explicit,Size=12)]struct MmTime{[FieldOffset(0)]public uint type;[FieldOffset(4)]public uint value;}
  [DllImport("winmm.dll")]static extern uint waveOutGetPosition(IntPtr h,ref MmTime time,uint size);
  [StructLayout(LayoutKind.Sequential,Pack=2)] struct Format {public ushort tag,channels;public uint rate,avg;public ushort align,bits,extra;}
  [StructLayout(LayoutKind.Sequential)] struct Header {public IntPtr data;public uint bufferLength,bytesRecorded;public UIntPtr user;public uint flags,loops;public IntPtr next;public UIntPtr reserved;}
  [DllImport("winmm.dll")]static extern uint waveOutGetNumDevs();
  [DllImport("winmm.dll")]static extern uint waveOutMessage(IntPtr h,uint msg,IntPtr p,UIntPtr v);
  [DllImport("winmm.dll")]static extern uint waveOutOpen(out IntPtr h,uint id,ref Format f,IntPtr cb,IntPtr inst,uint flags);
  [DllImport("winmm.dll")]static extern uint waveOutGetID(IntPtr h,out uint id);
  [DllImport("winmm.dll")]static extern uint waveOutPrepareHeader(IntPtr h,IntPtr header,uint size);
  [DllImport("winmm.dll")]static extern uint waveOutUnprepareHeader(IntPtr h,IntPtr header,uint size);
  [DllImport("winmm.dll")]static extern uint waveOutWrite(IntPtr h,IntPtr header,uint size);
  [DllImport("winmm.dll")]static extern uint waveOutReset(IntPtr h);
  [DllImport("winmm.dll")]static extern uint waveOutClose(IntPtr h);
  [ComImport,Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]class Enumerator{}
  [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface IEnum {
   [PreserveSig]int EnumAudioEndpoints(int flow,uint state,out ICollection c);[PreserveSig]int GetDefaultAudioEndpoint(int flow,int role,out IDevice d);[PreserveSig]int GetDevice([MarshalAs(UnmanagedType.LPWStr)]string id,out IDevice d);[PreserveSig]int RegisterEndpointNotificationCallback(IntPtr c);[PreserveSig]int UnregisterEndpointNotificationCallback(IntPtr c);
  }
  [ComImport,Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface ICollection {[PreserveSig]int GetCount(out uint n);[PreserveSig]int Item(uint i,out IDevice d);}
  [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface IDevice {[PreserveSig]int Activate(ref Guid iid,uint context,IntPtr args,[MarshalAs(UnmanagedType.IUnknown)]out object o);[PreserveSig]int OpenPropertyStore(uint access,out IntPtr store);[PreserveSig]int GetId(out IntPtr id);[PreserveSig]int GetState(out uint state);}

  [ComImport,Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface IEndpointVolume {
   [PreserveSig]int RegisterControlChangeNotify(IntPtr p);[PreserveSig]int UnregisterControlChangeNotify(IntPtr p);[PreserveSig]int GetChannelCount(out uint n);
   [PreserveSig]int SetMasterVolumeLevel(float v,ref Guid c);[PreserveSig]int SetMasterVolumeLevelScalar(float v,ref Guid c);[PreserveSig]int GetMasterVolumeLevel(out float v);[PreserveSig]int GetMasterVolumeLevelScalar(out float v);
   [PreserveSig]int SetChannelVolumeLevel(uint n,float v,ref Guid c);[PreserveSig]int SetChannelVolumeLevelScalar(uint n,float v,ref Guid c);[PreserveSig]int GetChannelVolumeLevel(uint n,out float v);[PreserveSig]int GetChannelVolumeLevelScalar(uint n,out float v);
   [PreserveSig]int SetMute([MarshalAs(UnmanagedType.Bool)]bool v,ref Guid c);[PreserveSig]int GetMute([MarshalAs(UnmanagedType.Bool)]out bool v);
  }

  [ComImport,Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface IMeter {[PreserveSig]int GetPeakValue(out float value);}
  [ComImport,Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface IAudioClient {
   [PreserveSig]int Initialize(int mode,uint flags,long duration,long periodicity,IntPtr format,IntPtr session);
   [PreserveSig]int GetBufferSize(out uint size);[PreserveSig]int GetStreamLatency(out long latency);[PreserveSig]int GetCurrentPadding(out uint padding);[PreserveSig]int IsFormatSupported(int mode,IntPtr format,out IntPtr closest);[PreserveSig]int GetMixFormat(out IntPtr format);[PreserveSig]int GetDevicePeriod(out long normal,out long min);[PreserveSig]int Start();[PreserveSig]int Stop();[PreserveSig]int Reset();[PreserveSig]int SetEventHandle(IntPtr e);[PreserveSig]int GetService(ref Guid iid,[MarshalAs(UnmanagedType.IUnknown)]out object service);
  }
  [ComImport,Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface ICapture {
   [PreserveSig]int GetBuffer(out IntPtr data,out uint frames,out uint flags,out ulong position,out ulong qpc);[PreserveSig]int ReleaseBuffer(uint frames);[PreserveSig]int GetNextPacketSize(out uint frames);
  }
 }
}
