// Shared with the C# 5 Framework companion: nullable annotations are unavailable here.
#pragma warning disable 1691
#pragma warning disable 8618, 8600, 8601, 8603, 8604, 8605, 8625
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SpeakerBlast {
 public sealed class WindowsEndpointState {
  public string id {get;set;} public bool available {get;set;} public string error {get;set;}
  public string name {get;set;} public uint deviceState {get;set;}
  public double volume {get;set;} public bool enabled {get;set;} public double peak {get;set;} public bool volumeOwn {get;set;}
 }
 public sealed class WindowsPanelSnapshot {
  public string defaultId {get;set;} public long topologyVersion {get;set;} public long sequence {get;set;}
  public long sampledAt {get;set;} public double meterHz {get;set;} public string error {get;set;}
  public List<WindowsEndpointState> endpoints {get;set;}
  public List<WindowsSessionState> sessions {get;set;} public long sessionVersion {get;set;}
 }
 public sealed class WindowsSessionState {
  public string key {get;set;} public string endpointId {get;set;} public string sessionInstanceId {get;set;}
  public uint processId {get;set;} public string processStartedAt {get;set;} public string name {get;set;} public string processPath {get;set;} public string iconPath {get;set;}
  public int state {get;set;} public double volume {get;set;} public bool mute {get;set;} public double peak {get;set;}
  public string outputId {get;set;} public string error {get;set;} public string outputError {get;set;}
 }
 // One MTA owner retains Core Audio objects. Callbacks enqueue; only peak reads have a timer.
 public sealed class WindowsPanel : IDisposable {
  [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr OpenProcess(uint access,bool inherit,uint pid);
  [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool QueryFullProcessImageName(IntPtr process,uint flags,System.Text.StringBuilder path,ref uint size);
  [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr handle);
  static string ProcessImagePath(uint pid){var handle=OpenProcess(0x1000,false,pid);if(handle==IntPtr.Zero)return "";try{var path=new System.Text.StringBuilder(32768);uint size=(uint)path.Capacity;return QueryFullProcessImageName(handle,0,path,ref size)?path.ToString():"";}finally{CloseHandle(handle);}}
  readonly AutoResetEvent wake=new AutoResetEvent(false);
  readonly ConcurrentQueue<Action> changes=new ConcurrentQueue<Action>();
  readonly Dictionary<string,Endpoint> endpoints=new Dictionary<string,Endpoint>(StringComparer.OrdinalIgnoreCase);
  readonly Dictionary<string,Session> sessions=new Dictionary<string,Session>(StringComparer.Ordinal);
  readonly Dictionary<uint,string> outputProcesses=new Dictionary<uint,string>();
  long sessionVersion;AppAudioPolicy policy;
  readonly Thread worker;readonly DeviceEvents deviceEvents;
  volatile bool stopping;bool topologyDirty=true,metering=true;long topologyVersion,sequence;string defaultId="",error;
  DeviceEnumerator enumerator;public event Action<WindowsPanelSnapshot> Changed;
  public WindowsPanel(){deviceEvents=new DeviceEvents(this);worker=new Thread(Run);worker.IsBackground=true;worker.SetApartmentState(ApartmentState.MTA);worker.Start();}
  void Enqueue(Action action){if(stopping)return;changes.Enqueue(action);wake.Set();}
  public void SetMetering(bool active){Enqueue(delegate{metering=active;});}
  public void RefreshSessions(){Enqueue(delegate{foreach(var endpoint in endpoints.Values){try{endpoint.RefreshSessions();}catch(Exception ex){error="App sessions: "+ex.Message;}}foreach(var session in sessions.Values)session.ReadOutput();sessionVersion++;});}
  // Device management has its own inventory; disconnected records never enter the mixer/meter loop.
  public Task<List<WindowsEndpointState>> ListDevicesAsync(){
   var result=new TaskCompletionSource<List<WindowsEndpointState>>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping){result.SetException(new ObjectDisposedException("WindowsPanel"));return result.Task;}
   Enqueue(delegate{DeviceCollection list=null;Device device=null;try{
    // Same playback endpoint collection as the native Sound control panel, including
    // disabled, unplugged and not-present records. Never infer device state from mute.
    Hr(enumerator.EnumAudioEndpoints(0,0xF,out list));uint count;Hr(list.GetCount(out count));var rows=new List<WindowsEndpointState>();
    for(uint i=0;i<count;i++){
     WindowsEndpointState row=null;
     try{Hr(list.Item(i,out device));row=new WindowsEndpointState{id=Id(device)};rows.Add(row);uint state;Hr(device.GetState(out state));row.deviceState=state;row.available=state==1;row.name=DeviceName(device);}
     catch(Exception ex){if(row!=null)row.error=ex.Message;}
     finally{Release(device);device=null;}
    }
    result.SetResult(rows);
   }catch(Exception ex){result.SetException(ex);}finally{Release(list);}});return result.Task;
  }
  static string DeviceName(Device device){
   DevicePropertyStore store=null;
   try{Hr(device.OpenPropertyStore(0,out store));var key=new PropertyKey{format=new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),id=14};PropertyValue value;Hr(store.GetValue(ref key,out value));try{return value.type==31?Marshal.PtrToStringUni(value.pointer):null;}finally{PropVariantClear(ref value);}}
   finally{Release(store);}
  }
  Task<bool> ConnectedAsync(string id){
   var result=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping){result.SetException(new ObjectDisposedException("WindowsPanel"));return result.Task;}
   Enqueue(delegate{Device device=null;try{Hr(enumerator.GetDevice(id,out device));uint state;Hr(device.GetState(out state));result.SetResult(state==1);}catch(Exception ex){result.SetException(ex);}finally{Release(device);}});return result.Task;
  }
  public async Task SetBluetoothAsync(string id,bool connected){
   var sent=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping)throw new ObjectDisposedException("WindowsPanel");
   Enqueue(delegate{Device endpoint=null,adapter=null;object topology=null,control=null;Connector connector=null;
    try{
     Hr(enumerator.GetDevice(id,out endpoint));Guid iid=typeof(DeviceTopology).GUID;Hr(endpoint.Activate(ref iid,23,IntPtr.Zero,out topology));
     Hr(((DeviceTopology)topology).GetConnector(0,out connector));string adapterId;Hr(connector.GetDeviceIdConnectedTo(out adapterId));
     Hr(enumerator.GetDevice(adapterId,out adapter));iid=typeof(KsControl).GUID;Hr(adapter.Activate(ref iid,23,IntPtr.Zero,out control));
     // ksmedia.h: these are one-shot GET requests with no value, not service-registration changes.
     var property=new KsProperty{set=new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"),id=connected?0u:1u,flags=1};uint returned;
     Hr(((KsControl)control).KsProperty(ref property,(uint)Marshal.SizeOf(typeof(KsProperty)),IntPtr.Zero,0,out returned));sent.SetResult(true);
    }catch(Exception ex){sent.SetException(ex);}finally{Release(control);Release(adapter);Release(connector);Release(topology);Release(endpoint);}
   });
   await sent.Task.ConfigureAwait(false);var clock=Stopwatch.StartNew();
   do{if(await ConnectedAsync(id).ConfigureAwait(false)==connected)return;await Task.Delay(400).ConfigureAwait(false);}while(clock.ElapsedMilliseconds<15000);
   throw new TimeoutException("Bluetooth "+(connected?"connect":"disconnect")+" timed out after 15 seconds.");
  }
  public Task<WindowsSessionState> SetSessionAsync(string key,double? volume,bool? mute){
   var result=new TaskCompletionSource<WindowsSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping){result.SetException(new ObjectDisposedException("WindowsPanel"));return result.Task;}
   if(volume.HasValue&&(Double.IsNaN(volume.Value)||Double.IsInfinity(volume.Value)||volume.Value<0||volume.Value>1)){result.SetException(new ArgumentException("Volume must be 0-1."));return result.Task;}
   Enqueue(delegate{try{var session=FindSession(key);if(volume.HasValue)Hr(session.Volume.SetMasterVolume((float)volume.Value,ref Context));if(mute.HasValue)Hr(session.Volume.SetMute(mute.Value,ref Context));session.Read();sessionVersion++;result.SetResult(session.State());}catch(Exception ex){result.SetException(ex);}});return result.Task;
  }
  public Task<WindowsSessionState> SetSessionOutputAsync(string key,string output){
   var result=new TaskCompletionSource<WindowsSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping){result.SetException(new ObjectDisposedException("WindowsPanel"));return result.Task;}
   Enqueue(delegate{try{
    var session=FindSession(key);session.CheckProcess();if(session.ProcessId==0)throw new InvalidOperationException("System sounds follow the Windows default output.");
    if(output.Length>0&&!endpoints.ContainsKey(output))throw new InvalidOperationException("Selected output disconnected; choose a connected speaker.");
    if(policy==null)policy=new AppAudioPolicy();policy.Set(session.ProcessId,output);
    foreach(var item in sessions.Values)if(item.ProcessId==session.ProcessId)item.ReadOutput();sessionVersion++;result.SetResult(session.State());
   }catch(Exception ex){result.SetException(ex);}});return result.Task;
  }
  // Master off and close release persistent per-app outputs as well as owned streams.
  public Task<int> ResetSessionOutputsAsync(){
   var result=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping){result.SetException(new ObjectDisposedException("WindowsPanel"));return result.Task;}
   Enqueue(delegate{
    try{
     var failures=new List<Exception>();
     foreach(var endpoint in endpoints.Values){try{endpoint.RefreshSessions();}catch(Exception ex){failures.Add(new InvalidOperationException("App inventory during output reset: "+ex.Message,ex));}}
     foreach(var session in sessions.Values)if(session.ProcessId!=0&&!String.IsNullOrEmpty(session.Started))outputProcesses[session.ProcessId]=session.Started;
     int reset=0;
     foreach(var entry in new List<KeyValuePair<uint,string>>(outputProcesses)){
      try{
       using(var process=Process.GetProcessById((int)entry.Key)){
        if(process.HasExited||process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture)!=entry.Value){outputProcesses.Remove(entry.Key);continue;}
        if(policy==null)policy=new AppAudioPolicy();
        if(policy.HasOverride(entry.Key)){policy.Set(entry.Key,"");reset++;}
        outputProcesses.Remove(entry.Key);
       }
      }catch(ArgumentException){outputProcesses.Remove(entry.Key);}
      catch(Exception ex){failures.Add(new InvalidOperationException("App output reset for process "+entry.Key+": "+ex.Message,ex));}
     }
     foreach(var session in sessions.Values)session.ReadOutput();sessionVersion++;
     if(failures.Count>0)throw new AggregateException("Some applications could not return to Windows default.",failures);
     result.SetResult(reset);
    }catch(Exception ex){result.SetException(ex);}
   });return result.Task;
  }
  Session FindSession(string key){Session session;if(!sessions.TryGetValue(key,out session)||session.AudioState==2)throw new InvalidOperationException("This Windows audio session has ended.");return session;}
  public Task<WindowsEndpointState> SetAsync(string id,double? volume,bool? enabled){
   var result=new TaskCompletionSource<WindowsEndpointState>(TaskCreationOptions.RunContinuationsAsynchronously);
   if(stopping){result.SetException(new ObjectDisposedException("WindowsPanel"));return result.Task;}
   if(volume.HasValue&&(Double.IsNaN(volume.Value)||Double.IsInfinity(volume.Value)||volume.Value<0||volume.Value>1)){result.SetException(new ArgumentException("Volume must be 0-1."));return result.Task;}
   Enqueue(delegate {try{
    // A one-shot endpoint command can arrive before the worker's first inventory,
    // or before a just-enabled endpoint's notification has refreshed the cache.
    if(topologyDirty){topologyDirty=false;Refresh();}
    Endpoint endpoint;var key=id=="$master"?defaultId:id;
    if(!endpoints.TryGetValue(key,out endpoint)){Refresh();key=id=="$master"?defaultId:id;if(!endpoints.TryGetValue(key,out endpoint))throw new InvalidOperationException("Windows endpoint is unavailable: "+key);}
    if(volume.HasValue){Hr(endpoint.Volume.SetMasterVolumeLevelScalar((float)volume.Value,ref Context));endpoint.VolumeOwn=true;}
    if(enabled.HasValue)Hr(endpoint.Volume.SetMute(!enabled.Value,ref Context));
    endpoint.ReadLevel();result.SetResult(endpoint.State());
   }catch(Exception ex){result.SetException(ex);}});
   return result.Task;
  }
  static Guid Context=new Guid("866f4b3b-8b51-42e1-b993-e7836bd3cdf6");
  static void Hr(int code){Marshal.ThrowExceptionForHR(code);}
  static void Release(object value){if(value!=null&&Marshal.IsComObject(value))Marshal.ReleaseComObject(value);}
  void Run(){
   try{
    enumerator=(DeviceEnumerator)new Enumerator();Hr(enumerator.RegisterEndpointNotificationCallback(deviceEvents));
    var clock=Stopwatch.StartNew();long nextPeak=0,nextSessions=0;
    while(!stopping){
     bool changed=false;Action action;while(changes.TryDequeue(out action)){action();changed=true;}
     if(topologyDirty){topologyDirty=false;Refresh();changed=true;}
     long now=clock.ElapsedMilliseconds;
     // Notifications are primary. Reconcile missed arrivals and process exits even while hidden.
     if(now>=nextSessions){
      long previousVersion=sessionVersion;
      foreach(var endpoint in endpoints.Values)try{endpoint.RefreshSessions();}catch(Exception ex){error="App sessions: "+ex.Message;}
      foreach(var session in new List<Session>(sessions.Values)){
       try{int previous=session.AudioState;double level=session.Level;bool mute=session.Muted;session.Read();if(session.ProcessId!=0&&!String.IsNullOrEmpty(session.Started)){try{session.CheckProcess();}catch(System.ComponentModel.Win32Exception){/* Protected process identity is not an exit. */}}if(previous!=session.AudioState||level!=session.Level||mute!=session.Muted){sessionVersion++;changed=true;}}
       catch{session.AudioState=2;}
       if(session.AudioState==2){session.Dispose();sessions.Remove(session.Key);sessionVersion++;changed=true;}
      }
      changed|=sessionVersion!=previousVersion;nextSessions=now+1000;
     }
     bool sample=metering&&now>=nextPeak;
     if(sample){foreach(var endpoint in endpoints.Values){try{float peak;Hr(endpoint.Meter.GetPeakValue(out peak));endpoint.Peak=peak;}catch(Exception ex){endpoint.Error=ex.Message;endpoint.Peak=0;}}foreach(var session in sessions.Values)session.Sample();nextPeak=now+40;}
     if(changed||sample)Publish();
     wake.WaitOne((int)Math.Max(1,Math.Min(metering?40:1000,nextSessions-clock.ElapsedMilliseconds)));
    }
   }catch(Exception ex){error=ex.Message;Publish();}
   finally{
    foreach(var endpoint in endpoints.Values)endpoint.Dispose();endpoints.Clear();
    foreach(var session in sessions.Values)session.Dispose();sessions.Clear();if(policy!=null)policy.Dispose();
    if(enumerator!=null){try{enumerator.UnregisterEndpointNotificationCallback(deviceEvents);}catch{}Release(enumerator);enumerator=null;}
   }
  }
  void Refresh(){
   DeviceCollection collection=null;Device device=null;var active=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
   try{
    defaultId="";int defaultResult=enumerator.GetDefaultAudioEndpoint(0,1,out device);
    if(defaultResult>=0)defaultId=Id(device);Release(device);device=null;
    Hr(enumerator.EnumAudioEndpoints(0,1,out collection));uint count;Hr(collection.GetCount(out count));
    for(uint i=0;i<count;i++){
     try{Hr(collection.Item(i,out device));string id=Id(device);active.Add(id);if(!endpoints.ContainsKey(id))endpoints[id]=new Endpoint(this,id,device);}
     catch(Exception ex){error=ex.Message;}
     finally{Release(device);device=null;}
    }
    var removed=new List<string>();foreach(string id in endpoints.Keys)if(!active.Contains(id))removed.Add(id);
    foreach(string id in removed){endpoints[id].Dispose();endpoints.Remove(id);}topologyVersion++;
   }catch(Exception ex){error=ex.Message;topologyVersion++;}
   finally{Release(device);Release(collection);}
  }
  static string Id(Device device){IntPtr value;Hr(device.GetId(out value));try{return Marshal.PtrToStringUni(value);}finally{Marshal.FreeCoTaskMem(value);}}
  void Publish(){
   var snapshot=new WindowsPanelSnapshot{defaultId=defaultId,topologyVersion=topologyVersion,sequence=++sequence,sampledAt=Stopwatch.GetTimestamp(),meterHz=25,error=error,endpoints=new List<WindowsEndpointState>(),sessions=new List<WindowsSessionState>(),sessionVersion=sessionVersion};
   foreach(var endpoint in endpoints.Values)snapshot.endpoints.Add(endpoint.State());
   foreach(var session in sessions.Values)if(session.AudioState!=2)snapshot.sessions.Add(session.State());
   var handler=Changed;if(handler!=null)handler(snapshot);
  }
  public void Dispose(){if(stopping)return;stopping=true;wake.Set();if(Thread.CurrentThread!=worker)worker.Join(2000);}
  internal sealed class Endpoint : IDisposable {
   public readonly string Id;public EndpointVolume Volume;public Meter Meter;public double Level,Peak;public bool Enabled,VolumeOwn;public string Error;
   object volumeObject,meterObject,managerObject;readonly VolumeEvents notifications;readonly WindowsPanel owner;readonly SessionCreated created;SessionManager manager;
   public Endpoint(WindowsPanel owner,string id,Device device){
    Id=id;this.owner=owner;notifications=new VolumeEvents(owner,this);created=new SessionCreated(owner,this);
    try{Guid iid=typeof(EndpointVolume).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out volumeObject));Volume=(EndpointVolume)volumeObject;
     iid=typeof(Meter).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out meterObject));Meter=(Meter)meterObject;
     Hr(Volume.RegisterControlChangeNotify(notifications));ReadLevel();
     try{iid=typeof(SessionManager).GUID;Hr(device.Activate(ref iid,23,IntPtr.Zero,out managerObject));manager=(SessionManager)managerObject;
      Hr(manager.RegisterSessionNotification(created));RefreshSessions();}catch(Exception ex){owner.error="App sessions: "+ex.Message;}
    }catch{Dispose();throw;}
   }
   public void ReadLevel(){float value;bool mute;Hr(Volume.GetMasterVolumeLevelScalar(out value));Hr(Volume.GetMute(out mute));Level=value;Enabled=!mute;Error=null;}
   public WindowsEndpointState State(){return new WindowsEndpointState{id=Id,volume=Level,enabled=Enabled,peak=Peak,available=Error==null,error=Error,volumeOwn=VolumeOwn};}
   public void RefreshSessions(){
    if(manager==null)return;
    SessionEnumerator list=null;try{Hr(manager.GetSessionEnumerator(out list));int count;Hr(list.GetCount(out count));for(int i=0;i<count;i++){object control=null;try{Hr(list.GetSession(i,out control));var owned=control;control=null;AddSession(owned);}catch(Exception ex){owner.error="App sessions: "+ex.Message;}finally{Release(control);}}}finally{Release(list);}
   }
   public void AddSession(object control){
    try{string instance;var sessionControl=(SessionControl)control;Hr(sessionControl.GetSessionInstanceIdentifier(out instance));var key=Id+"\n"+instance;
     if(owner.sessions.ContainsKey(key))return;
     var owned=control;control=null;var session=new Session(owner,Id,key,owned);if(session.AudioState==2){session.Dispose();return;}owner.sessions.Add(key,session);owner.sessionVersion++;
    }finally{Release(control);}
   }
   public void Dispose(){
    if(manager!=null){try{manager.UnregisterSessionNotification(created);}catch{}}
    var removed=new List<string>();foreach(var session in owner.sessions.Values)if(session.EndpointId==Id)removed.Add(session.Key);
    foreach(var key in removed){owner.sessions[key].Dispose();owner.sessions.Remove(key);}owner.sessionVersion++;
    if(Volume!=null){try{Volume.UnregisterControlChangeNotify(notifications);}catch{}}Release(managerObject);Release(meterObject);Release(volumeObject);manager=null;Volume=null;Meter=null;
   }
  }
  internal sealed class Session : IDisposable {
   readonly WindowsPanel owner;object controlObject;public readonly string Key,EndpointId;public SessionControl Control;public SimpleVolume Volume;Meter meter;readonly SessionEvents notifications;
   public uint ProcessId;public string Started,Instance,Name,Error,OutputError,Output="",ProcessPath="",IconPath="";public int AudioState;public double Level,Peak;public bool Muted;
   public Session(WindowsPanel owner,string endpoint,string key,object control){
    this.owner=owner;Key=key;EndpointId=endpoint;controlObject=control;Control=(SessionControl)control;Volume=(SimpleVolume)control;notifications=new SessionEvents(owner,this);
    try{Hr(Control.GetSessionInstanceIdentifier(out Instance));Hr(Control.GetProcessId(out ProcessId));
     if(Control.IsSystemSoundsSession()==0)ProcessId=0;
     if(ProcessId!=0){Name="Application "+ProcessId;ProcessPath=ProcessImagePath(ProcessId);try{using(var process=Process.GetProcessById((int)ProcessId)){Started=process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture);Name=process.ProcessName;}if(ProcessPath.Length>0){var description=FileVersionInfo.GetVersionInfo(ProcessPath).FileDescription;if(!String.IsNullOrWhiteSpace(description))Name=description;}}catch{}}
     else Name="System sounds";
     string display;if(Control.GetDisplayName(out display)>=0&&!String.IsNullOrWhiteSpace(display)&&!display.StartsWith("@"))Name=display;
     string icon;if(Control.GetIconPath(out icon)>=0&&!String.IsNullOrWhiteSpace(icon))IconPath=icon;
     try{meter=(Meter)control;}catch(InvalidCastException){}
     Hr(Control.RegisterAudioSessionNotification(notifications));Read();ReadOutput();
    }catch{Dispose();throw;}
   }
   public void CheckProcess(){if(ProcessId==0)return;using(var process=Process.GetProcessById((int)ProcessId)){if(process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture)!=Started)throw new InvalidOperationException("Application restarted; choose its new audio strip.");}}
   public void Read(){int state;float value;bool mute;Hr(Control.GetState(out state));AudioState=state;Hr(Volume.GetMasterVolume(out value));Hr(Volume.GetMute(out mute));Level=value;Muted=mute;Error=null;}
   public void ReadOutput(){try{if(ProcessId!=0){if(owner.policy==null)owner.policy=new AppAudioPolicy();Output=owner.policy.Get(ProcessId);if(Output.Length>0&&!String.IsNullOrEmpty(Started))owner.outputProcesses[ProcessId]=Started;}OutputError=null;}catch(Exception ex){OutputError=ex.Message;}}
   public void Sample(){try{float value=0;if(meter!=null&&AudioState==1)Hr(meter.GetPeakValue(out value));Peak=value;}catch{Peak=0;}}
   public WindowsSessionState State(){return new WindowsSessionState{key=Key,endpointId=EndpointId,sessionInstanceId=Instance,processId=ProcessId,processStartedAt=Started,name=Name,processPath=ProcessPath,iconPath=IconPath,state=AudioState,volume=Level,mute=Muted,peak=Peak,outputId=Output,error=Error,outputError=OutputError};}
   public void Dispose(){if(Control!=null){try{Control.UnregisterAudioSessionNotification(notifications);}catch{}}Release(controlObject);controlObject=null;Control=null;Volume=null;meter=null;}
  }
  [ComVisible(true),ClassInterface(ClassInterfaceType.None)]public sealed class SessionCreated : SessionNotification {
   readonly WindowsPanel owner;readonly Endpoint endpoint;internal SessionCreated(WindowsPanel owner,Endpoint endpoint){this.owner=owner;this.endpoint=endpoint;}
   public int OnSessionCreated(object control){owner.Enqueue(delegate{if(owner.endpoints.ContainsKey(endpoint.Id)){try{endpoint.AddSession(control);}catch(Exception ex){owner.error="App session: "+ex.Message;}}else Release(control);});return 0;}
  }
  [ComVisible(true),ClassInterface(ClassInterfaceType.None)]public sealed class SessionEvents : SessionCallback {
   readonly WindowsPanel owner;readonly Session session;internal SessionEvents(WindowsPanel owner,Session session){this.owner=owner;this.session=session;}
   int Update(Action action){owner.Enqueue(delegate{if(owner.sessions.ContainsKey(session.Key)){action();owner.sessionVersion++;}});return 0;}
   public int OnDisplayNameChanged(string name,ref Guid context){return Update(delegate{if(!String.IsNullOrWhiteSpace(name)&&!name.StartsWith("@"))session.Name=name;});}
   public int OnIconPathChanged(string path,ref Guid context){return 0;}
   public int OnSimpleVolumeChanged(float volume,bool mute,ref Guid context){return Update(delegate{session.Level=volume;session.Muted=mute;});}
   public int OnChannelVolumeChanged(uint count,IntPtr volumes,uint channel,ref Guid context){return 0;}
   public int OnGroupingParamChanged(ref Guid group,ref Guid context){return 0;}
   public int OnStateChanged(int state){return Update(delegate{session.AudioState=state;session.ReadOutput();if(state==2){session.Dispose();owner.sessions.Remove(session.Key);}});}
   public int OnSessionDisconnected(int reason){return Update(delegate{session.AudioState=2;session.Dispose();owner.sessions.Remove(session.Key);});}
  }
  [ComVisible(true),Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface SessionNotification {[PreserveSig]int OnSessionCreated([MarshalAs(UnmanagedType.IUnknown)]object control);}
  [ComVisible(true),Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface SessionCallback {
   [PreserveSig]int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)]string name,ref Guid context);[PreserveSig]int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)]string path,ref Guid context);
   [PreserveSig]int OnSimpleVolumeChanged(float volume,[MarshalAs(UnmanagedType.Bool)]bool mute,ref Guid context);[PreserveSig]int OnChannelVolumeChanged(uint count,IntPtr volumes,uint channel,ref Guid context);
   [PreserveSig]int OnGroupingParamChanged(ref Guid group,ref Guid context);[PreserveSig]int OnStateChanged(int state);[PreserveSig]int OnSessionDisconnected(int reason);
  }
  [ComImport,Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface SessionManager {
   [PreserveSig]int GetAudioSessionControl(IntPtr id,uint flags,out object control);[PreserveSig]int GetSimpleAudioVolume(IntPtr id,uint flags,out object volume);
   [PreserveSig]int GetSessionEnumerator(out SessionEnumerator sessions);[PreserveSig]int RegisterSessionNotification(SessionNotification callback);[PreserveSig]int UnregisterSessionNotification(SessionNotification callback);
  }
  [ComImport,Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface SessionEnumerator {[PreserveSig]int GetCount(out int count);[PreserveSig]int GetSession(int index,[MarshalAs(UnmanagedType.IUnknown)]out object control);}
  [ComImport,Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface SessionControl {
   [PreserveSig]int GetState(out int state);[PreserveSig]int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)]out string name);[PreserveSig]int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)]string name,ref Guid context);
   [PreserveSig]int GetIconPath([MarshalAs(UnmanagedType.LPWStr)]out string path);[PreserveSig]int SetIconPath([MarshalAs(UnmanagedType.LPWStr)]string path,ref Guid context);
   [PreserveSig]int GetGroupingParam(out Guid group);[PreserveSig]int SetGroupingParam(ref Guid group,ref Guid context);[PreserveSig]int RegisterAudioSessionNotification(SessionCallback callback);[PreserveSig]int UnregisterAudioSessionNotification(SessionCallback callback);
   [PreserveSig]int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)]out string id);[PreserveSig]int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)]out string id);[PreserveSig]int GetProcessId(out uint pid);[PreserveSig]int IsSystemSoundsSession();[PreserveSig]int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)]bool optOut);
  }
  [ComImport,Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface SimpleVolume {
   [PreserveSig]int SetMasterVolume(float volume,ref Guid context);[PreserveSig]int GetMasterVolume(out float volume);[PreserveSig]int SetMute([MarshalAs(UnmanagedType.Bool)]bool mute,ref Guid context);[PreserveSig]int GetMute([MarshalAs(UnmanagedType.Bool)]out bool mute);
  }
  // EarTrumpet's 21H2 ABI and device-path convention; see vendor/eartrumpet/LICENSE.
  // Call the WinRT ABI directly: .NET 10 does not provide Framework's IInspectable marshaler.
  sealed class AppAudioPolicy : IDisposable {
   const string Prefix=@"\\?\SWD#MMDEVAPI#",Suffix="#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
   IntPtr factory;bool initialized;readonly SetOutput set;readonly GetOutput get;
   [DllImport("combase.dll")]static extern int RoInitialize(uint type);
   [DllImport("combase.dll")]static extern void RoUninitialize();
   [DllImport("combase.dll")]static extern int RoGetActivationFactory(IntPtr name,ref Guid iid,out IntPtr factory);
   [DllImport("combase.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]static extern int WindowsCreateString(string value,uint length,out IntPtr text);
   [DllImport("combase.dll")]static extern int WindowsDeleteString(IntPtr text);
   [DllImport("combase.dll")]static extern IntPtr WindowsGetStringRawBuffer(IntPtr text,out uint length);
   [UnmanagedFunctionPointer(CallingConvention.StdCall)]delegate int SetOutput(IntPtr self,uint pid,int flow,int role,IntPtr device);
   [UnmanagedFunctionPointer(CallingConvention.StdCall)]delegate int GetOutput(IntPtr self,uint pid,int flow,int role,out IntPtr device);
   static IntPtr StringHandle(string text){IntPtr value;Hr(WindowsCreateString(text,(uint)text.Length,out value));return value;}
   public AppAudioPolicy(){
    Hr(RoInitialize(1));initialized=true;IntPtr name=IntPtr.Zero;
    try{name=StringHandle("Windows.Media.Internal.AudioPolicyConfig");var iid=new Guid("ab3d4648-e242-459f-b02f-541c70306324");Hr(RoGetActivationFactory(name,ref iid,out factory));
     var table=Marshal.ReadIntPtr(factory);set=(SetOutput)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table,25*IntPtr.Size),typeof(SetOutput));get=(GetOutput)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table,26*IntPtr.Size),typeof(GetOutput));
    }catch{Dispose();throw;}finally{WindowsDeleteString(name);}
   }
   string GetRole(uint pid,int role){IntPtr text=IntPtr.Zero;try{int code=get(factory,pid,0,role,out text);if(code==unchecked((int)0x80070490))return "";Hr(code);uint count;var data=WindowsGetStringRawBuffer(text,out count);string result=count==0?"":Marshal.PtrToStringUni(data,(int)count);if(result.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase))result=result.Substring(Prefix.Length);if(result.EndsWith(Suffix,StringComparison.OrdinalIgnoreCase))result=result.Substring(0,result.Length-Suffix.Length);return result;}finally{WindowsDeleteString(text);}}
   public string Get(uint pid){return GetRole(pid,1);}
   public bool HasOverride(uint pid){return GetRole(pid,0).Length>0||GetRole(pid,1).Length>0;}
   public void Set(uint pid,string output){
    var previousConsole=GetRole(pid,0);var previousMedia=GetRole(pid,1);
    try{Write(pid,output,0);Write(pid,output,1);if(GetRole(pid,0)!=output||GetRole(pid,1)!=output)throw new InvalidOperationException("Windows app output readback did not match the selected speaker.");}
    catch{try{Write(pid,previousConsole,0);Write(pid,previousMedia,1);}catch{}throw;}
   }
   void Write(uint pid,string output,int role){IntPtr text=IntPtr.Zero;try{if(output.Length>0)text=StringHandle(Prefix+output+Suffix);Hr(set(factory,pid,0,role,text));}finally{WindowsDeleteString(text);}}
   public void Dispose(){if(factory!=IntPtr.Zero){Marshal.Release(factory);factory=IntPtr.Zero;}if(initialized){RoUninitialize();initialized=false;}}
  }
  [StructLayout(LayoutKind.Sequential)]struct VolumeData {public Guid context;[MarshalAs(UnmanagedType.Bool)]public bool muted;public float masterVolume;public uint channels;}
  [ComVisible(true),ClassInterface(ClassInterfaceType.None)]public sealed class VolumeEvents : VolumeCallback {
   readonly WindowsPanel owner;readonly Endpoint endpoint;
   internal VolumeEvents(WindowsPanel owner,Endpoint endpoint){this.owner=owner;this.endpoint=endpoint;}
   public int OnNotify(IntPtr data){var value=(VolumeData)Marshal.PtrToStructure(data,typeof(VolumeData));owner.Enqueue(delegate{endpoint.Level=value.masterVolume;endpoint.Enabled=!value.muted;endpoint.VolumeOwn=value.context==Context;});return 0;}
  }
  [ComVisible(true),ClassInterface(ClassInterfaceType.None)]public sealed class DeviceEvents : DeviceCallback {
   readonly WindowsPanel owner;public DeviceEvents(WindowsPanel owner){this.owner=owner;}
   int Dirty(){owner.Enqueue(delegate{owner.topologyDirty=true;});return 0;}
   public int OnDeviceStateChanged(string id,uint state){return Dirty();}public int OnDeviceAdded(string id){return Dirty();}public int OnDeviceRemoved(string id){return Dirty();}
   public int OnDefaultDeviceChanged(int flow,int role,string id){return flow==0&&role==1?Dirty():0;}public int OnPropertyValueChanged(string id,PropertyKey key){return Dirty();}
  }
  [ComVisible(true),Guid("657804FA-D6AD-4496-8A60-352752AF4F89"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface VolumeCallback {[PreserveSig]int OnNotify(IntPtr data);}
  [ComVisible(true),Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]public interface DeviceCallback {
   [PreserveSig]int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)]string id,uint state);[PreserveSig]int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)]string id);[PreserveSig]int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)]string id);
   [PreserveSig]int OnDefaultDeviceChanged(int flow,int role,[MarshalAs(UnmanagedType.LPWStr)]string id);[PreserveSig]int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)]string id,PropertyKey key);
  }
  [StructLayout(LayoutKind.Sequential)]public struct PropertyKey {public Guid format;public uint id;}
  [ComImport,Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]class Enumerator{}
  [StructLayout(LayoutKind.Sequential)]struct KsProperty{public Guid set;public uint id,flags;}
  [ComImport,Guid("28F54685-06FD-11D2-B27A-00A0C9223196"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface KsControl{
   [PreserveSig]int KsProperty(ref KsProperty property,uint length,IntPtr data,uint dataLength,out uint returned);
  }
  [ComImport,Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface DeviceTopology{
   [PreserveSig]int GetConnectorCount(out uint count);[PreserveSig]int GetConnector(uint index,out Connector connector);
  }
  [ComImport,Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface Connector{
   [PreserveSig]int GetType(out int type);[PreserveSig]int GetDataFlow(out int flow);[PreserveSig]int ConnectTo(Connector other);[PreserveSig]int Disconnect();
   [PreserveSig]int IsConnected([MarshalAs(UnmanagedType.Bool)]out bool connected);[PreserveSig]int GetConnectedTo(out Connector other);
   [PreserveSig]int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)]out string id);[PreserveSig]int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)]out string id);
  }
  [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface DeviceEnumerator {
   [PreserveSig]int EnumAudioEndpoints(int flow,uint state,out DeviceCollection collection);[PreserveSig]int GetDefaultAudioEndpoint(int flow,int role,out Device device);[PreserveSig]int GetDevice([MarshalAs(UnmanagedType.LPWStr)]string id,out Device device);
   [PreserveSig]int RegisterEndpointNotificationCallback(DeviceCallback callback);[PreserveSig]int UnregisterEndpointNotificationCallback(DeviceCallback callback);
  }
  [ComImport,Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]interface DeviceCollection {[PreserveSig]int GetCount(out uint count);[PreserveSig]int Item(uint index,out Device device);}
  [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface Device {[PreserveSig]int Activate(ref Guid iid,uint context,IntPtr args,[MarshalAs(UnmanagedType.IUnknown)]out object value);[PreserveSig]int OpenPropertyStore(uint access,out DevicePropertyStore store);[PreserveSig]int GetId(out IntPtr id);[PreserveSig]int GetState(out uint state);}
  // PKEY_Device_FriendlyName, same property/vtable as WindowsAudio.Inventory.
  [ComImport,Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface DevicePropertyStore {
   [PreserveSig]int GetCount(out uint count);[PreserveSig]int GetAt(uint index,out PropertyKey key);[PreserveSig]int GetValue(ref PropertyKey key,out PropertyValue value);[PreserveSig]int SetValue(ref PropertyKey key,ref PropertyValue value);[PreserveSig]int Commit();
  }
  [StructLayout(LayoutKind.Explicit,Size=24)]internal struct PropertyValue{[FieldOffset(0)]public ushort type;[FieldOffset(8)]public IntPtr pointer;}
  [DllImport("ole32.dll")]static extern int PropVariantClear(ref PropertyValue value);
  [ComImport,Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface EndpointVolume {
   [PreserveSig]int RegisterControlChangeNotify(VolumeCallback callback);[PreserveSig]int UnregisterControlChangeNotify(VolumeCallback callback);[PreserveSig]int GetChannelCount(out uint count);
   [PreserveSig]int SetMasterVolumeLevel(float level,ref Guid context);[PreserveSig]int SetMasterVolumeLevelScalar(float level,ref Guid context);[PreserveSig]int GetMasterVolumeLevel(out float level);[PreserveSig]int GetMasterVolumeLevelScalar(out float level);
   [PreserveSig]int SetChannelVolumeLevel(uint channel,float level,ref Guid context);[PreserveSig]int SetChannelVolumeLevelScalar(uint channel,float level,ref Guid context);[PreserveSig]int GetChannelVolumeLevel(uint channel,out float level);[PreserveSig]int GetChannelVolumeLevelScalar(uint channel,out float level);
   [PreserveSig]int SetMute([MarshalAs(UnmanagedType.Bool)]bool mute,ref Guid context);[PreserveSig]int GetMute([MarshalAs(UnmanagedType.Bool)]out bool mute);
  }
  [ComImport,Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]internal interface Meter {[PreserveSig]int GetPeakValue(out float peak);}
 }
}
