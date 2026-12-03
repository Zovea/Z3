using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpeakerBlast;

// In-process audio engine. Ported 2026-10-15 from the retired Bun backend (defunct-bun/live-audio.mjs,
// defunct-bun/windows-audio.mjs and the /api/live + /api/windows routes of defunct-bun/server.mjs).
// Mike 2026-10-15: "Drop Bun!"; plan signed off by Sol. The JS ran on one thread: here every state change
// (window calls, native receipts, timers) runs under EngineHost's single lock, so they interleave the same way.
// JSON values keep their JS meaning: a missing key is undefined, JSON null is defined, typeof checks are kept.

sealed class EngineError(string message,int status=400):Exception(message){public int Status{get;}=status;}

static class Js {
    public static readonly JsonSerializerOptions Options=new(){PropertyNameCaseInsensitive=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    // JS /^...$/ without the m flag ends at end of input (.NET $ also matches before a final \n), and \d is ASCII only.
    public static readonly Regex Identity=new(@"^[A-Za-z0-9_-]{8,128}\z",RegexOptions.CultureInvariant);
    public static readonly Regex Digits=new(@"^[0-9]{1,20}\z",RegexOptions.CultureInvariant);
    public static long Now()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static string Json(JsonNode? n)=>n?.ToJsonString(Options)??"null";
    public static JsonNode? Get(JsonNode? o,string key)=>o is JsonObject obj&&obj.TryGetPropertyValue(key,out var v)?v:null;
    public static bool Defined(JsonNode? o,string key)=>o is JsonObject obj&&obj.ContainsKey(key);
    static JsonValueKind Kind(JsonNode? n)=>n?.GetValueKind()??JsonValueKind.Null;
    public static bool IsString(JsonNode? n,out string s){if(Kind(n)==JsonValueKind.String){s=n!.GetValue<string>();return true;}s="";return false;}
    public static bool IsBool(JsonNode? n,out bool b){var k=Kind(n);b=k==JsonValueKind.True;return k is JsonValueKind.True or JsonValueKind.False;}
    // typeof number && Number.isFinite
    public static bool IsNumber(JsonNode? n,out double d){d=0;return Kind(n)==JsonValueKind.Number&&double.TryParse(n!.ToJsonString(),NumberStyles.Float,CultureInfo.InvariantCulture,out d)&&double.IsFinite(d);}
    public static bool IsInteger(JsonNode? n,out double d)=>IsNumber(n,out d)&&Math.Floor(d)==d;
    public static bool Truthy(JsonNode? n)=>Kind(n) switch{JsonValueKind.Null or JsonValueKind.False=>false,JsonValueKind.Number=>IsNumber(n,out var d)&&d!=0,JsonValueKind.String=>n!.GetValue<string>().Length>0,_=>true};
    // Number(value) for relational comparisons such as e.controlsVersion>=2 (undefined -> NaN, null -> 0).
    public static double ToNumber(JsonNode? n){
        switch(Kind(n)){
            case JsonValueKind.Number:return IsNumber(n,out var d)?d:double.NaN;
            case JsonValueKind.True:return 1;
            case JsonValueKind.False:return 0;
            case JsonValueKind.String:{var s=n!.GetValue<string>().Trim();return s.Length==0?0:double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out var v)?v:double.NaN;}
            default:return double.NaN;
        }
    }
    // value===number
    public static bool Is(JsonNode? n,double value)=>IsNumber(n,out var d)&&d==value;
    public static bool Same(JsonNode? n,string s)=>IsString(n,out var t)&&t==s;
    public static bool SameHost(JsonNode? n,string host)=>IsString(n,out var t)&&t.ToLowerInvariant()==host.ToLowerInvariant();
    // String(value) for messages: new Error(e.error).
    public static string Text(JsonNode? n)=>n==null?"":IsString(n,out var s)?s:n.ToJsonString(Options);
    // {...value}
    public static JsonObject Spread(JsonNode? n){var o=new JsonObject();if(n is JsonObject s)foreach(var (k,v) in s)o[k]=v?.DeepClone();return o;}
    // Object.assign(target||{},source)
    public static void Assign(JsonNode? target,JsonNode? source){if(target is not JsonObject t||source is not JsonObject s)return;foreach(var (k,v) in s.ToList())t[k]=v?.DeepClone();}
    // for(const o of value||[]): falsy -> none; array -> items; string -> characters; anything else is a TypeError.
    public static IEnumerable<JsonNode?> Iterate(JsonNode? n){
        if(!Truthy(n))return [];
        if(n is JsonArray a)return a.ToList();
        if(Kind(n)==JsonValueKind.String)return n!.GetValue<string>().Select(c=>(JsonNode?)JsonValue.Create(c.ToString()));
        throw new InvalidOperationException("Value is not iterable.");
    }
    // array.find(x=>x.id===id); a null element is a TypeError in JS.
    public static JsonObject? FindById(JsonArray items,JsonNode? id){
        foreach(var x in items){if(x==null)throw new InvalidOperationException("Cannot read properties of null.");if(IsString(id,out var s)&&Same(Get(x,"id"),s))return x as JsonObject;}
        return null;
    }
    // JSON.stringify leaves undefined out; null is treated the same here (the window reads both as absent).
    public static void Put(JsonObject o,string key,JsonNode? value){if(value!=null)o[key]=value.DeepClone();}
    public static JsonObject Error(string message)=>new(){["type"]="error",["error"]=message};
    public static string Tail(string s)=>s.Length>4096?s[^4096..]:s;
}

// setTimeout/clearTimeout. Callbacks run under the engine lock, like the JS event loop.
sealed class JsTimer {
    System.Threading.Timer? timer;bool cleared;
    public static JsTimer Set(object gate,int milliseconds,Action action){
        var t=new JsTimer();
        t.timer=new System.Threading.Timer(_=>{lock(gate){if(t.cleared)return;t.cleared=true;t.timer?.Dispose();try{action();}catch(Exception ex){Debug.WriteLine(ex);}}},null,milliseconds,Timeout.Infinite);
        return t;
    }
    public void Clear(){cleared=true;timer?.Dispose();}
}

// child_process.spawn(executable,[],{cwd:root,windowsHide:true,stdio:'pipe',shell:false}) with utf8 streams.
// Stdout/stderr chunks and the final close (after exit and both streams end) are delivered under the engine lock.
sealed class NativeProcess(object gate,HashSet<NativeProcess> children) {
    static readonly UTF8Encoding Utf8=new(false);
    Process? process;StreamWriter? input;string? signal;bool closed;
    public Action<string>? Stdout,Stderr,Failed;public Action<int?,string?>? Closed;
    public void Start(string executable,string directory,string firstLine,bool keepInput){
        var info=new ProcessStartInfo(executable){WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=Utf8,StandardOutputEncoding=Utf8,StandardErrorEncoding=Utf8};
        try{process=Process.Start(info)??throw new InvalidOperationException("The native process did not start.");}
        catch(Exception ex){
            // Node reports a failed spawn asynchronously: 'error', then 'close' with a negative code.
            closed=true;
            _=Task.Run(()=>{lock(gate){Safe(()=>Failed?.Invoke(ex.Message));Safe(()=>Closed?.Invoke(-1,null));}});
            return;
        }
        children.Add(this);
        input=process.StandardInput;input.AutoFlush=true;
        Write(firstLine);if(!keepInput)End(null);
        var p=process;
        var output=Task.Run(()=>Pump(p.StandardOutput,s=>Stdout?.Invoke(s)));
        var errors=Task.Run(()=>Pump(p.StandardError,s=>Stderr?.Invoke(s)));
        _=Task.Run(async()=>{
            try{await Task.WhenAll(output,errors);}catch{}
            try{await p.WaitForExitAsync();}catch{}
            lock(gate){
                int? code=null;
                try{if(signal==null)code=p.ExitCode;}catch{}
                closed=true;children.Remove(this);
                Safe(()=>Closed?.Invoke(code,signal));
            }
            p.Dispose();
        });
    }
    async Task Pump(StreamReader reader,Action<string> sink){
        var buffer=new char[16384];
        while(true){
            int count;
            try{count=await reader.ReadAsync(buffer,0,buffer.Length);}catch{return;}
            if(count==0)return;
            var chunk=new string(buffer,0,count);
            lock(gate)Safe(()=>sink(chunk));
        }
    }
    // child.kill(): TerminateProcess; Node then reports code null and signal SIGTERM.
    public void Kill(){if(closed||process==null)return;try{if(!process.HasExited){process.Kill();signal??="SIGTERM";}}catch{}}
    // stdin errors (child gone, input already ended) are ignored, as child.stdin.on('error',()=>{}).
    public void Write(string text){try{input?.Write(text);}catch{}}
    public void End(string? text){try{if(text!=null)input?.Write(text);}catch{}try{input?.Close();}catch{}}
    static void Safe(Action action){try{action();}catch(Exception ex){Debug.WriteLine(ex);}}
}

// Port of live-audio.mjs (createLiveAudio, validateLive, validateControl).
sealed class LiveEngine(object gate,HashSet<NativeProcess> children,string root,string host) {
    public const int ControlsVersion=3;public const string NativeRevision="3.4";
    readonly string executable=Path.Combine(root,"windows","SpeakerBlast.LiveAudio.v3.4.exe");
    readonly string instanceId=Guid.NewGuid().ToString();
    readonly List<Action<JsonObject>> listeners=[];
    sealed class Pending(TaskCompletionSource<JsonObject> completion){public readonly TaskCompletionSource<JsonObject> Completion=completion;public JsTimer? Timer;}
    sealed class Job(JsonObject request,string signature){
        public readonly JsonObject Request=request;public readonly string Signature=signature;public string State="starting";
        public readonly List<JsonObject> Events=[];public NativeProcess? Child;
        public readonly Dictionary<string,Pending> Pending=[];public readonly Dictionary<string,(string signature,Task<JsonObject> task)> Commands=[];
        public readonly HashSet<string> RequestedOutputs=new(StringComparer.OrdinalIgnoreCase);
        public JsonNode? Meter,Master,SourceControl,RestoreSource,Revision,Error,SyncEnabled;public bool? ControlsReady;public string? Final;public JsTimer? KillTimer;public int MembershipVersion;
        public JsonArray Outputs=>(JsonArray)Request["outputs"]!;
        public string RequestId=>Request["requestId"]!.GetValue<string>();
        public string SourceId=>Request["sourceId"]!.GetValue<string>();
        public bool ProcessMode=>Js.Truthy(Js.Get(Request,"sourceSessionInstanceId"));
    }
    Job? active,last;readonly Dictionary<string,Job> records=[];
    static bool Revision(Job job,params string[] allowed)=>Js.IsString(job.Revision,out var r)&&allowed.Contains(r);
    static readonly string[] Ackd=["3.2","3.3","3.4"];

    public static JsonObject ValidateLive(JsonNode? value,string host){
        if(!Js.Truthy(value)||!Js.SameHost(Js.Get(value,"host"),host))throw new EngineError("Choose the current Windows host.");
        if(!Js.IsString(Js.Get(value,"requestId"),out var requestId)||!Js.Identity.IsMatch(requestId))throw new EngineError("A stable requestId is required.");
        if(!Js.IsString(Js.Get(value,"sourceId"),out var sourceId)||sourceId.Length==0||sourceId.Length>4096)throw new EngineError("Select a capture source.");
        var sessionNode=Js.Get(value,"sourceSessionInstanceId");var session="";
        if(sessionNode!=null&&(!Js.IsString(sessionNode,out session)||session.Length>4096))throw new EngineError("Select an exact audio session instance.");
        var processMode=session.Length>0;
        if(processMode&&(!Js.IsInteger(Js.Get(value,"sourceProcessId"),out var pid)||pid<1||pid>0xffffffff||pid==Environment.ProcessId||!Js.IsString(Js.Get(value,"sourceProcessStartedAt"),out var started)||!Js.Digits.IsMatch(started)||Js.Get(value,"replaceOriginal")?.GetValueKind()!=JsonValueKind.True))
            throw new EngineError("Application routing needs its current session/process lifetime and explicit original-render handoff.");
        if(Js.Get(value,"outputs") is not JsonArray list||list.Count==0||list.Count>31)throw new EngineError("Select 1–31 additional outputs.");
        var ids=new HashSet<string>();if(!processMode)ids.Add(sourceId.ToLowerInvariant());
        var outputs=new JsonArray();
        foreach(var o in list){
            if(!Js.IsString(Js.Get(o,"id"),out var id)||id.Length==0||id.Length>4096||ids.Contains(id.ToLowerInvariant()))throw new EngineError("The capture source cannot receive fan-out; target IDs must be unique.");
            ids.Add(id.ToLowerInvariant());
            if(!Js.IsInteger(Js.Get(o,"delayMs"),out var delay)||delay< -1000||delay>300)throw new EngineError("Delay must be a whole number from -1000 to 300 ms.");
            if(Js.Defined(o,"enabled")&&!Js.IsBool(Js.Get(o,"enabled"),out _))throw new EngineError("Output enabled must be boolean.");
            if(Js.Defined(o,"volume")&&(!Js.IsNumber(Js.Get(o,"volume"),out var volume)||volume<0||volume>1))throw new EngineError("Volume must be 0–1.");
            if(Js.Defined(o,"latencyMs")&&(!Js.IsInteger(Js.Get(o,"latencyMs"),out var latency)||latency<0||latency>1000))throw new EngineError("Latency must be 0-1000 whole milliseconds.");
            if(Js.Defined(o,"fixedDelayOnly")&&!Js.IsBool(Js.Get(o,"fixedDelayOnly"),out _))throw new EngineError("fixedDelayOnly must be boolean.");
            outputs.Add(new JsonObject{["id"]=id,["delayMs"]=Js.Get(o,"delayMs")!.DeepClone(),["latencyMs"]=Js.Get(o,"latencyMs")?.DeepClone()??JsonValue.Create(0),["fixedDelayOnly"]=Js.Get(o,"fixedDelayOnly")?.DeepClone()??JsonValue.Create(false),["enabled"]=Js.Get(o,"enabled")?.DeepClone()??JsonValue.Create(true),["volume"]=Js.Get(o,"volume")?.DeepClone()??JsonValue.Create(1)});
        }
        foreach(var field in new[]{"sourceControl","restoreSource","master"})if(Js.Defined(value,field)){
            var control=Js.Get(value,field);
            if(!Js.Truthy(control)||!Js.IsBool(Js.Get(control,"enabled"),out _)||!Js.IsNumber(Js.Get(control,"volume"),out var v)||v<0||v>1)throw new EngineError("Source settings need boolean enabled and 0–1 volume.");
        }
        if(Js.Defined(value,"syncEnabled")&&!Js.IsBool(Js.Get(value,"syncEnabled"),out _))throw new EngineError("syncEnabled must be boolean.");
        var request=new JsonObject{["action"]="live",["host"]=host,["requestId"]=requestId,["sourceId"]=sourceId};
        if(processMode){request["sourceSessionInstanceId"]=session;request["sourceProcessId"]=Js.Get(value,"sourceProcessId")!.DeepClone();request["sourceProcessStartedAt"]=Js.Get(value,"sourceProcessStartedAt")!.DeepClone();request["replaceOriginal"]=true;}
        request["outputs"]=outputs;request["syncEnabled"]=Js.Get(value,"syncEnabled")?.DeepClone()??JsonValue.Create(true);
        if(Js.Defined(value,"sourceLatencyMs")){
            if(!Js.IsInteger(Js.Get(value,"sourceLatencyMs"),out var mainLatency)||mainLatency<0||mainLatency>1000)throw new EngineError("Main latency must be 0-1000 whole milliseconds.");
            request["sourceLatencyMs"]=mainLatency;
        }
        foreach(var field in new[]{"master","sourceControl","restoreSource"}){var c=Js.Get(value,field);if(Js.Truthy(c))request[field]=new JsonObject{["enabled"]=Js.Get(c,"enabled")?.DeepClone(),["volume"]=Js.Get(c,"volume")?.DeepClone()};}
        return request;
    }
    static JsonObject ValidateControl(JsonNode? value,Job? job){
        if(job==null||job.State!="live")throw new EngineError("Start live routing before changing an output.");
        if(!Js.Same(Js.Get(value,"requestId"),job.RequestId))throw new EngineError("This route changed. Refresh before controlling it.",409);
        if(!Js.IsString(Js.Get(value,"commandId"),out var commandId)||!Js.Identity.IsMatch(commandId))throw new EngineError("A stable commandId is required.");
        var id=Js.Get(value,"id");
        if(!Js.Same(id,"$master")&&!Js.Same(id,job.SourceId)&&!job.Outputs.Any(o=>Js.IsString(id,out var s)&&Js.Same(Js.Get(o,"id"),s)))throw new EngineError("Choose an output in the current route.");
        var command=new JsonObject{["action"]=Js.Same(id,"$master")?"master":"output",["requestId"]=Js.Get(value,"requestId")!.DeepClone(),["id"]=id?.DeepClone(),["commandId"]=commandId};
        if(Js.Defined(value,"enabled")){if(!Js.IsBool(Js.Get(value,"enabled"),out var enabled))throw new EngineError("enabled must be boolean.");command["enabled"]=enabled;}
        if(Js.Defined(value,"volume")){if(!Js.IsNumber(Js.Get(value,"volume"),out var v)||v<0||v>1)throw new EngineError("Volume must be 0–1.");command["volume"]=Js.Get(value,"volume")!.DeepClone();}
        if(Js.Defined(value,"fixedDelayOnly")){if(!Js.IsBool(Js.Get(value,"fixedDelayOnly"),out var f)||Js.Same(id,"$master")||Js.Same(id,job.SourceId)&&!job.ProcessMode)throw new EngineError("fixedDelayOnly needs a routed output and a boolean.");command["fixedDelayOnly"]=f;}
        if(!command.ContainsKey("enabled")&&!command.ContainsKey("volume")&&!command.ContainsKey("fixedDelayOnly"))throw new EngineError("Choose on/off, volume or fixed delay only.");
        return command;
    }

    public Action Subscribe(Action<JsonObject> listener){listeners.Add(listener);return ()=>listeners.Remove(listener);}
    void Publish(){foreach(var listener in listeners.ToList()){try{listener(State());}catch(Exception ex){Debug.WriteLine(ex);}}}
    public bool Active=>active!=null;

    NativeProcess Invoke(JsonObject request,Action<JsonObject> onEvent,bool keepInput){
        var child=new NativeProcess(gate,children);var buffer="";var stderr="";
        child.Stdout=chunk=>{
            buffer+=chunk;if(buffer.Length>262144){child.Kill();onEvent(Js.Error("Oversized native receipt."));return;}
            int n;while((n=buffer.IndexOf('\n'))>=0){
                var line=buffer[..n].Trim();buffer=buffer[(n+1)..];
                if(line.Length>0){try{var e=JsonNode.Parse(line) as JsonObject;if(e==null||!Js.Truthy(Js.Get(e,"type")))throw new FormatException();onEvent(e);}catch{child.Kill();onEvent(Js.Error("Malformed native receipt."));}}
            }
        };
        child.Stderr=chunk=>stderr=Js.Tail(stderr+chunk);
        child.Failed=message=>onEvent(Js.Error(message));
        child.Closed=(code,signal)=>{var exit=new JsonObject{["type"]="exit",["code"]=code,["signal"]=signal};if(stderr.Length>0)exit["error"]=stderr;exit["incomplete"]=buffer.Trim().Length>0;onEvent(exit);};
        child.Start(executable,root,Js.Json(request)+"\n",keepInput);
        return child;
    }
    public Task<JsonObject> Probe(){
        if(!OperatingSystem.IsWindows())throw new EngineError("Live audio needs Windows.",501);
        var completion=new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonObject? result=null;JsonNode? failure=null;JsTimer? timer=null;NativeProcess? child=null;
        child=Invoke(new JsonObject{["action"]="probe"},e=>{
            var type=Js.Get(e,"type");
            if(Js.Same(type,"probe"))result=e;if(Js.Same(type,"error"))failure=Js.Get(e,"error");
            if(Js.Same(type,"exit")){
                timer?.Clear();
                if(!Js.Is(Js.Get(e,"code"),0)||Js.Truthy(failure)||result==null||!Js.SameHost(Js.Get(result,"host"),host))
                    completion.TrySetException(new EngineError(Js.Truthy(failure)?Js.Text(failure):Js.Truthy(Js.Get(e,"error"))?Js.Text(Js.Get(e,"error")):"Capture probe failed."));
                else{var r=Js.Spread(result);r["instanceId"]=instanceId;completion.TrySetResult(r);}
            }
        },false);
        timer=JsTimer.Set(gate,15000,()=>{child.Kill();completion.TrySetException(new EngineError("Capture probe timed out."));});
        return completion.Task;
    }
    public Task<JsonObject> Endpoint(JsonNode? value){
        if(!OperatingSystem.IsWindows())throw new EngineError("Windows endpoint controls need Windows.",501);
        if(!Js.Truthy(value)||!Js.IsString(Js.Get(value,"id"),out var id)||id.Length==0||id.Length>4096)throw new EngineError("Choose an exact Windows endpoint.");
        if(Js.Defined(value,"volume")&&(!Js.IsNumber(Js.Get(value,"volume"),out var v)||v<0||v>1))throw new EngineError("Volume must be 0-1.");
        if(Js.Defined(value,"enabled")&&!Js.IsBool(Js.Get(value,"enabled"),out _))throw new EngineError("enabled must be boolean.");
        if(!Js.Defined(value,"volume")&&!Js.Defined(value,"enabled"))throw new EngineError("Choose volume or mute.");
        var request=new JsonObject{["action"]="endpoint",["id"]=id};
        if(Js.Defined(value,"volume"))request["volume"]=Js.Get(value,"volume")?.DeepClone();
        if(Js.Defined(value,"enabled"))request["enabled"]=Js.Get(value,"enabled")?.DeepClone();
        var completion=new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonObject? result=null;JsonNode? failure=null;JsTimer? timer=null;NativeProcess? child=null;
        child=Invoke(request,e=>{
            var type=Js.Get(e,"type");
            if(Js.Same(type,"endpoint"))result=e;if(Js.Same(type,"error"))failure=Js.Get(e,"error");
            if(Js.Same(type,"exit")){
                timer?.Clear();
                if(!Js.Is(Js.Get(e,"code"),0)||Js.Truthy(failure)||result==null)
                    completion.TrySetException(new EngineError(Js.Truthy(failure)?Js.Text(failure):Js.Truthy(Js.Get(e,"error"))?Js.Text(Js.Get(e,"error")):"Windows endpoint change unconfirmed."));
                else completion.TrySetResult(result);
            }
        },false);
        timer=JsTimer.Set(gate,5000,()=>{child.Kill();completion.TrySetException(new EngineError("Windows endpoint change timed out."));});
        return completion.Task;
    }
    public JsonObject State(){
        var job=last;
        var state=new JsonObject{["instanceId"]=instanceId,["host"]=host,["active"]=active!=null,["controlsVersion"]=ControlsVersion};
        if(job==null){state["job"]=null;return state;}
        var j=new JsonObject{["requestId"]=job.RequestId,["state"]=job.State,["sourceId"]=job.SourceId,
            ["sourceSessionInstanceId"]=Js.Get(job.Request,"sourceSessionInstanceId")?.DeepClone()??JsonValue.Create(""),
            ["captureMode"]=job.ProcessMode?"processTree":"endpointMix",
            ["originalRenderSuppressed"]=Js.Get(job.Meter,"originalRenderSuppressed")?.DeepClone()??JsonValue.Create(false),
            ["outputs"]=job.Outputs.DeepClone(),["membershipVersion"]=job.MembershipVersion};
        Js.Put(j,"master",job.Master);Js.Put(j,"sourceControl",job.SourceControl);Js.Put(j,"restoreSource",job.RestoreSource);Js.Put(j,"nativeRevision",job.Revision);
        var sync=Js.Get(job.Meter,"sync");
        if(Js.Truthy(sync)){var s=Js.Spread(sync);s["enabled"]=(job.SyncEnabled??Js.Get(sync,"enabled"))?.DeepClone();j["sync"]=s;}
        if(job.ControlsReady is bool ready)j["controlsReady"]=ready;
        Js.Put(j,"error",job.Error);Js.Put(j,"meter",job.Meter);
        j["events"]=new JsonArray(job.Events.Select(e=>(JsonNode?)e.DeepClone()).ToArray());j["audibleVerified"]=false;
        state["job"]=j;return state;
    }
    public Task<JsonObject> Start(JsonNode? value){
        if(!OperatingSystem.IsWindows())throw new EngineError("Live audio needs Windows.",501);
        var request=ValidateLive(value,host);var signature=Js.Json(request);var requestId=request["requestId"]!.GetValue<string>();
        if(records.TryGetValue(requestId,out var previous)){
            if(previous.Signature!=signature)throw new EngineError("requestId already used with different content.",409);
            var deduplicated=State();deduplicated["deduplicated"]=true;return Task.FromResult(deduplicated);
        }
        if(active!=null)throw new EngineError("Live routing is already active. Stop it first.",409);
        var job=new Job(request,signature);
        active=last=job;records[requestId]=job;
        Publish();
        return Run(job);
    }
    async Task<JsonObject> Run(Job job){
        try{
            Task<JsonObject> probing;lock(gate)probing=Probe();
            var current=await probing.ConfigureAwait(false);
            lock(gate){
                if(job.State=="stopping"){job.State="stopped";active=null;Publish();return State();}
                var peaks=Js.Get(current,"peaks") as JsonArray??new JsonArray();
                bool Live(string id)=>peaks.Any(p=>Js.Same(Js.Get(p,"id"),id));
                if(!Live(job.SourceId))throw new EngineError("Selected capture endpoint is no longer active: "+job.SourceId);
                if(!job.Outputs.Any(o=>Js.Truthy(Js.Get(o,"enabled"))&&Js.IsString(Js.Get(o,"id"),out var id)&&Live(id)))throw new EngineError("No selected output is active. Reconnect a selected output and try Start again.");
                job.Child=Invoke(job.Request,e=>OnRouteEvent(job,e),true);
                return State();
            }
        }catch(Exception e){
            lock(gate){job.State="error";job.Error=e.Message;if(active==job)active=null;Publish();}
            throw;
        }
    }
    void Merge(Job job,JsonNode? o,bool allowNew=false){
        if(o==null)throw new InvalidOperationException("Cannot read properties of null.");
        var target=job.Outputs.FirstOrDefault(x=>Js.Same(Js.Get(x,"id"),Js.Text(Js.Get(o,"id"))));
        if(target==null){if(!allowNew)throw new InvalidOperationException("Native receipt contains an unknown output.");job.Outputs.Add(o.DeepClone());}
        else Js.Assign(target,o);
    }
    void OnRouteEvent(Job job,JsonObject e){
        var type=Js.Get(e,"type");
        if(Js.Same(type,"live")&&Js.IsNumber(Js.Get(e,"sampleRate"),out var sampleRate))Trace.Rate=sampleRate;
        if(Js.Same(type,"meter"))Trace.Meter(e);
        else{var copy=Js.Spread(e);copy.Remove("outputs");copy.Remove("master");copy.Remove("sourceControl");Trace.Write("native",copy);}
        if(Js.Same(type,"meter")){
            job.Meter=e;job.SourceControl=Js.Get(e,"sourceControl");if(Js.Truthy(Js.Get(e,"master")))job.Master=Js.Get(e,"master");
            if(Revision(job,Ackd))foreach(var o in Js.Iterate(Js.Get(e,"outputs")))Merge(job,o,job.RequestedOutputs.Contains(Js.Text(Js.Get(o,"id"))));
        }else{var copy=Js.Spread(e);copy["observedAt"]=Js.Now();job.Events.Add(copy);if(job.Events.Count>24)job.Events.RemoveAt(0);}
        if(Js.Same(type,"live")){
            Trace.RouteStarted(job.RequestId);
            job.State="live";job.ControlsReady=Js.ToNumber(Js.Get(e,"controlsVersion"))>=2;job.Master=Js.Get(e,"master");job.SourceControl=Js.Get(e,"sourceControl");
            job.Revision=Js.Get(e,"nativeRevision");job.RestoreSource=Js.Get(e,"restoreSource");job.SyncEnabled=Js.Get(job.Request,"syncEnabled");
            job.MembershipVersion=(int)Js.ToNumber(Js.Get(e,"membershipVersion"));
            if(Js.Get(e,"outputs") is JsonArray outputs)foreach(var o in outputs.ToList())Merge(job,o);
        }
        if(Js.Same(type,"control")||Js.Same(type,"controlError")){
            if(Js.Truthy(Js.Get(e,"requestId"))&&!Js.Same(Js.Get(e,"requestId"),job.RequestId))return;
            Pending? pending=null;var hasCommand=Js.IsString(Js.Get(e,"commandId"),out var commandId)&&job.Pending.TryGetValue(commandId,out pending);
            if(Js.Same(type,"control")){
                if(Js.Truthy(Js.Get(e,"master")))job.Master=Js.Get(e,"master");if(Js.Truthy(Js.Get(e,"sourceControl")))job.SourceControl=Js.Get(e,"sourceControl");
                var id=Js.Get(e,"id");var state=Js.Get(e,"state");
                foreach(var o in Js.Iterate(Js.Get(e,"outputs")))Merge(job,o,job.RequestedOutputs.Contains(Js.Text(Js.Get(o,"id"))));
                if(Js.Same(id,"$master"))job.Master=state;
                else if(Js.Same(id,"$sync")){if(state==null)throw new InvalidOperationException("Cannot read properties of undefined.");job.SyncEnabled=Js.Get(state,"enabled");}
                else if(Js.Same(id,"$outputs")){/* Membership ACK was merged above; no speaker has this synthetic identity. */}
                else if(Js.Same(id,job.SourceId)&&!job.ProcessMode)job.SourceControl=state;
                else Js.Assign(Js.FindById(job.Outputs,id),state);
            }
            if(hasCommand&&pending!=null){pending.Timer?.Clear();job.Pending.Remove(commandId);if(Js.Same(type,"control"))pending.Completion.TrySetResult(State());else pending.Completion.TrySetException(new EngineError(Js.Text(Js.Get(e,"error"))));}
        }
        if(Js.Same(type,"error")||Js.Same(type,"stopped")||Js.Same(type,"exit"))Trace.RouteEnded(job.RequestId);
        if(Js.Same(type,"error")){job.Error=Js.Get(e,"error");job.State="error";}
        if(Js.Same(type,"stopped"))job.Final="stopped";
        if(Js.Same(type,"exit")){
            job.KillTimer?.Clear();
            foreach(var pending in job.Pending.Values.ToList()){pending.Timer?.Clear();pending.Completion.TrySetException(new EngineError("Native route ended before this control was confirmed."));}job.Pending.Clear();
            var code=Js.Get(e,"code");var signal=Js.Truthy(Js.Get(e,"signal"));
            if(job.Final=="stopped"&&Js.Is(code,0)&&!signal&&!Js.Truthy(Js.Get(e,"incomplete")))job.State="stopped";
            else if(!(job.State=="error"&&Js.Is(code,1)&&!signal)){job.State="unknown";job.Error=Js.Truthy(Js.Get(e,"error"))?Js.Get(e,"error"):JsonValue.Create("Native process ended without clean cleanup receipt.");}
            if(active==job)active=null;
        }
        Publish();
    }
    Task<JsonObject> Send(Job job,JsonObject command){
        if(job.ControlsReady!=true)throw new EngineError("This native route does not support live output controls.");
        var signature=Js.Json(command);var commandId=command["commandId"]!.GetValue<string>();
        if(job.Commands.TryGetValue(commandId,out var existing)){if(existing.signature!=signature)throw new EngineError("commandId reused with different content.",409);return existing.task;}
        var completion=new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending=new Pending(completion);
        pending.Timer=JsTimer.Set(gate,5000,()=>{job.Pending.Remove(commandId);completion.TrySetException(new EngineError("Control unconfirmed. Read current state before retrying."));});
        job.Pending[commandId]=pending;job.Child!.Write(signature+"\n");
        job.Commands[commandId]=(signature,completion.Task);return completion.Task;
    }
    public Task<JsonObject> Control(JsonNode? value){
        var job=active;var command=ValidateControl(value,job);
        if(Js.Same(command["id"],"$master")&&!Revision(job!,Ackd))throw new EngineError("Stop and start routing to enable the shared master.");
        return Send(job!,command);
    }
    public Task<JsonObject> Sync(JsonNode? value){
        var job=active;
        if(job==null||job.State!="live"||!(Js.IsString(job.Revision,out var revision)&&revision.StartsWith('3')))throw new EngineError("This native route does not support Windows synchronization.");
        if(!Js.Same(Js.Get(value,"requestId"),job.RequestId)||!Js.IsString(Js.Get(value,"commandId"),out var commandId)||!Js.Identity.IsMatch(commandId)||!Js.IsBool(Js.Get(value,"enabled"),out var enabled))throw new EngineError("Choose the current route and a boolean synchronization setting.");
        return Send(job,new JsonObject{["action"]="sync",["requestId"]=job.RequestId,["commandId"]=commandId,["id"]="$sync",["enabled"]=enabled});
    }
    Task<JsonObject> Timing(JsonNode? value,string key){
        var job=active;
        // Use the same route identity, deduplication and ACK path as volume/on-off.
        var probe=Js.Spread(value);probe["enabled"]=true;ValidateControl(probe,job);
        var id=Js.Get(value,"id");
        if(Js.Same(id,"$master")||(Js.Same(id,job!.SourceId)&&!job.ProcessMode&&key!="latencyMs"))throw new EngineError("Use Main latency to align copies with the original speaker.");
        if(!Revision(job,Ackd))throw new EngineError("Stop and start routing to enable acknowledged timing controls.");
        int min=key=="delayMs"?-1000:0,max=key=="delayMs"?300:1000;
        if(!Js.IsInteger(Js.Get(value,key),out var amount)||amount<min||amount>max)throw new EngineError(key+" must be "+min+" to "+max+" whole milliseconds.");
        if(amount<0&&!Revision(job,"3.3","3.4"))throw new EngineError("Restart routing to enable negative relative offsets.");
        return Send(job,new JsonObject{["action"]=key=="delayMs"?"delay":"latency",["requestId"]=Js.Get(value,"requestId")!.DeepClone(),["commandId"]=Js.Get(value,"commandId")!.DeepClone(),["id"]=id!.DeepClone(),[key]=Js.Get(value,key)!.DeepClone()});
    }
    public Task<JsonObject> Delay(JsonNode? value)=>Timing(value,"delayMs");
    public Task<JsonObject> Latency(JsonNode? value)=>Timing(value,"latencyMs");
    public Task<JsonObject> AddOutputs(JsonNode? value){
        var job=active;
        if(job==null||job.State!="live"||job.MembershipVersion<1)throw new EngineError("The current route does not support incremental output membership.");
        if(!Js.Same(Js.Get(value,"requestId"),job.RequestId)||!Js.IsString(Js.Get(value,"commandId"),out var commandId)||!Js.Identity.IsMatch(commandId))throw new EngineError("Choose the current route and a stable command identity.");
        if(Js.Get(value,"outputs") is not JsonArray additions||additions.Count<1||additions.Count>31)throw new EngineError("Choose 1-31 output additions.");
        var known=job.Outputs.Select(o=>Js.Text(Js.Get(o,"id"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var probe=Js.Spread(job.Request);var combined=(JsonArray)job.Outputs.DeepClone();
        foreach(var output in additions){var id=Js.Text(Js.Get(output,"id"));if(known.Add(id))combined.Add(output?.DeepClone());}
        probe["outputs"]=combined;_ = ValidateLive(probe,host);
        // Validate duplicate identities too, but never copy their stale preference fields over live state.
        var requested=Js.Spread(job.Request);requested["outputs"]=additions.DeepClone();var canonical=ValidateLive(requested,host);
        // A late ACK or following meter remains authoritative after the command timeout.
        // Retain its validated identities so it cannot be mistaken for malformed native data
        // and kill healthy streams when the UI's wait has already ended.
        foreach(var output in (JsonArray)canonical["outputs"]!)job.RequestedOutputs.Add(Js.Text(Js.Get(output,"id")));
        return Send(job,new JsonObject{["action"]="membership",["id"]="$outputs",["requestId"]=job.RequestId,["commandId"]=commandId,["outputs"]=canonical["outputs"]!.DeepClone()});
    }
    public JsonObject Stop(){
        var job=active;
        if(job!=null){Trace.RouteEnded(job.RequestId);job.State="stopping";if(job.Child!=null){var child=job.Child;child.End("stop\n");job.KillTimer??=JsTimer.Set(gate,1500,()=>child.Kill());}}
        Publish();
        return State();
    }
}

// Port of windows-audio.mjs (createWindowsAudio, receiveWindowsInventory, validateWindowsPlay).
sealed class WindowsEngine(object gate,HashSet<NativeProcess> children,string root,string host) {
    static readonly HashSet<string> Terminal=["rendered","stopped","error","unknown"];
    readonly string executable=Path.Combine(root,"windows","SpeakerBlast.WindowsAudio.exe");
    readonly string instanceId=Guid.NewGuid().ToString();
    readonly List<Action<JsonObject>> listeners=[];
    sealed class Job(JsonObject request,string signature){
        public readonly JsonObject Request=request;public readonly string Signature=signature;public string State="checking";
        public readonly List<JsonObject> Events=[];public long CreatedAt=Js.Now(),UpdatedAt=Js.Now();public NativeProcess? Child;
        public JsonNode? Error;public string? FinalReceipt;public JsTimer? Timeout,KillTimer;
        public string RequestId=>Request["requestId"]!.GetValue<string>();
    }
    Job? active;Task<JsonObject>? inventoryPending;
    readonly OrderedDictionary<string,Job> jobs=[];
    public static bool IsTerminal(string state)=>Terminal.Contains(state);

    // Validate the native receiving boundary before publishing a session snapshot.
    // Keep exact instance identities; display names/PIDs/list positions never select sources.
    public static JsonObject ReceiveWindowsInventory(JsonObject result,string host,string instanceId){
        if(!Js.SameHost(Js.Get(result,"host"),host)||Js.Get(result,"outputs") is not JsonArray outputs)throw new EngineError("Windows inventory could not be read.");
        var sessions=Js.Defined(result,"sessions")?Js.Get(result,"sessions"):new JsonArray();var errors=Js.Defined(result,"sessionErrors")?Js.Get(result,"sessionErrors"):new JsonArray();
        if(sessions is not JsonArray sessionList||errors is not JsonArray)throw new EngineError("Malformed Windows session inventory.");
        var identities=new HashSet<string>();
        foreach(var s in sessionList){
            if(!Js.Truthy(s)||!Js.IsString(Js.Get(s,"endpointId"),out var endpointId)||endpointId.Length==0||!Js.IsString(Js.Get(s,"sessionInstanceId"),out var sessionInstanceId)||sessionInstanceId.Length==0
               ||!Js.IsString(Js.Get(s,"name"),out var name)||name.Length==0||!Js.IsInteger(Js.Get(s,"processId"),out var pid)||pid<0
               ||!(Js.IsString(Js.Get(s,"state"),out var state)&&state is "active" or "inactive" or "expired")
               ||!Js.IsNumber(Js.Get(s,"volume"),out var volume)||volume<0||volume>1||!Js.IsBool(Js.Get(s,"mute"),out _)
               ||!outputs.Any(d=>Js.Same(Js.Get(d,"id"),endpointId)))throw new EngineError("Malformed Windows session identity/state.");
            var key=JsonSerializer.Serialize(new[]{endpointId,sessionInstanceId});
            if(!identities.Add(key))throw new EngineError("Duplicate Windows session instance.");
        }
        var received=new JsonObject{["supported"]=true,["instanceId"]=instanceId,["host"]=host};
        Js.Put(received,"observedAt",Js.Get(result,"observedAt"));
        received["outputs"]=outputs.DeepClone();
        received["unavailableOutputs"]=Js.Get(result,"unavailableOutputs")?.DeepClone()??new JsonArray();
        received["endpointErrors"]=Js.Get(result,"endpointErrors")?.DeepClone()??new JsonArray();
        received["sessions"]=sessionList.DeepClone();received["sessionErrors"]=errors.DeepClone();
        received["readOnly"]=Js.Get(result,"readOnly")?.GetValueKind()==JsonValueKind.True;
        return received;
    }
    public static JsonObject ValidateWindowsPlay(JsonNode? value,string host){
        if(value is not (JsonObject or JsonArray)||!Js.SameHost(Js.Get(value,"host"),host))throw new EngineError("Choose outputs from this Windows host.");
        if(!Js.IsString(Js.Get(value,"requestId"),out var requestId)||!Js.Identity.IsMatch(requestId))throw new EngineError("A stable requestId is required.");
        if(!(Js.IsString(Js.Get(value,"kind"),out var kind)&&kind is "tts" or "tone"))throw new EngineError("Choose speech or timing beeps.");
        var text="";
        if(kind=="tts"&&(!Js.IsString(Js.Get(value,"text"),out text)||text.Trim().Length==0||text.Length>1000))throw new EngineError("Speech needs 1–1000 characters.");
        if(Js.Get(value,"outputs") is not JsonArray list||list.Count==0||list.Count>32)throw new EngineError("Select 1–32 Windows outputs.");
        var ids=new HashSet<string>();var outputs=new JsonArray();
        foreach(var o in list){
            if(!Js.IsString(Js.Get(o,"id"),out var id)||id.Length==0||id.Length>4096||ids.Contains(id.ToLowerInvariant()))throw new EngineError("Each selected output needs one unique native endpoint ID.");
            ids.Add(id.ToLowerInvariant());
            if(!Js.IsInteger(Js.Get(o,"delayMs"),out var delay)||delay<0||delay>5000)throw new EngineError("Each added delay must be a whole number from 0 to 5000 ms.");
            outputs.Add(new JsonObject{["id"]=id,["delayMs"]=Js.Get(o,"delayMs")!.DeepClone()});
        }
        return new JsonObject{["action"]="play",["host"]=host,["requestId"]=requestId,["kind"]=kind,["text"]=text,["outputs"]=outputs};
    }

    public Action Subscribe(Action<JsonObject> listener){listeners.Add(listener);return ()=>listeners.Remove(listener);}
    void Publish(){foreach(var listener in listeners.ToList()){try{listener(State());}catch(Exception ex){Debug.WriteLine(ex);}}}
    static void AssertPlatform(){if(!OperatingSystem.IsWindows())throw new EngineError("Native output selection and local TTS require this hub to run on Windows.",501);}

    // One bounded native child per inventory/play request.
    NativeProcess Invoke(JsonObject request,Action<JsonObject> onEvent,bool keepInput){
        var child=new NativeProcess(gate,children);var buffer="";var stderr="";var failed=false;
        void Fail(string error){if(!failed){failed=true;onEvent(Js.Error(error));}}
        child.Stdout=chunk=>{
            buffer+=chunk;
            if(buffer.Length>262144){Fail("Windows adapter returned an oversized response.");child.Kill();return;}
            int n;while((n=buffer.IndexOf('\n'))>=0){
                var line=buffer[..n].Trim();buffer=buffer[(n+1)..];
                if(line.Length==0)continue;
                try{var value=JsonNode.Parse(line) as JsonObject;if(value==null||!Js.IsString(Js.Get(value,"type"),out _))throw new FormatException();if(!failed)onEvent(value);}
                catch{Fail("Windows adapter returned malformed output.");child.Kill();}
            }
        };
        child.Stderr=chunk=>stderr=Js.Tail(stderr+chunk);
        child.Failed=message=>Fail("Windows adapter could not start: "+message);
        child.Closed=(code,signal)=>{var exit=new JsonObject{["type"]="exit",["code"]=code,["signal"]=signal};if(stderr.Trim().Length>0)exit["error"]=stderr.Trim();exit["incompleteLine"]=buffer.Trim().Length>0;onEvent(exit);};
        child.Start(executable,root,Js.Json(request)+"\n",keepInput);
        return child;
    }
    public Task<JsonObject> Inventory(){
        AssertPlatform();
        if(inventoryPending!=null)return inventoryPending;
        var completion=new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonObject? result=null;JsonNode? failure=null;JsTimer? timeout=null;NativeProcess? child=null;
        child=Invoke(new JsonObject{["action"]="outputs"},e=>{
            var type=Js.Get(e,"type");
            if(Js.Same(type,"inventory"))result=e;
            if(Js.Same(type,"error"))failure=Js.Get(e,"error");
            if(Js.Same(type,"exit")){
                timeout?.Clear();inventoryPending=null;// .finally(()=>inventoryPending=null)
                if(!Js.Is(Js.Get(e,"code"),0)||Js.Truthy(failure)||result==null||!Js.SameHost(Js.Get(result,"host"),host)||Js.Get(result,"outputs") is not JsonArray)
                    completion.TrySetException(new EngineError(Js.Truthy(failure)?Js.Text(failure):Js.Truthy(Js.Get(e,"error"))?Js.Text(Js.Get(e,"error")):"Windows inventory could not be read."));
                else{try{completion.TrySetResult(ReceiveWindowsInventory(result,host,instanceId));}catch(Exception ex){completion.TrySetException(ex);}}
            }
        },false);
        timeout=JsTimer.Set(gate,15000,()=>{failure=JsonValue.Create("Windows inventory timed out.");child.Kill();});
        inventoryPending=completion.Task;
        return inventoryPending;
    }
    JsonObject? View(Job? job){
        if(job==null)return null;
        var view=new JsonObject{["requestId"]=job.RequestId,["state"]=job.State,["host"]=host,["kind"]=job.Request["kind"]!.DeepClone(),["outputs"]=job.Request["outputs"]!.DeepClone(),["createdAt"]=job.CreatedAt,["updatedAt"]=job.UpdatedAt,
            ["events"]=new JsonArray(job.Events.Select(e=>(JsonNode?)e.DeepClone()).ToArray())};
        Js.Put(view,"error",job.Error);view["audibleVerified"]=false;
        return view;
    }
    public JsonObject State(string? requestId=null){
        var job=!string.IsNullOrEmpty(requestId)?(jobs.TryGetValue(requestId,out var j)?j:null):active??(jobs.Count>0?jobs.GetAt(jobs.Count-1).Value:null);
        return new JsonObject{["instanceId"]=instanceId,["host"]=host,["job"]=View(job)};
    }
    void Change(Job job,JsonObject e){
        job.UpdatedAt=Js.Now();var copy=Js.Spread(e);copy["observedAt"]=job.UpdatedAt;job.Events.Add(copy);if(job.Events.Count>48)job.Events.RemoveAt(0);
        var type=Js.Get(e,"type");
        if(Js.Same(type,"error")){job.State="error";job.Error=Js.Get(e,"error")?.DeepClone();}
        else if(Js.IsString(type,out var t)&&t is "preparing" or "scheduled" or "submitted" or "rendered" or "stopped")job.State=t;
    }
    public Task<JsonObject> Play(JsonNode? value){
        AssertPlatform();
        var request=ValidateWindowsPlay(value,host);var signature=Js.Json(request);var requestId=request["requestId"]!.GetValue<string>();
        if(jobs.TryGetValue(requestId,out var previous)){
            if(previous.Signature!=signature)throw new EngineError("This requestId was already used with different content.",409);
            var deduplicated=State(requestId);deduplicated["deduplicated"]=true;return Task.FromResult(deduplicated);
        }
        if(active!=null)throw new EngineError("A Windows playback is already active. Stop it before another request.",409);
        // Reserve before the asynchronous inventory read so concurrent requests cannot both begin.
        var job=new Job(request,signature);
        active=job;jobs[requestId]=job;
        Publish();
        return RunPlay(job);
    }
    async Task<JsonObject> RunPlay(Job job){
        try{
            Task<JsonObject> reading;lock(gate)reading=Inventory();
            var current=await reading.ConfigureAwait(false);
            lock(gate){
                if(job.State=="stopping"){Change(job,new JsonObject{["type"]="stopped"});active=null;return State(job.RequestId);}
                foreach(var selected in (JsonArray)job.Request["outputs"]!){
                    var id=selected!["id"]!.GetValue<string>();
                    var found=(Js.Get(current,"outputs") as JsonArray??new JsonArray()).FirstOrDefault(o=>Js.Same(Js.Get(o,"id"),id)&&Js.Same(Js.Get(o,"state"),"active")&&Js.SameHost(Js.Get(o,"host"),host));
                    if(!Js.Truthy(Js.Get(found,"routable")))throw new EngineError("A selected output is unavailable or cannot be mapped exactly: "+id);
                }
                job.State="starting";
                job.Child=Invoke(job.Request,e=>{
                    var type=Js.Get(e,"type");
                    if(Js.Same(type,"exit")){
                        job.Timeout?.Clear();job.KillTimer?.Clear();
                        var final=job.FinalReceipt;var code=Js.Get(e,"code");var signal=Js.Truthy(Js.Get(e,"signal"));
                        var compatible=(final=="rendered"&&Js.Is(code,0)&&!signal)||(final=="stopped"&&Js.Is(code,2)&&!signal)||(final=="error"&&Js.Is(code,1)&&!signal);
                        if(compatible)job.State=final!;
                        else{job.State="unknown";job.Error=Js.Truthy(Js.Get(e,"error"))?Js.Get(e,"error")!.DeepClone():JsonValue.Create("Windows adapter ended without a final receipt. Sound delivery is unconfirmed.");}
                        if(Js.Truthy(Js.Get(e,"incompleteLine"))&&job.State!="stopped"){job.State="unknown";job.Error=JsonValue.Create("Incomplete Windows adapter receipt.");}
                        if(active==job)active=null;
                    }else{
                        Change(job,e);
                        if(Js.IsString(type,out var t)&&t is "rendered" or "stopped" or "error"){job.FinalReceipt=t;job.State="finishing";}
                    }
                    Publish();
                },true);
                var child=job.Child;
                job.Timeout=JsTimer.Set(gate,200000,()=>{job.Error=JsonValue.Create("Windows operation timed out; sound delivery is unconfirmed.");job.State="unknown";child.Kill();});
                // Keep finite receipt history. Active jobs are never evicted.
                if(jobs.Count>64){var oldest=jobs.GetAt(0).Key;if(oldest!=job.RequestId)jobs.Remove(oldest);}
                return State(job.RequestId);
            }
        }catch(Exception e){
            lock(gate){Change(job,Js.Error(e.Message));if(active==job)active=null;Publish();}
            throw;
        }
    }
    public JsonObject Stop(){
        if(active!=null&&!Terminal.Contains(active.State)){
            var job=active;job.State="stopping";job.UpdatedAt=Js.Now();
            if(job.Child!=null){var child=job.Child;child.End("stop\n");job.KillTimer=JsTimer.Set(gate,1500,()=>child.Kill());}
        }
        Publish();return State();
    }
}

// Owns both engines and the one lock. Replaces the Bun HTTP server: the window calls these members directly.
public sealed class EngineHost : IDisposable {
    readonly object gate=new();readonly HashSet<NativeProcess> children=[];
    readonly LiveEngine live;readonly WindowsEngine windows;bool disposed;
    public EngineHost(string root){
        // The native adapters compare against Environment.MachineName.
        var host=Environment.MachineName;
        live=new LiveEngine(gate,children,root,host);windows=new WindowsEngine(gate,children,root,host);
    }
    static JsonNode? Node(object value)=>JsonNode.Parse(JsonSerializer.Serialize(value,Js.Options));
    static T As<T>(JsonNode node)=>node.Deserialize<T>(Js.Options)??throw new EngineError("No engine state.");
    async Task<T> Call<T>(Func<Task<JsonObject>> call){Task<JsonObject> pending;lock(gate)pending=call();return As<T>(await pending.ConfigureAwait(false));}
    bool WindowsBusy(){var job=windows.State()["job"];return job is JsonObject j&&!(Js.IsString(j["state"],out var state)&&WindowsEngine.IsTerminal(state));}

    public Route LiveState(){lock(gate)return As<Route>(live.State());}
    public Task<Route> LiveStart(object value){var request=Node(value);return Call<Route>(()=>{if(WindowsBusy())throw new EngineError("Stop speech or beeps before live audio.");return live.Start(request);});}
    public Task<Route> LiveControl(object value){var request=Node(value);return Call<Route>(()=>live.Control(request));}
    public Task<Route> LiveDelay(object value){var request=Node(value);return Call<Route>(()=>live.Delay(request));}
    public Task<Route> LiveLatency(object value){var request=Node(value);return Call<Route>(()=>live.Latency(request));}
    public Task<Route> LiveSync(object value){var request=Node(value);return Call<Route>(()=>live.Sync(request));}
    public Task<Route> LiveAddOutputs(object value){var request=Node(value);return Call<Route>(()=>live.AddOutputs(request));}
    public Route LiveStop(){lock(gate)return As<Route>(live.Stop());}
    public Task<JsonElement> LiveProbe()=>Call<JsonElement>(()=>live.Probe());
    public Task<JsonElement> WindowsEndpoint(object value){var request=Node(value);return Call<JsonElement>(()=>live.Endpoint(request));}
    public Task<Inventory> WindowsInventory()=>Call<Inventory>(()=>windows.Inventory());
    public JsonElement WindowsState(string? requestId=null){lock(gate)return As<JsonElement>(windows.State(requestId));}
    public Task<JsonElement> WindowsPlay(object value){var request=Node(value);return Call<JsonElement>(()=>{if(live.Active)throw new EngineError("Stop live routing before speech or beeps.");return windows.Play(request);});}
    public JsonElement WindowsStop(){lock(gate){live.Stop();return As<JsonElement>(windows.Stop());}}

    // Listeners run under the engine lock and must only hand the snapshot to their own Dispatcher.
    // The current route and Windows snapshots are delivered on subscribe.
    public IDisposable Subscribe(Action<JsonObject> route,Action<JsonObject> windowsState){
        lock(gate){
            var a=live.Subscribe(route);var b=windows.Subscribe(windowsState);
            route(live.State());windowsState(windows.State());
            return new Subscription(()=>{lock(gate){a();b();}});
        }
    }
    sealed class Subscription(Action dispose):IDisposable{int done;public void Dispose(){if(Interlocked.Exchange(ref done,1)==0)dispose();}}

    // Process exit: stop the route (the native adapter restores the original output) and any speech/beeps,
    // give the children their own cleanup ('stop' then the 1.5 s kill timer), then end anything left.
    public void Dispose(){
        lock(gate){if(disposed)return;disposed=true;live.Stop();windows.Stop();}
        var wait=Stopwatch.StartNew();
        while(wait.ElapsedMilliseconds<3000){lock(gate){if(children.Count==0)break;}Thread.Sleep(50);}
        lock(gate){foreach(var child in children.ToList())child.Kill();}
    }
}
