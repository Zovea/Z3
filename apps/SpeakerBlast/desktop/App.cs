using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace SpeakerBlast;

public class ControlState {
    public string id { get; set; } = "";
    public string name { get; set; } = "";
    public bool available { get; set; } = true;
    public string? unavailableReason { get; set; }
    public bool enabled { get; set; } = true;
    public bool selected { get; set; }
    public double volume { get; set; } = 1;
    public int delayMs { get; set; }
    public int latencyMs { get; set; }
    public bool fixedDelayOnly { get; set; }
    public int compensationMs { get; set; }
    public int clockCompensationMs { get; set; }
    public int bufferDelayMs { get; set; }
    public double renderPeak { get; set; }
    public double? endpointVolume { get; set; }
    public bool? endpointEnabled { get; set; }
    public Endpoint? endpoint { get; set; }
    public bool hidden { get; set; }
}
public class Endpoint { public double volume { get; set; } public bool enabled { get; set; } }
public class Device { public string id { get; set; } = ""; public string name { get; set; } = ""; public string state { get; set; } = ""; public bool routable { get; set; } public override string ToString() => name; }
public class AudioSession {
    public string endpointId { get; set; }=""; public string endpointName { get; set; }=""; public string sessionInstanceId { get; set; }="";
    public uint processId { get; set; } public string? processStartedAt { get; set; } public string name { get; set; }="";
    public string state { get; set; }=""; public double volume { get; set; } public bool mute { get; set; }
}
public class CaptureSource {
    public string endpointId { get; init; }=""; public string sessionInstanceId { get; init; }="";
    public uint processId { get; init; } public string? processStartedAt { get; init; }
    public string name { get; init; }=""; public bool available { get; init; }
    public string id=>Key(endpointId,sessionInstanceId);
    public static string Key(string endpoint,string session)=>session.Length==0?endpoint:JsonSerializer.Serialize(new[]{endpoint,session});
}
public class Inventory { public string host { get; set; } = ""; public List<Device> outputs { get; set; } = []; public List<Device> unavailableOutputs { get; set; }=[]; public List<JsonElement> endpointErrors { get; set; }=[]; public List<AudioSession> sessions { get; set; }=[]; public List<JsonElement> sessionErrors { get; set; }=[]; }
public class Job {
    public string requestId { get; set; } = "";
    public string sourceId { get; set; } = "";
    public string sourceSessionInstanceId { get; set; }="";
    public string captureMode { get; set; }=""; public bool originalRenderSuppressed { get; set; }
    public string state { get; set; } = "";
    public string? error { get; set; }
    public string? nativeRevision { get; set; }
    public bool controlsReady { get; set; }
    public int membershipVersion { get; set; }
    public ControlState? master { get; set; }
    public ControlState? sourceControl { get; set; }
    public Endpoint? restoreSource { get; set; }
    public List<ControlState> outputs { get; set; } = [];
    public JsonElement? sync { get; set; }
    public JsonElement? meter { get; set; }
}
public class Route { public string host { get; set; }=""; public bool active { get; set; } public Job? job { get; set; } }
public class Settings { public string host { get; set; } = ""; public string sourceId { get; set; } = ""; public string sourceSessionInstanceId { get; set; }=""; public Dictionary<string,ControlState> devices { get; set; } = []; public bool autoSync { get; set; } = true; public bool playing { get; set; } public double masterLevel { get; set; } = 1; public Dictionary<string,double> levels { get; set; } = []; public Dictionary<string,string> volumeModes { get; set; } = []; public string groupMode { get; set; } = "cap"; public int settingsVersion { get; set; } public List<string> hiddenDevices { get; set; } = []; public string agentVoiceId { get; set; } = ""; }

[ComImport]
[Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
class PolicyConfigClient {}

enum ERole { eConsole=0, eMultimedia=1, eCommunications=2 }

[Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig {
    [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
    [PreserveSig] int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
    [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
    [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr pMixFormat);
    [PreserveSig] int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
    [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
    [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
    [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr pMode);
    [PreserveSig] int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
    [PreserveSig] int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ERole role);
    [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
}

public class App {
    [STAThread] public static void Main(string[] args) {
        // This executable has one product entry. Removed verification flags cannot
        // launch a fixture, mutate settings or focus another window.
        if(args.Length>0){Environment.ExitCode=2;return;}
        using var owner=new Mutex(true,"Local\\"+WindowLifecycle.InstanceName,out var first);
        if(!first){WindowLifecycle.ActivateExisting();return;}
        // The engine belongs to this process. Reload exits cleanly before a helper starts a fresh process.
        using var engine=new EngineHost(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../..")));
        var app=new Application();
        app.DispatcherUnhandledException+=(_,e)=>{MessageBox.Show(e.Exception.Message,"SpeakerBlast");e.Handled=true;};
        app.Run(new MainWindow(engine));
        engine.Dispose();
        owner.ReleaseMutex();
    }
}

// Ordinary close hides to the notification area. A second launch posts .Hide or .Activate.
sealed class WindowLifecycle : IDisposable {
    [StructLayout(LayoutKind.Sequential)] struct MousePoint { public int x,y; }
    delegate bool WindowEnum(nint window,nint parameter);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool SetProp(nint window,string name,nint value);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern nint GetProp(nint window,string name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern nint RemoveProp(nint window,string name);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowEnum callback,nint parameter);
    [DllImport("user32.dll")] static extern bool PostMessage(nint window,uint message,nint w,nint l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window,out uint process);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out MousePoint point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(MousePoint point);
    [DllImport("user32.dll")] static extern nint GetParent(nint window);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="GetClassNameW")] static extern int ReadClassName(nint window,[Out] char[] name,int count);
    readonly MainWindow window;readonly HwndSource source;readonly string identity;readonly uint activateMessage,hideMessage;readonly nint handle;
    // Single-instance identity. ".8900" is only the historical name (no port or listener exists any more); it is kept
    // so a window from an older build is still found and activated instead of a second engine starting.
    internal const string InstanceName="SpeakerBlast.Desktop.8900";
    // Windows middle-click on the taskbar icon starts this process. The cursor is still on the taskbar.
    // A desktop or Start menu launch is not. Mike 2026-10-20: "Yea this on the tray not great fix that".
    static bool CursorOverTaskbar(){
        if(!GetCursorPos(out var point))return false;
        var target=WindowFromPoint(point);var buffer=new char[64];
        for(int i=0;target!=0&&i<16;i++,target=GetParent(target)){
            int count=ReadClassName(target,buffer,buffer.Length);if(count<=0)continue;var name=buffer.AsSpan(0,count);
            if(name.SequenceEqual("Shell_TrayWnd")||name.SequenceEqual("Shell_SecondaryTrayWnd"))return true;
        }
        return false;
    }
    public static void ActivateExisting(){
        var identity=InstanceName;var message=RegisterWindowMessage(identity+(CursorOverTaskbar()?".Hide":".Activate"));
        // Allow the first launch to finish creating its HWND without starting another window.
        for(int attempt=0;attempt<20;attempt++){
            nint found=0;
            EnumWindows((h,_)=>{if(GetProp(h,identity)!=0){found=h;return false;}return true;},0);
            if(found!=0){GetWindowThreadProcessId(found,out var pid);AllowSetForegroundWindow(pid);PostMessage(found,message,0,0);return;}
            Thread.Sleep(100);
        }
    }
    public WindowLifecycle(MainWindow window){
        this.window=window;identity=InstanceName;
        activateMessage=RegisterWindowMessage(identity+".Activate");hideMessage=RegisterWindowMessage(identity+".Hide");
        handle=new WindowInteropHelper(window).Handle;source=HwndSource.FromHwnd(handle)!;
        SetProp(handle,identity,1);source.AddHook(WindowMessage);
    }
    nint WindowMessage(nint h,int message,nint w,nint l,ref bool handled){
        var id=(uint)message;
        if(id==activateMessage){handled=true;window.Dispatcher.BeginInvoke(()=>{window.RestoreFromTray();SetForegroundWindow(handle);});}
        else if(id==hideMessage){handled=true;window.Dispatcher.BeginInvoke(()=>window.HideToTray());}
        return 0;
    }
    public void Dispose(){source.RemoveHook(WindowMessage);RemoveProp(handle,identity);}
}

public class MainWindow : Window {
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window,int attribute,ref int value,int size);
    static SolidColorBrush Brush(string hex)=>(SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    static readonly Brush Ink=Brush("#d8dde2"),Muted=Brush("#a0a8b0"),Green=Brush("#8fdc3c");
    readonly EngineHost engine;IDisposable? engineEvents;bool closed;
    readonly string settingsPath;
    WindowLifecycle? lifecycle;
    Forms.NotifyIcon? tray;Forms.ContextMenuStrip? trayMenu;Drawing.Icon? trayImage;
    bool allowClose,exiting;WindowState restoreState=WindowState.Normal;
    readonly JsonSerializerOptions json=new(){PropertyNameCaseInsensitive=true,WriteIndented=true};
    Inventory inventory=new(); Settings settings=new(); Route route=new();
    readonly Dictionary<string,Strip> strips=[];
    readonly Dictionary<string,AppStrip> appStrips=[];readonly StackPanel appList=new();
    readonly ComboBox agentVoice=new(){MinWidth=240,FontSize=12,DisplayMemberPath="name",SelectedValuePath="id",HorizontalAlignment=HorizontalAlignment.Left};
    readonly Dictionary<string,WindowsSessionState> appSessions=[];
    long sessionVersion=-1;
    readonly Dictionary<string,double> peaks=[];
    readonly HashSet<string> dirty=[];
    readonly StackPanel stripRow=new(){Orientation=Orientation.Horizontal};
    readonly StackPanel deviceRows=new();bool refreshingDevices,devicesVisible;List<WindowsEndpointState> deviceStates=[];
    readonly TextBlock status=Text("Connecting…",12);
    readonly System.Windows.Shapes.Ellipse statusDot=new(){Width=9,Height=9,Fill=Muted};
    readonly Button autoSync=new(){Width=22,Height=22};bool sourceOn=true;string? lastError;SyncPanel syncPanel=null!;
    readonly Button hiddenRail=new(){Width=96,Margin=new Thickness(4,0,0,0),Visibility=Visibility.Collapsed};
    readonly TextBox phrase=new(){Text="",Height=140,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true};
    readonly Button speak=new(){Content="Speak"},testStop=new(){Content="Stop speech"};
    readonly DispatcherTimer meterFrame=new(DispatcherPriority.Render){Interval=TimeSpan.FromMilliseconds(40)};
    readonly DispatcherTimer routeWatch=new(){Interval=TimeSpan.FromMilliseconds(250)};
    bool stopping;DateTime? recoverAt;DateTime lastRestart=DateTime.MinValue;
    string syncWatchRoute="";DateTime? sourceClockStalledAt,syncHealthyAt;DateTime syncRetryAfter;int syncRecoveryAttempts;
    DateTime lastMeterTick,lastUiPaint,lastRouteEvent;
    int recoveryAttempts;string? lastRecoveryError;
    // Runtime-only consent: never resume an application handoff on app launch.
    sealed record ProcessIdentity(string Endpoint,string Session,uint Pid,string StartedAt,string[] Outputs);
    ProcessIdentity? processIdentity;bool processPlaying;
    bool ProcessRoute=>processIdentity!=null||settings.sourceSessionInstanceId.Length>0||!string.IsNullOrEmpty(route.job?.sourceSessionInstanceId);
    bool WantsRoute=>ProcessRoute?processPlaying:settings.playing;
    int RecoveryDelay=>recoveryAttempts switch{0=>2,1=>5,2=>15,_=>60};
    WindowsPanelSnapshot? pendingWindows;int windowsQueued;
    Strip masterStrip=null!;
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint devInst,string id,uint flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out uint parent,uint devInst,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)] static extern int CM_Get_Device_IDW(uint devInst,StringBuilder buffer,int length,uint flags);
    static readonly Dictionary<string,string> kinds=new(StringComparer.OrdinalIgnoreCase);
    // Windows records how each output connects (its parent device): Miracast/Wi-Fi Direct cast, GPU HDMI audio, or Bluetooth.
    // Mike 8 Oct: "it should detect it's a tv/cast and populate".
    internal static string Kind(string id){
        if(kinds.TryGetValue(id,out var k))return k;k="OUTPUT";
        try{if(CM_Locate_DevNodeW(out var node,@"SWD\MMDEVAPI\"+id,1)==0&&CM_Get_Parent(out var parent,node,0)==0){var b=new StringBuilder(512);if(CM_Get_Device_IDW(parent,b,b.Capacity,0)==0){var p=b.ToString().ToUpperInvariant();
            k=p.Contains("MIRACAST")||p.Contains("WIFIDIRECT")?"CAST TV":p.StartsWith("HDAUDIO")&&(p.Contains("VEN_1002")||p.Contains("VEN_10DE"))?"HDMI":p.StartsWith("BTH")?"BLUETOOTH":"OUTPUT";}}}catch{}
        return kinds[id]=k;
    }
    string defaultId="";readonly Dictionary<string,Endpoint> windowsLevels=new(StringComparer.OrdinalIgnoreCase);
    bool painting,actionBusy,testActive;
    WindowsPanel? windowsPanel;long topologyVersion=-1;bool inventoryBusy,inventoryAgain;
    static readonly Dictionary<string,string> Names=new(StringComparer.OrdinalIgnoreCase);
    public MainWindow(EngineHost engine){
        this.engine=engine;
        var configured=Environment.GetEnvironmentVariable("SPEAKERBLAST_SETTINGS");
        if(string.IsNullOrWhiteSpace(configured)){
            var manifest=Path.Combine(AppContext.BaseDirectory,"build-manifest.json");
            if(File.Exists(manifest)){using var document=JsonDocument.Parse(File.ReadAllText(manifest));if(document.RootElement.TryGetProperty("projectRoot",out var project)&&project.GetString() is string home)configured=Path.Combine(home,"settings",Environment.MachineName+"-desktop-settings.json");}
        }
        if(string.IsNullOrWhiteSpace(configured))for(var d=new DirectoryInfo(AppContext.BaseDirectory);d!=null;d=d.Parent)
            if(Path.Exists(Path.Combine(d.FullName,".git"))&&File.Exists(Path.Combine(d.FullName,"PDR.md"))){configured=Path.Combine(d.FullName,"settings",Environment.MachineName+"-desktop-settings.json");break;}
        settingsPath=configured??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PortableTools","SpeakerBlast","settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        try{if(File.Exists(settingsPath))settings=JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsPath),json)??new();}catch{}
        if(settings.sourceSessionInstanceId.Length>0){settings.playing=false;Save();}
        if(settings.settingsVersion<2){foreach(var id in settings.levels.Keys.Concat(settings.devices.Keys).Distinct().ToList()){settings.levels[id]=1;settings.volumeModes[id]="cap";}settings.settingsVersion=2;Save();}
        // v3: Master owns the group mode; a speaker entry in volumeModes is now an explicit override. The v2 migration wrote
        // "cap" for every speaker, which would pin each one against the group, so those are cleared.
        if(settings.settingsVersion<3){foreach(var k in settings.volumeModes.Where(p=>p.Value=="cap").Select(p=>p.Key).ToList())settings.volumeModes.Remove(k);settings.settingsVersion=3;Save();}
        // v4: green starts each speaker at its full own level; Master still caps the output.
        if(settings.settingsVersion<4){foreach(var id in settings.levels.Keys.Concat(settings.devices.Keys).Distinct().ToList())if(VolumeMode(id)=="cap")settings.levels[id]=1;settings.settingsVersion=4;Save();}
        Title="SpeakerBlast";Width=Math.Min(1050,SystemParameters.WorkArea.Width);Height=Math.Min(680,SystemParameters.WorkArea.Height);MinWidth=420;MinHeight=320;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;Background=Brush("#2b3036");Foreground=Ink;FontFamily=new("Segoe UI");FontSize=12;
        var theme=new ResourceDictionary{Source=new Uri("/SpeakerBlast.Desktop;component/Theme.xaml",UriKind.Relative)};
        Resources.MergedDictionaries.Add(theme);
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=theme.Source});
        SourceInitialized+=(_,_)=>{int dark=1;DwmSetWindowAttribute(new WindowInteropHelper(this).Handle,20,ref dark,sizeof(int));lifecycle=new(this);InitializeTray();};
        var reload=new RoutedCommand();InputBindings.Add(new KeyBinding(reload,Key.R,ModifierKeys.Control));
        CommandBindings.Add(new CommandBinding(reload,async(_,_)=>await Reload(),(_,e)=>e.CanExecute=!actionBusy));
        var root=new Grid();root.RowDefinitions.Add(new(){Height=new GridLength(48)});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        var bar=new Grid{Margin=new Thickness(16,0,16,0)};
        bar.ColumnDefinitions.Add(new(){Width=new GridLength(184)});bar.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        var title=Text("SpeakerBlast",20);title.FontWeight=FontWeights.SemiBold;bar.Children.Add(title);
        status.TextTrimming=TextTrimming.CharacterEllipsis;status.Margin=new Thickness(10,0,0,0);status.Margin=new Thickness(0);status.FontSize=12.5;var pillRow=new StackPanel{Orientation=Orientation.Horizontal};statusDot.Margin=new Thickness(0,0,8,0);statusDot.VerticalAlignment=VerticalAlignment.Center;pillRow.Children.Add(statusDot);pillRow.Children.Add(status);
        var pill=new Border{Child=pillRow,Background=Brush("#353b42"),BorderBrush=Brush("#1f2327"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(14),Padding=new Thickness(12,5,12,5),HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,MaxWidth=420};Grid.SetColumn(pill,1);bar.Children.Add(pill);bar.IsHitTestVisible=false;
        // Mike 2026-10-14: Mixer / App Routing / TTS sit in the top bar where Start/Stop/Recording were (Theme.xaml TabControl header row).
        var tabs=new TabControl{BorderThickness=new Thickness(0)};Grid.SetRowSpan(tabs,2);root.Children.Add(tabs);root.Children.Add(bar);tabs.Padding=new Thickness(200,0,0,0);
        SizeChanged+=(_,_)=>{var narrow=ActualWidth<760;title.Visibility=narrow?Visibility.Collapsed:Visibility.Visible;tabs.Padding=new Thickness(narrow?16:200,0,0,0);pill.MaxWidth=Math.Max(90,ActualWidth-(narrow?16:200)-380);};
        // Layout reference docs/layout.html (Mike approved 2026-10-14): strips keep their Delay dials; the Sync engine is its own panel on the right.
        var mixerPage=new Grid();mixerPage.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});mixerPage.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var mixer=new Grid{Margin=new Thickness(16,12,16,12)};mixerPage.Children.Add(mixer);
        autoSync.Style=(Style)FindResource("OnLed");autoSync.Click+=async(_,_)=>await ToggleAutoSync();syncPanel=new SyncPanel(autoSync,FriendlyName);Grid.SetColumn(syncPanel,1);mixerPage.Children.Add(syncPanel);
        // Mike 2026-10-15: "I should be able to sill see the synch thing it's okay to shink the mixer channels". The panel narrows; the strips scale down (Viewbox).
        mixerPage.SizeChanged+=(_,_)=>syncPanel.Width=mixerPage.ActualWidth<760?200:270;
        // Scaling only when additional endpoints exceed the available width. No scrolling.
        var fit=new Viewbox{Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly,HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,Child=stripRow};mixer.Children.Add(fit);
        mixer.SizeChanged+=(_,_)=>{stripRow.Height=Math.Max(440,mixer.ActualHeight);};
        masterStrip=new Strip(this,"$master");stripRow.Children.Add(masterStrip.Root);
        // PDR L2: no "Other devices" rail; disconnected and unnamed Windows records stay in Windows' Sound panel.
        stripRow.Children.Add(hiddenRail);hiddenRail.Click+=(_,_)=>ShowHiddenMenu();
        tabs.Items.Add(new TabItem{Header="Mixer",Content=mixerPage});
        var devicesPage=new DockPanel{Margin=new Thickness(16,12,16,12)};
        var deviceTools=new WrapPanel{Margin=new Thickness(0,0,0,12)};
        var soundButton=DeviceButton("Windows Sound",new Thickness(0,0,8,0));soundButton.Click+=(_,_)=>OpenSound();deviceTools.Children.Add(soundButton);
        var bluetoothButton=DeviceButton("Bluetooth settings",new Thickness(0,0,8,0));bluetoothButton.Click+=(_,_)=>OpenBluetooth();deviceTools.Children.Add(bluetoothButton);
        var refreshDevices=DeviceButton("Refresh",new Thickness(0));refreshDevices.Click+=async(_,_)=>await RefreshDevicePage();deviceTools.Children.Add(refreshDevices);
        DockPanel.SetDock(deviceTools,Dock.Top);devicesPage.Children.Add(deviceTools);
        devicesPage.Children.Add(new ScrollViewer{Content=deviceRows,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        var devicesTab=new TabItem{Header="Devices",Content=devicesPage};tabs.SelectionChanged+=async(_,e)=>{if(e.Source!=tabs)return;devicesVisible=tabs.SelectedItem==devicesTab;if(devicesVisible)await RefreshDevicePage();};tabs.Items.Add(devicesTab);
        var appsPage=new DockPanel{Margin=new Thickness(16,12,16,12)};
        var appsHead=new StackPanel{Margin=new Thickness(0,0,0,8)};
        appsHead.Children.Add(Text("Apps",20));
        var agent=new Grid{Height=52,Margin=new Thickness(0,0,0,8)};
        agent.ColumnDefinitions.Add(new(){Width=new GridLength(180)});agent.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        var agentText=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        agentText.Children.Add(Text("Agent voice",14));
        var agentNote=Text("Speech output",10);agentNote.Foreground=Muted;agentText.Children.Add(agentNote);
        agent.Children.Add(agentText);agentVoice.VerticalAlignment=VerticalAlignment.Center;Grid.SetColumn(agentVoice,1);agent.Children.Add(agentVoice);
        var agentRow=new Border{Background=Brush("#353b42"),BorderBrush=Brush("#1f2327"),BorderThickness=new Thickness(1),Padding=new Thickness(8,0,8,0),Child=agent};
        DockPanel.SetDock(appsHead,Dock.Top);appsPage.Children.Add(appsHead);
        appsPage.Children.Add(new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=appList});
        tabs.Items.Add(new TabItem{Header="Volume mixer",Content=appsPage});
        agentVoice.SelectionChanged+=(_,_)=>{if(painting||agentVoice.SelectedValue is not string id||id.Length==0||settings.agentVoiceId==id)return;settings.agentVoiceId=id;Save();Paint();};
        var tts=new StackPanel{Margin=new Thickness(24),MaxWidth=660,HorizontalAlignment=HorizontalAlignment.Left};tts.Children.Add(agentRow);
        tts.Children.Add(Text("Speech",20));tts.Children.Add(Text("Speech phrase",12,new Thickness(0,18,0,8)));tts.Children.Add(phrase);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,14,0,14)};
        foreach(var b in new[]{speak,testStop}){b.Margin=new Thickness(0,0,10,0);actions.Children.Add(b);}tts.Children.Add(actions);
        tts.Children.Add(Text("Speech uses Agent voice. Dot Puck can speak while Windows routing continues. Stop routing before Windows speech. Puck messages: up to 200 characters.",12));
        tabs.Items.Add(new TabItem{Header="Speech",Content=tts});Content=root;
        
        speak.Click+=async(_,_)=>await Speak();
        testStop.Click+=async(_,_)=>await Guard(()=>{engine.WindowsStop();ReadTest();Paint();return Task.CompletedTask;});
        meterFrame.Tick+=(_,_)=>{
            lastMeterTick=DateTime.UtcNow;Trace.UiHeartbeat();
            var snapshot=Interlocked.Exchange(ref pendingWindows,null);
            if(snapshot!=null)WindowsChanged(snapshot);
            else PaintMeters();
        };
        routeWatch.Tick+=async(_,_)=>await MaintainRoute();
        Loaded+=(_,_)=>{
            if(windowsPanel!=null)return;
            windowsPanel=new WindowsPanel();windowsPanel.Changed+=snapshot=>{Interlocked.Exchange(ref pendingWindows,snapshot);if(Interlocked.Exchange(ref windowsQueued,1)==0)Dispatcher.BeginInvoke(()=>{windowsQueued=0;var next=Interlocked.Exchange(ref pendingWindows,null);if(next!=null)WindowsChanged(next);});};
            Trace.ExpectUi(IsVisible&&WindowState!=WindowState.Minimized);
            if(IsVisible&&WindowState!=WindowState.Minimized)meterFrame.Start();
            routeWatch.Start();
            StartControlPipe();
            // Engine events replace the /api/live/events stream; each snapshot is handed to this window's Dispatcher.
            engineEvents=engine.Subscribe(route=>Dispatcher.BeginInvoke(()=>RouteEvent(route)),windows=>Dispatcher.BeginInvoke(()=>WindowsEvent(windows)));
        };
        Closing+=(_,e)=>{if(!allowClose){e.Cancel=true;HideToTray();}};
        // Mike 2026-10-14: minimize like any window (taskbar); only Close hides to the tray. Meters pause while minimized.
        StateChanged+=(_,_)=>{Trace.ExpectUi(IsVisible&&WindowState!=WindowState.Minimized);Trace.Write("ui",new(){["action"]="window state changed",["state"]=WindowState.ToString(),["paintAgeMs"]=UiAge(lastUiPaint),["meterAgeMs"]=UiAge(lastMeterTick)});if(WindowState==WindowState.Minimized){meterFrame.Stop();windowsPanel?.SetMetering(false);}else{restoreState=WindowState;windowsPanel?.SetMetering(true);meterFrame.Start();Paint();}};
        Activated+=(_,_)=>windowsPanel?.RefreshSessions();
        Closed+=(_,_)=>{closed=true;Trace.ExpectUi(false);meterFrame.Stop();routeWatch.Stop();engineEvents?.Dispose();windowsPanel?.Dispose();lifecycle?.Dispose();if(tray!=null){tray.Visible=false;tray.Dispose();}trayMenu?.Dispose();trayImage?.Dispose();Trace.Close();};
    }
    void InitializeTray(){
        trayImage=Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)??throw new InvalidOperationException("SpeakerBlast icon is unavailable.");
        Icon=System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(trayImage.Handle,Int32Rect.Empty,System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        var ink=Drawing.Color.FromArgb(0xD8,0xDD,0xE2);var surface=Drawing.Color.FromArgb(0x2B,0x30,0x36);
        trayMenu=new Forms.ContextMenuStrip{Renderer=new DarkTrayRenderer(),BackColor=surface,ForeColor=ink,ShowImageMargin=false,ShowCheckMargin=false};
        trayMenu.Items.Add("Open",null,(_,_)=>Dispatcher.BeginInvoke(()=>RestoreFromTray()));
        trayMenu.Items.Add("Windows Sound",null,(_,_)=>Dispatcher.BeginInvoke(()=>OpenSound()));
        trayMenu.Items.Add("Exit",null,(_,_)=>Dispatcher.BeginInvoke(async()=>await ExitFromTray()));
        foreach(Forms.ToolStripItem item in trayMenu.Items){item.ForeColor=ink;item.BackColor=surface;}
        tray=new Forms.NotifyIcon{Icon=trayImage,Text="SpeakerBlast",ContextMenuStrip=trayMenu,Visible=true};
        tray.MouseClick+=(_,e)=>{
            if(e.Button==Forms.MouseButtons.Left)Dispatcher.BeginInvoke(()=>RestoreFromTray());
            else if(e.Button==Forms.MouseButtons.Middle)Dispatcher.BeginInvoke(async()=>await ExitFromTray());
        };
    }
    internal void HideToTray(){if(allowClose)return;Trace.ExpectUi(false);meterFrame.Stop();windowsPanel?.SetMetering(false);ShowInTaskbar=false;Hide();}
    internal void RestoreFromTray(){ShowInTaskbar=true;Show();if(WindowState==WindowState.Minimized)WindowState=restoreState;Trace.ExpectUi(true);windowsPanel?.SetMetering(true);meterFrame.Start();Paint();Activate();}
    async Task ExitFromTray(){
        if(exiting||actionBusy)return;exiting=true;actionBusy=true;Paint();
        try{
            await StopAudioCleanly();
            settings.playing=false;Save();engine.Dispose();allowClose=true;Close();
        }catch(Exception ex){exiting=false;actionBusy=false;RestoreFromTray();Paint();status.Text="Exit cancelled: "+ex.Message;}
    }
    async Task StopAudioCleanly(bool resetAppOutputs=true){
        Exception? stopError=null;
        try{
        var stopped=engine.LiveStop();var stoppingRoute=stopped.active;
        var deadline=Stopwatch.StartNew();
        while(stopped.active&&deadline.ElapsedMilliseconds<5000){await Task.Delay(100);stopped=engine.LiveState();}
        if(stopped.active||(stoppingRoute&&stopped.job?.state!="stopped"))throw new InvalidOperationException("Clean route shutdown is unconfirmed.");
        Receive(stopped,true);
        if(testActive){
            engine.WindowsStop();deadline.Restart();
            do{await Task.Delay(100);ReadTest();}while(testActive&&deadline.ElapsedMilliseconds<5000);
            if(testActive)throw new InvalidOperationException("Speech is still active.");
        }
        }catch(Exception ex){stopError=ex;}
        try{
            if(resetAppOutputs){
                if(windowsPanel==null)throw new InvalidOperationException("Windows app output cleanup is unavailable.");
                var reset=await windowsPanel.ResetSessionOutputsAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Trace.Write("ui",new(){["action"]="reset app outputs",["count"]=reset});
            }
        }catch(Exception ex){if(stopError!=null)throw new AggregateException("Audio stop and app output cleanup failed.",stopError,ex);throw;}
        if(stopError!=null)throw stopError;
    }
    static TextBlock Text(string value,int size=12,Thickness? margin=null)=>new(){Text=value,FontSize=size,Foreground=Ink,Margin=margin??new Thickness(0),VerticalAlignment=VerticalAlignment.Center};
    async Task Guard(Func<Task> action){try{await action();lastError=null;}catch(Exception ex){lastError="Unconfirmed: "+ex.Message;status.Text=lastError;Trace.Write("error",new(){["message"]=ex.Message});}}
    void OpenSound()=>OpenSystemPanel("control.exe","mmsys.cpl,,0");
    void OpenBluetooth()=>OpenSystemPanel("ms-settings:bluetooth","");
    static Button DeviceButton(string text,Thickness margin)=>new(){Content=text,Width=148,Height=34,Margin=margin};
    void OpenSystemPanel(string file,string arguments){try{Process.Start(new ProcessStartInfo(file,arguments){UseShellExecute=true});}catch(Exception ex){lastError=ex.Message;Paint();}}
    static string DeviceName(WindowsEndpointState device)=>string.IsNullOrWhiteSpace(device.name)?device.id:device.name;
    static string DeviceStatus(WindowsEndpointState device)=>device.deviceState switch{1=>"Active",2=>"Disabled",4=>"Not present",8=>"Unplugged",_=>"Unavailable"};
    async Task RefreshDevicePage(){
        if(refreshingDevices||windowsPanel==null)return;refreshingDevices=true;
        try{var devices=await windowsPanel.ListDevicesAsync();deviceStates=devices;deviceRows.Children.Clear();var unnamedRows=new StackPanel();
            foreach(var device in devices.OrderBy(d=>d.available?0:d.deviceState==2?1:d.deviceState==8?2:3).ThenBy(DeviceName)){
                var id=device.id;var row=new DockPanel{Margin=new Thickness(0,0,0,8),LastChildFill=true};
                var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};DockPanel.SetDock(actions,Dock.Right);row.Children.Add(actions);
                bool disabled=(device.deviceState&2)!=0;
                var enable=DeviceButton(disabled?"Enable":"Disable",new Thickness(8,0,0,0));enable.IsEnabled=!actionBusy&&(disabled||(device.deviceState&9)!=0);
                enable.ToolTip=device.deviceState==4?"Windows reports this audio adapter is not present. Its connection must return before it can be enabled.":"Enable or disable this Windows playback endpoint.";
                AutomationProperties.SetName(enable,(disabled?"Enable ":"Disable ")+DeviceName(device));
                enable.Click+=async(_,_)=>await SetDeviceEnabled(id,disabled);actions.Children.Add(enable);
                if(Kind(id)=="BLUETOOTH"){
                    var connection=DeviceButton(device.available?"Disconnect":"Connect",new Thickness(8,0,0,0));connection.IsEnabled=!actionBusy&&!disabled&&device.error==null;
                    connection.Click+=async(_,_)=>await BluetoothConnection(id,!device.available);actions.Children.Add(connection);
                }
                var primary=DeviceButton(id==defaultId?"Windows default":"Make default",new Thickness(8,0,0,0));primary.IsEnabled=device.available&&id!=defaultId&&!actionBusy;
                primary.Click+=async(_,_)=>await SetWindowsDefault(id);actions.Children.Add(primary);
                var text=new StackPanel{VerticalAlignment=VerticalAlignment.Center};var title=Text(DeviceName(device),14);title.TextWrapping=TextWrapping.Wrap;text.Children.Add(title);
                var detail=Text(DeviceStatus(device)+" · "+Kind(id)+(device.error==null?"":" · "+device.error),11);detail.TextWrapping=TextWrapping.Wrap;text.Children.Add(detail);row.Children.Add(text);
                var item=new Border{Child=row,Padding=new Thickness(12),Background=Brush("#353b42")};
                if(string.IsNullOrWhiteSpace(device.name))unnamedRows.Children.Add(item);else deviceRows.Children.Add(item);
            }
            if(unnamedRows.Children.Count>0)deviceRows.Children.Add(new Expander{Header=$"Windows records without device names ({unnamedRows.Children.Count})",Content=unnamedRows,Margin=new Thickness(0,12,0,0)});
        }catch(Exception ex){lastError=ex.Message;Paint();}finally{refreshingDevices=false;}
    }
    async Task SetDeviceEnabled(string id,bool enabled){
        if(actionBusy||windowsPanel==null)return;actionBusy=true;Paint();
        await Guard(async()=>{
            var before=(await windowsPanel.ListDevicesAsync()).FirstOrDefault(d=>d.id==id)??throw new InvalidOperationException("Windows no longer lists this endpoint.");
            if(before.deviceState==4)throw new InvalidOperationException("Windows reports the audio adapter is not present.");
            object? instance=null;
            try{instance=new PolicyConfigClient();Marshal.ThrowExceptionForHR(((IPolicyConfig)instance).SetEndpointVisibility(id,enabled?1:0));}
            finally{if(instance!=null)Marshal.ReleaseComObject(instance);}
            var clock=Stopwatch.StartNew();bool confirmed=false;
            do{var current=(await windowsPanel.ListDevicesAsync()).FirstOrDefault(d=>d.id==id);if(current!=null&&current.error==null&&(enabled?current.deviceState is 1 or 8:(current.deviceState&2)!=0)){confirmed=true;break;}await Task.Delay(100);}while(clock.ElapsedMilliseconds<3000);
            if(!confirmed)throw new InvalidOperationException("Windows did not confirm the endpoint state change.");
            await RefreshInventory();
        });actionBusy=false;Paint();await RefreshDevicePage();
    }
    async Task BluetoothConnection(string id,bool connect){
        if(actionBusy||Kind(id)!="BLUETOOTH")return;actionBusy=true;Paint();await RefreshDevicePage();
        await Guard(async()=>{if(windowsPanel==null)throw new InvalidOperationException("Windows audio is not ready.");
            status.Text=(connect?"Connecting ":"Disconnecting ")+FriendlyName(id)+"…";
            await windowsPanel.SetBluetoothAsync(id,connect);await RefreshInventory();
        });actionBusy=false;Paint();await RefreshDevicePage();
    }
    async Task SetWindowsDefault(string id,bool communications=false){
        if(actionBusy)return;actionBusy=true;Paint();
        await Guard(async()=>{
            object? instance=null;try{instance=new PolicyConfigClient();var policy=(IPolicyConfig)instance;
                if(communications)Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id,ERole.eCommunications));
                else{Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id,ERole.eConsole));Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id,ERole.eMultimedia));}
            }finally{if(instance!=null)Marshal.ReleaseComObject(instance);}
            if(!communications){var clock=Stopwatch.StartNew();while(defaultId!=id&&clock.ElapsedMilliseconds<5000)await Task.Delay(100);if(defaultId!=id)throw new TimeoutException("Windows default output change was not confirmed.");}
        });actionBusy=false;Paint();await RefreshDevicePage();
    }
    async Task Reload(){
        if(actionBusy||exiting)return;actionBusy=true;exiting=true;Paint();
        try{
            Save();Trace.Write("ui",new(){["action"]="reload"});
            await StopAudioCleanly(false);engine.Dispose();
            var exe=Environment.ProcessPath??throw new InvalidOperationException("Application path is unavailable.");
            var helper=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
            foreach(var argument in new[]{"-NoProfile","-WindowStyle","Hidden","-Command",$"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Start-Process -FilePath '{exe.Replace("'","''")}'"})helper.ArgumentList.Add(argument);
            using var process=Process.Start(helper)??throw new InvalidOperationException("Reload helper could not start.");
            allowClose=true;Application.Current.Shutdown();
        }catch(Exception ex){actionBusy=false;exiting=false;Paint();status.Text="Reload cancelled: "+ex.Message;}
    }
    // Local control channel (Mike 2026-10-16: "can you give yourself way to control the levers?"). Runs the same
    // Change/Solo/Start/Stop/Reload paths as the window; pipe is current-user only. Client: docs/test-maps/sb.ps1.
    void StartControlPipe(){
        _=Task.Run(async()=>{
            while(!closed){
                try{
                    using var pipe=new System.IO.Pipes.NamedPipeServerStream("SpeakerBlast.Control",System.IO.Pipes.PipeDirection.InOut,1,System.IO.Pipes.PipeTransmissionMode.Byte,System.IO.Pipes.PipeOptions.Asynchronous|System.IO.Pipes.PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync();
                    using var reader=new StreamReader(pipe);using var writer=new StreamWriter(pipe){AutoFlush=true};
                    var line=await reader.ReadLineAsync()??"";
                    string reply;
                    try{reply=await await Dispatcher.InvokeAsync(()=>RunControl(line));}catch(Exception ex){reply="error: "+ex.Message;}
                    await writer.WriteLineAsync(reply);
                }catch(Exception ex){Trace.Write("error",new(){["message"]="control pipe: "+ex.Message});await Task.Delay(1000);}
            }
        });
    }
    string? Resolve(string name){
        if(name.Equals("master",StringComparison.OrdinalIgnoreCase))return "$master";
        var ids=strips.Keys.Where(ShowStrip).ToList();
        return ids.FirstOrDefault(i=>string.Equals(i,name,StringComparison.OrdinalIgnoreCase))??ids.FirstOrDefault(i=>FriendlyName(i).Contains(name,StringComparison.OrdinalIgnoreCase));
    }
    async Task<string> RunControl(string line){
        var a=line.Trim().Split(' ',StringSplitOptions.RemoveEmptyEntries);if(a.Length==0)return "error: empty command";
        if(!a[0].Equals("state",StringComparison.OrdinalIgnoreCase))Trace.Write("ui",new(){["action"]="control",["command"]=line.Trim()});
        string Need(int i)=>a.Length>i?a[i]:throw new ArgumentException("missing argument");
        string Id()=>Resolve(Need(1))??throw new ArgumentException("no speaker matches "+a[1]);
        string DeviceId(){var query=Need(1);var ids=KnownEndpoints().ToArray();var exact=ids.FirstOrDefault(id=>string.Equals(id,query,StringComparison.OrdinalIgnoreCase));if(exact!=null)return exact;var matches=ids.Where(id=>id.Contains(query,StringComparison.OrdinalIgnoreCase)||FriendlyName(id).Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();return matches.Length==1?matches[0]:throw new ArgumentException(matches.Length==0?"No known device matches "+query:"More than one device matches "+query+"; use the full endpoint id.");}
        string AppId(){if(actionBusy)throw new InvalidOperationException("Another audio action is in progress.");var key=Encoding.UTF8.GetString(Convert.FromBase64String(Need(1)));if(AppSession(key)==null)throw new ArgumentException("Application ended.");return key;}
        switch(a[0].ToLowerInvariant()){
            case "state":break;
            case "devices":await RefreshDevicePage();break;
            case "enabledevice":case "disabledevice":{if(actionBusy)throw new InvalidOperationException("Another audio action is in progress.");await RefreshDevicePage();await SetDeviceEnabled(DeviceId(),a[0].Equals("enabledevice",StringComparison.OrdinalIgnoreCase));if(lastError!=null)throw new InvalidOperationException(lastError);break;}
            case "rescan":await RefreshInventory();await RefreshDevicePage();await JoinSpeakers();break;
            case "join":{if(actionBusy||membershipBusy)throw new InvalidOperationException("Another audio action is in progress.");var job=route.job;if(!route.active||job==null||ProcessRoute)throw new InvalidOperationException("Start endpoint playback before adding an output.");var id=DeviceId();if(id==job.sourceId)throw new InvalidOperationException("The original capture endpoint cannot receive its own copy.");membershipBusy=true;try{Receive(await engine.LiveAddOutputs(new{requestId=job.requestId,commandId=Guid.NewGuid().ToString(),outputs=new[]{Saved(id)}}),true);}finally{membershipBusy=false;}break;}
            case "connect":case "disconnect":{if(actionBusy)throw new InvalidOperationException("Another audio action is in progress.");var id=DeviceId();if(Kind(id)!="BLUETOOTH")throw new ArgumentException("This device is not Bluetooth.");await BluetoothConnection(id,a[0].Equals("connect",StringComparison.OrdinalIgnoreCase));if(lastError!=null)throw new InvalidOperationException(lastError);break;}
            case "default":{if(actionBusy)throw new InvalidOperationException("Another audio action is in progress.");await SetWindowsDefault(DeviceId());if(lastError!=null)throw new InvalidOperationException(lastError);break;}
            case "volume":await Change(Id(),"volume",Math.Clamp(double.Parse(Need(2),System.Globalization.CultureInfo.InvariantCulture)/100,0,1));break;
            case "on":await Change(Id(),"enabled",true);break;
            case "off":await Change(Id(),"enabled",false);break;
            case "solo":await Solo(Id(),false);break;
            case "allon":if(strips.Count>0)await Solo(strips.Keys.First(),true);break;
            case "mode":{var id=Id();var m=Need(2).ToLowerInvariant();if(m is not ("cap" or "proportional" or "independent" or "follow"))throw new ArgumentException("mode is cap|proportional|independent|follow");
                CheckModeTarget(id);if(id=="$master"&&m=="follow")throw new ArgumentException("Master cannot follow itself.");await SelectMode(id,m);break;}
            case "toggle":{var id=Id();CheckModeTarget(id);await ToggleMode(id);break;}
            case "appvolume":{var key=AppId();var value=double.Parse(Need(2),System.Globalization.CultureInfo.InvariantCulture);if(!double.IsFinite(value)||value<0||value>100)throw new ArgumentException("App volume must be 0-100.");await SetAppLevel(key,value/100,null);ThrowAppError(key);break;}
            case "appmute":{var key=AppId();var value=Need(2);if(value is not ("on" or "off"))throw new ArgumentException("App mute is on|off.");await SetAppLevel(key,null,value=="on");ThrowAppError(key);break;}
            case "appoutput":{var key=AppId();await SetAppOutput(key,Need(2)=="default"?"":Need(2));ThrowAppError(key);break;}
            case "delay":await Change(Id(),"delayMs",int.Parse(Need(2),System.Globalization.CultureInfo.InvariantCulture));break;
            case "latency":await Change(Id(),"latencyMs",int.Parse(Need(2),System.Globalization.CultureInfo.InvariantCulture));break;
            case "play":if(!route.active)await Start();break;
            case "stop":if(route.active){settings.playing=false;Save();await Stop();}break;
            case "sync":{var want=Need(1).Equals("on",StringComparison.OrdinalIgnoreCase);if(settings.autoSync!=want)await ToggleAutoSync();break;}
            case "reload":_=Dispatcher.BeginInvoke(async()=>await Reload());return "reloading";
            default:return "error: commands are state|devices|rescan|join|enabledevice|disabledevice <device>|connect|disconnect|default <device>|volume <spk> <0-100>|on|off|solo <spk>|allon|mode <spk|master> cap|proportional|independent|follow (speakers only)|toggle <spk|master>|appvolume <app> <0-100>|appmute <app> on|off|appoutput <app> <endpoint|default>|delay <spk> <ms>|play|stop|sync on|off|reload";
        }
        return ControlSnapshot();
    }
    string ControlSnapshot(){
        var speakers=strips.Keys.Where(ShowStrip).Select(id=>{var c=Current(id);return new{id,name=FriendlyName(id),isDefault=id==defaultId,hidden=IsHidden(id),own=id==defaultId?(double?)null:Math.Round(OwnLevel(id),3),mode=id==defaultId?null:VolumeMode(id),selectedMode=id==defaultId?null:SelectedMode(id),linkedMode=id==defaultId?null:ToggleLinkedMode(id),windows=windowsLevels.TryGetValue(id,out var l)?Math.Round(l.volume,3):(double?)null,on=c?.enabled,delayMs=c?.delayMs};}).ToList();
        string? phase=null;if(route.job?.sync is JsonElement s&&s.ValueKind==JsonValueKind.Object&&s.TryGetProperty("phase",out var ph))phase=ph.GetString();
        return JsonSerializer.Serialize(new{host=Environment.MachineName,pid=Environment.ProcessId,requestId=route.job?.requestId,captureMode=route.job?.captureMode,membershipVersion=route.job?.membershipVersion,playing=settings.playing,autoSync=settings.autoSync,routeActive=route.active,routeState=route.job?.state,source=route.job?.sourceId,master=Math.Round(MasterVolume(),3),groupMode=GroupMode,masterControl=new{id="$master",selectedMode=GroupMode,linkedMode=ToggleLinkedMode("$master")},phase,sync=route.job?.sync,meter=route.job?.meter,ui=new{meterAgeMs=UiAge(lastMeterTick),paintAgeMs=UiAge(lastUiPaint),routeEventAgeMs=UiAge(lastRouteEvent),windowState=WindowState.ToString()},diagnostics=Trace.Snapshot(),status=status.Text,speakers,devices=deviceStates.Select(d=>new{id=d.id,name=DeviceName(d),kind=Kind(d.id),state=DeviceStatus(d),deviceState=d.deviceState,connected=d.available,disabled=(d.deviceState&2)!=0,canEnable=(d.deviceState&2)!=0,isDefault=d.id==defaultId}).ToArray(),apps=appStrips.Values.Select(s=>s.Describe()).ToArray()});
    }
    static double? UiAge(DateTime at)=>at==default?null:Math.Round((DateTime.UtcNow-at).TotalMilliseconds);
    ControlState Saved(string id){if(!settings.devices.TryGetValue(id,out var c))settings.devices[id]=c=new(){id=id};return c;}
    string? lastWrittenSettings;
    void Save(){try{var payload=JsonSerializer.Serialize(settings,json);if(payload==lastWrittenSettings)return;Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);var temp=settingsPath+".tmp";File.WriteAllText(temp,payload);File.Move(temp,settingsPath,true);lastWrittenSettings=payload;}catch(Exception ex){status.Text="Settings: "+ex.Message;}}
    string FriendlyName(string id){if(id=="$master")return "Master";if(Names.TryGetValue(id,out var n))return n;var raw=inventory.outputs.Concat(inventory.unavailableOutputs).FirstOrDefault(d=>d.id==id)?.name??Saved(id).name;return System.Text.RegularExpressions.Regex.Replace(raw.Length>0?raw:"Output",@"\s*\(\s*\)","").Trim();}
    // Log label only: reads the fixed names and inventory, never settings (Saved would create a settings entry).
    string? LogName(string id){if(Names.TryGetValue(id,out var n))return n;var raw=inventory.outputs.Concat(inventory.unavailableOutputs).FirstOrDefault(d=>string.Equals(d.id,id,StringComparison.OrdinalIgnoreCase))?.name;return string.IsNullOrWhiteSpace(raw)?null:System.Text.RegularExpressions.Regex.Replace(raw,@"\s*\(\s*\)","").Trim();}
    bool Source(string id)=>id==(route.active?route.job?.sourceId:settings.sourceId);
    bool Available(string id)=>id=="$master"?windowsLevels.ContainsKey(defaultId):windowsLevels.ContainsKey(id)||inventory.outputs.Any(d=>d.id==id&&d.routable);
    ControlState? Current(string id){
        var endpointId=id=="$master"?defaultId:id;
        var c=id=="$master"?new ControlState{id=endpointId}:route.active?(Source(id)?route.job?.sourceControl:route.job?.outputs.FirstOrDefault(o=>o.id==id)):Saved(id);
        if(c!=null&&windowsLevels.TryGetValue(endpointId,out var level)){c.volume=id=="$master"?level.volume:Level(id,level.volume);c.endpointVolume=level.volume;c.endpointEnabled=level.enabled;if(id=="$master"||Source(id))c.enabled=level.enabled;}
        return c;
    }
    // Master is Windows' default endpoint volume. Each other fader is its own saved level.
    double MasterVolume()=>windowsLevels.TryGetValue(defaultId,out var l)?l.volume:0;
    double Level(string id,double endpoint)=>id==defaultId?endpoint:OwnLevel(id);
    double OwnLevel(string id){if(!settings.levels.TryGetValue(id,out var v))settings.levels[id]=v=1;return Math.Clamp(v,0,1);}
    // Mike 2026-10-18 "right click toggle the master slider to different functional states"; 10-19 independent volumes via
    // the Master track color. A speaker follows Master's group mode unless it has its own override.
    string GroupMode=>settings.groupMode is "proportional" or "independent"?settings.groupMode:"cap";
    string VolumeMode(string id)=>settings.volumeModes.TryGetValue(id,out var mode)&&mode is "cap" or "proportional" or "independent"?mode:GroupMode;
    readonly Dictionary<string,string> linkedModes=[];
    string SelectedMode(string id)=>id=="$master"?GroupMode:settings.volumeModes.TryGetValue(id,out var mode)?mode:"follow";
    string LinkedMode(string id)=>linkedModes.TryGetValue(id,out var mode)?mode:id=="$master"?"cap":"follow";
    string ToggleLinkedMode(string id)=>SelectedMode(id)=="independent"?LinkedMode(id):SelectedMode(id);
    void CheckModeTarget(string id){if(actionBusy)throw new InvalidOperationException("Another audio action is in progress.");if(id==defaultId)throw new InvalidOperationException("Use Master for the Windows default speaker.");}
    static string ModeTitle(string mode)=>mode switch{"follow"=>"Follow Master","proportional"=>"Proportional","independent"=>"Independent",_=>"Cap"};
    Task SelectMode(string id,string mode)=>SetModes(()=>{
        var previous=SelectedMode(id);if(previous!="independent")linkedModes[id]=previous;
        if(mode!="independent")linkedModes[id]=mode;
        if(id=="$master")settings.groupMode=mode;else if(mode=="follow")settings.volumeModes.Remove(id);else settings.volumeModes[id]=mode;
    },id);
    Task ToggleMode(string id)=>SelectMode(id,SelectedMode(id)=="independent"?LinkedMode(id):"independent");
    static Brush ModeBrush(string mode)=>mode switch{"independent"=>Brush("#e0a23c"),"proportional"=>Brush("#4fa3e0"),_=>Brush("#7ac143")};
    // Green starts at full own level, still capped by Master. Other modes preserve current output.
    void KeepLevel(string id,string next){
        var m=Math.Clamp(MasterVolume(),0,1);var now=windowsLevels.TryGetValue(id,out var l)?l.volume:Effective(id,m);
        settings.levels[id]=next switch{"independent"=>now,"proportional"=>m>0?Math.Clamp(now/m,0,1):OwnLevel(id),_=>1};
    }
    async Task SetModes(Action change,string? pickedId=null){
        var before=strips.Keys.Where(k=>k!="$master"&&k!=defaultId).ToDictionary(k=>k,VolumeMode);
        change();foreach(var (k,mode) in before){var next=VolumeMode(k);if(next!=mode||(k==pickedId&&next=="cap"))KeepLevel(k,next);}
        Save();Trace.Write("ui",new(){["action"]="volume mode",["group"]=GroupMode});await ApplyMaster(MasterVolume(),false);Paint();
    }
    double Effective(string id,double master)=>VolumeMode(id) switch{"independent"=>OwnLevel(id),"proportional"=>OwnLevel(id)*Math.Clamp(master,0,1),_=>Math.Min(OwnLevel(id),Math.Clamp(master,0,1))};
    // Volumes SpeakerBlast itself wrote, so their Windows echoes are not read as outside changes.
    readonly Dictionary<string,(double v,DateTime at)> ownWrites=[];
    bool Own(string id,double v)=>ownWrites.TryGetValue(id,out var w)&&DateTime.UtcNow-w.at<TimeSpan.FromSeconds(2)&&Math.Abs(w.v-v)<0.01;
    async Task<Endpoint> Write(string id,double v){v=Math.Clamp(v,0,1);ownWrites[id]=(v,DateTime.UtcNow);var started=DateTime.UtcNow;var confirmed=await windowsPanel!.SetAsync(id,v,null);ownWrites[id]=(confirmed.volume,DateTime.UtcNow);
        Trace.Write("write",new(){["speaker"]=Trace.Name(id),["target"]=Math.Round(v,3),["confirmed"]=Math.Round(confirmed.volume,3),["ms"]=(int)(DateTime.UtcNow-started).TotalMilliseconds});var level=new Endpoint{volume=confirmed.volume,enabled=confirmed.enabled};windowsLevels[id]=level;return level;}
    bool masterBusy,masterWriteDefault;double masterTarget=-1;bool loaded;
    DateTime? volumeRetryAt;
    // One pass at a time; the latest master position wins.
    async Task ApplyMaster(double next,bool writeDefault){
        Trace.Write("master",new(){["target"]=Math.Round(next,3),["from"]=writeDefault?"fader":"windows",["queued"]=masterBusy});
        masterTarget=Math.Clamp(next,0,1);masterWriteDefault=writeDefault;if(masterBusy)return;masterBusy=true;
        try{await Guard(async()=>{if(windowsPanel==null)throw new Exception("Windows audio is not ready.");
            while(masterTarget>=0){var v=masterTarget;var writeMaster=masterWriteDefault;var masterId=defaultId;masterTarget=-1;
                if(writeMaster&&defaultId.Length>0&&(!windowsLevels.TryGetValue(defaultId,out var master)||Math.Abs(master.volume-v)>=0.005)){
                    try{await Write(defaultId,v);}catch{volumeRetryAt=DateTime.UtcNow.AddSeconds(2);throw;}
                }
                foreach(var sid in strips.Keys.Where(k=>k!=defaultId&&ShowStrip(k)&&Available(k)).ToList()){
                    // A default switch can arrive during an awaited write. Re-plan before touching another endpoint.
                    if(defaultId!=masterId){masterTarget=MasterVolume();masterWriteDefault=false;break;}
                    if(masterTarget>=0)break;
                    var target=Effective(sid,v);
                    if(!windowsLevels.TryGetValue(sid,out var level)||Math.Abs(level.volume-target)>=0.005){
                        try{await Write(sid,target);}catch(Exception ex){volumeRetryAt=DateTime.UtcNow.AddSeconds(2);Trace.Write("error",new(){["speaker"]=Trace.Name(sid),["operation"]="volume follow",["message"]=ex.Message});}
                    }
                }}
            Save();Paint();});}
        finally{masterBusy=false;}
    }
    bool IsHidden(string id)=>id!="$master"&&(settings.hiddenDevices.Contains(id)||Saved(id).hidden);
    static bool GuidOnlyName(string name){
        var text=name.Trim();
        return text.Length==0||System.Text.RegularExpressions.Regex.IsMatch(text,@"^(\{0\.0\.0\.00000000\}\.)?\{?[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}?$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
    string RawName(string id){
        if(Names.TryGetValue(id,out var mapped))return mapped;
        var device=inventory.outputs.Concat(inventory.unavailableOutputs).FirstOrDefault(d=>string.Equals(d.id,id,StringComparison.OrdinalIgnoreCase));
        var raw=device!=null&&device.name.Length>0?device.name:settings.devices.TryGetValue(id,out var saved)?saved.name:"";
        return System.Text.RegularExpressions.Regex.Replace(raw??"",@"\s*\(\s*\)","").Trim();
    }
    bool PresentAndActive(string id)=>inventory.outputs.Any(d=>string.Equals(d.id,id,StringComparison.OrdinalIgnoreCase));
    bool RealFriendlyName(string id){var shown=RawName(id);return shown.Length>0&&!string.Equals(shown,id,StringComparison.OrdinalIgnoreCase)&&!GuidOnlyName(shown);}
    // Mike 2026-10-14: a strip needs a present, active endpoint with a real friendly name. Master is separate.
    bool ShowStrip(string id)=>PresentAndActive(id)&&RealFriendlyName(id);
    IEnumerable<string> KnownEndpoints()=>inventory.outputs.Select(d=>d.id).Concat(inventory.unavailableOutputs.Select(d=>d.id)).Concat(windowsLevels.Keys).Concat(settings.devices.Keys).Concat(route.job?.outputs.Select(o=>o.id)??[]).Where(id=>id.Length>0).Distinct(StringComparer.OrdinalIgnoreCase);
    internal void HideDevice(string id){
        if(id=="$master"||Source(id))return;
        if(!settings.hiddenDevices.Contains(id))settings.hiddenDevices.Add(id);
        Saved(id).hidden=true;Save();Paint();
    }
    internal void UnhideDevice(string id){
        settings.hiddenDevices.Remove(id);
        Saved(id).hidden=false;Save();Paint();
    }
    void ShowHiddenMenu(){
        var menu=new ContextMenu();
        var hiddenList=strips.Keys.Where(id=>ShowStrip(id)&&IsHidden(id)).ToList();
        if(hiddenList.Count==0)return;
        foreach(var id in hiddenList){
            var item=new MenuItem{Header="Unhide "+FriendlyName(id)};
            var targetId=id;
            item.Click+=(_,_)=>UnhideDevice(targetId);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var unhideAll=new MenuItem{Header="Unhide All"};
        unhideAll.Click+=(_,_)=>{foreach(var id in hiddenList)UnhideDevice(id);};
        menu.Items.Add(unhideAll);
        menu.PlacementTarget=hiddenRail;menu.IsOpen=true;
    }
    void EnsureStrips(){
        var ids=KnownEndpoints().Where(ShowStrip).ToList();
        int Order(string id)=>Source(id)?0:id.Contains("464498ca",StringComparison.OrdinalIgnoreCase)?1:id.Contains("7d9bf5b6",StringComparison.OrdinalIgnoreCase)?2:id.Contains("b9cc06f6",StringComparison.OrdinalIgnoreCase)?3:4;
        foreach(var id in ids.OrderBy(Order))if(!strips.ContainsKey(id)){
            var strip=new Strip(this,id);strips[id]=strip;
            int insertIndex=Math.Max(0,stripRow.Children.IndexOf(hiddenRail));
            stripRow.Children.Insert(insertIndex,strip.Root);
        }
    }
    void Receive(Route next,bool save=false){
        route=next;
        // External restoration revokes handoff consent; it is not a capture failure.
        if(ProcessRoute&&next.job?.error?.Contains("Original application audio was unmuted outside this route. Routing stopped to preserve that change.",StringComparison.Ordinal)==true){
            processPlaying=false;settings.playing=false;recoverAt=null;
        }
        if(next.active){
            recoverAt=null;
            if(next.job?.controlsReady==true){
                if(recoveryAttempts>0)Trace.Write("ui",new(){["action"]="recovered"});
                recoveryAttempts=0;lastRecoveryError=null;
            }
        }
        else if(next.job?.state is "error" or "unknown")QueueRecovery();
        if(next.active&&next.job!=null){var j=next.job;settings.sourceId=j.sourceId;settings.sourceSessionInstanceId=j.sourceSessionInstanceId;
            // Source controls describe Windows, not the speaker's saved copy delay/on-off.
            if(j.sourceControl!=null){var saved=Saved(j.sourceId);saved.name=FriendlyName(j.sourceId);saved.selected=true;saved.latencyMs=j.sourceControl.latencyMs;}
            foreach(var c in j.outputs){c.name=FriendlyName(c.id);c.selected=true;settings.devices[c.id]=c;}
        }
        EnsureStrips();if(save)Save();Paint();
    }
    readonly Dictionary<string,DateTime> availableSince=[];
    // Windows resets a reconnected speaker's volume once, shortly after it joins. Only the first change inside this window is
    // treated as that reset (see WindowsChanged); later changes, e.g. speaker-button presses, are learned as the user's level.
    bool RecentlyAvailable(string id)=>availableSince.TryGetValue(id,out var at)&&DateTime.UtcNow-at<TimeSpan.FromSeconds(10);
    void WindowsChanged(WindowsPanelSnapshot snapshot){
        if(exiting)return;
        bool firstLoad=!loaded;
        var joined=snapshot.endpoints.Where(e=>e.available&&!windowsLevels.ContainsKey(e.id)).Select(e=>e.id).ToHashSet();
        foreach(var endpoint in snapshot.endpoints)if(endpoint.available&&!windowsLevels.ContainsKey(endpoint.id))availableSince[endpoint.id]=loaded?DateTime.UtcNow:DateTime.MinValue;
        bool defaultChanged=loaded&&defaultId!=snapshot.defaultId;
        bool controlsChanged=defaultId!=snapshot.defaultId||topologyVersion!=snapshot.topologyVersion||sessionVersion!=snapshot.sessionVersion||windowsLevels.Count!=snapshot.endpoints.Count(e=>e.available);
        appSessions.Clear();foreach(var session in snapshot.sessions)appSessions[session.key]=session;
        if(sessionVersion!=snapshot.sessionVersion){sessionVersion=snapshot.sessionVersion;EnsureAppStrips();}
        foreach(var endpoint in snapshot.endpoints)if(endpoint.available&&(!windowsLevels.TryGetValue(endpoint.id,out var old)||old.volume!=endpoint.volume||old.enabled!=endpoint.enabled))controlsChanged=true;
        // Reconnect volume resets never replace the speaker's own saved level.
        var newDefault=snapshot.defaultId;var live=snapshot.endpoints.Where(e=>e.available).ToDictionary(e=>e.id,e=>e.volume);
        var liveMaster=live.TryGetValue(newDefault,out var lm)?lm:0;double? masterMoved=null;
        var ownVolumes=snapshot.endpoints.Where(e=>e.volumeOwn).Select(e=>e.id).ToHashSet();
        // Do not discard a real primary change just because a previous fan-out is still awaiting an endpoint.
        if(loaded&&!defaultChanged&&windowsLevels.TryGetValue(newDefault,out var previousMaster)&&Math.Abs(previousMaster.volume-liveMaster)>=0.0005&&!ownVolumes.Contains(newDefault))masterMoved=liveMaster;
        foreach(var endpoint in snapshot.endpoints){if(LogName(endpoint.id) is string label)Trace.SetName(endpoint.id,label);
            if(!endpoint.available||!windowsLevels.TryGetValue(endpoint.id,out var was)||(Math.Abs(was.volume-endpoint.volume)<0.0005&&was.enabled==endpoint.enabled))continue;
            var why=!loaded?"initial":newDefault!=defaultId?"default changed":endpoint.volumeOwn?"own echo":RecentlyAvailable(endpoint.id)?"reconnect reset":endpoint.id==newDefault?(masterBusy?"master queued":"master moved"):masterBusy?"deferred, master busy":"own level changed";
            Trace.Write("windows",new(){["speaker"]=Trace.Name(endpoint.id),["from"]=Math.Round(was.volume,3),["to"]=Math.Round(endpoint.volume,3),["on"]=endpoint.enabled,["default"]=endpoint.id==newDefault,["read"]=why});}
        if(newDefault!=defaultId)Trace.Write("default",new(){["from"]=Trace.Name(defaultId),["to"]=Trace.Name(newDefault)});
        bool rewrite=firstLoad||joined.Count>0,saveLevels=false;
        // A speaker seen for the first time keeps the level Windows has for it; it is not raised to the 100% default.
        // The primary is included. In Independent its own level is what it played; under cap/proportional its relation to
        // Master is 100% (it is Master), so it is not attenuated twice when it later becomes a copy.
        foreach(var (id,v) in live)if(!settings.levels.ContainsKey(id)){var m=VolumeMode(id);settings.levels[id]=m=="independent"?v:id!=newDefault&&m=="proportional"&&liveMaster>0?Math.Clamp(v/liveMaster,0,1):1;saveLevels=true;}
        if(!loaded){foreach(var id in live.Keys)OwnLevel(id);loaded=live.Count>0;}
        else if(!masterBusy&&!defaultChanged){
            foreach(var (id,v) in live){
                if(id==newDefault)continue;
                if(id!=newDefault&&RecentlyAvailable(id)){if(Math.Abs(v-Effective(id,liveMaster))>=0.01){rewrite=true;if(windowsLevels.TryGetValue(id,out var prev)&&Math.Abs(prev.volume-v)>=0.0005)availableSince[id]=DateTime.MinValue;}continue;}
                if(!windowsLevels.ContainsKey(id)||ownVolumes.Contains(id)||Own(id,v)||(windowsLevels.TryGetValue(id,out var o)&&Math.Abs(o.volume-v)<0.0005))continue;
                var mode=VolumeMode(id);if(mode=="proportional"&&liveMaster<=0)continue;
                settings.levels[id]=Math.Clamp(mode=="proportional"?v/liveMaster:v,0,1);saveLevels=true;rewrite=true;
            }
        }
        defaultId=snapshot.defaultId;windowsLevels.Clear();peaks.Clear();
        foreach(var endpoint in snapshot.endpoints){if(!endpoint.available)continue;windowsLevels[endpoint.id]=new(){volume=endpoint.volume,enabled=endpoint.enabled};peaks[endpoint.id]=endpoint.peak;}
        if(!route.active&&!ProcessRoute&&defaultId.Length>0){settings.sourceId=defaultId;settings.sourceSessionInstanceId="";}
        if(route.active&&route.job!=null&&windowsLevels.TryGetValue(route.job.sourceId,out var src)&&src.enabled!=sourceOn){sourceOn=src.enabled;_=FollowSourceMute(sourceOn);}
        if(defaultChanged)_=ApplyMaster(MasterVolume(),false);
        else if(masterMoved is double mv)_=ApplyMaster(mv,false);
        else if(rewrite&&loaded&&topologyVersion==snapshot.topologyVersion)_=ApplyMaster(MasterVolume(),false);
        if(saveLevels)Save();
        if(topologyVersion!=snapshot.topologyVersion){topologyVersion=snapshot.topologyVersion;_ = RefreshInventory();if(devicesVisible)_ = RefreshDevicePage();}
        if(controlsChanged)Paint();else PaintMeters();
        if(snapshot.error!=null)status.Text="Windows audio: "+snapshot.error;
    }
    async Task RestartRoute(string source,string reason){
        if(actionBusy||exiting||!route.active||route.job==null)return;
        actionBusy=true;stopping=true;recoverAt=null;lastRestart=DateTime.UtcNow;Paint();
        Trace.Write("ui",new(){["action"]="restart",["reason"]=reason});
        try{await Guard(async()=>{
            var stopped=engine.LiveStop();var deadline=Stopwatch.StartNew();
            while(stopped.active&&deadline.ElapsedMilliseconds<5000){await Task.Delay(100);stopped=engine.LiveState();}
            if(stopped.active||stopped.job?.state!="stopped")throw new InvalidOperationException("Clean route shutdown is unconfirmed; source change cancelled.");
            Receive(stopped);await RefreshInventory();if(ProcessRoute)await StartProcessRoute();else await StartRoute(reason=="Windows default changed"?defaultId:source);
        });}finally{stopping=false;actionBusy=false;if(!route.active)QueueRecovery();Paint();}
    }
    void QueueRecovery(){
        if(WantsRoute&&!route.active&&!stopping&&!exiting&&!closed)recoverAt??=DateTime.UtcNow.AddSeconds(RecoveryDelay);
    }
    async Task MaintainRoute(){
        if(actionBusy||exiting||closed||stopping)return;
        if(!masterBusy&&volumeRetryAt is DateTime retry&&DateTime.UtcNow>=retry){volumeRetryAt=null;await ApplyMaster(MasterVolume(),false);}
        if(route.active){
            if(!ProcessRoute&&route.job!=null&&defaultId.Length>0&&route.job.sourceId!=defaultId&&DateTime.UtcNow-lastRestart>=TimeSpan.FromSeconds(1)){
                await RestartRoute(defaultId,"Windows default changed");return;
            }
            if(await RecoverSourceClock())return;
            await JoinSpeakers();return;
        }
        if(!WantsRoute){recoverAt=null;return;}
        if(recoverAt is not DateTime due||DateTime.UtcNow<due)return;
        actionBusy=true;recoveryAttempts=Math.Min(3,recoveryAttempts+1);Paint();
        var error=route.job?.error??lastError??route.job?.state??"unknown";
        if(error!=lastRecoveryError){Trace.Write("ui",new(){["action"]="recover",["error"]=error});lastRecoveryError=error;}
        try{await Guard(async()=>{await RefreshInventory();if(ProcessRoute)await StartProcessRoute();else await StartRoute(defaultId);});}
        finally{actionBusy=false;if(route.active)recoverAt=null;else recoverAt=DateTime.UtcNow.AddSeconds(RecoveryDelay);Paint();}
    }
    async Task<bool> RecoverSourceClock(){
        var job=route.job;var now=DateTime.UtcNow;
        if(job==null||!settings.autoSync){sourceClockStalledAt=null;syncHealthyAt=null;return false;}
        if(syncWatchRoute!=job.requestId){syncWatchRoute=job.requestId;sourceClockStalledAt=null;syncHealthyAt=null;}
        if(job.sync is not JsonElement sync||!sync.TryGetProperty("phase",out var phase))return false;
        if(phase.GetString()!="waiting for source clock"){
            sourceClockStalledAt=null;
            if(sync.TryGetProperty("referenceLagMs",out var reference)&&reference.ValueKind==JsonValueKind.Number){
                syncHealthyAt??=now;if(now-syncHealthyAt.Value>=TimeSpan.FromSeconds(60))syncRecoveryAttempts=0;
            }else syncHealthyAt=null;
            return false;
        }
        syncHealthyAt=null;
        // Quiet loopback can legitimately have no packets. Retry only while capture is delivering packets
        // but their source clock remains unusable; never infer failure from silence alone.
        if(job.meter is not JsonElement meter||!meter.TryGetProperty("captureIdleMs",out var idle)||!idle.TryGetDouble(out var idleMs)||idleMs>=500){sourceClockStalledAt=null;return false;}
        sourceClockStalledAt??=now;
        if(now-sourceClockStalledAt.Value<TimeSpan.FromSeconds(15)||now<syncRetryAfter)return false;
        syncRecoveryAttempts++;
        syncRetryAfter=now.AddSeconds(syncRecoveryAttempts>=3?300:30);
        sourceClockStalledAt=null;
        Trace.Write("syncRecovery",new(){["route"]=job.requestId,["reason"]="capture active but source clock unavailable",["attempt"]=syncRecoveryAttempts,["captureIdleMs"]=idleMs,["retryAfter"]=syncRetryAfter.ToString("o")});
        await RestartRoute(job.sourceId,"source clock unavailable during active capture");return true;
    }
    bool membershipBusy;DateTime lastJoinAttempt;
    async Task JoinSpeakers(){
        // Inventory refreshes and UI ticks both call this; a refused join must not retry on every one.
        if(membershipBusy||actionBusy||exiting||ProcessRoute||!route.active||route.job==null)return;
        if(DateTime.UtcNow-lastRestart<TimeSpan.FromSeconds(3)||DateTime.UtcNow-lastJoinAttempt<TimeSpan.FromSeconds(3))return;
        var job=route.job;
        var additions=inventory.outputs.Where(d=>d.routable&&d.id!=job.sourceId&&!job.outputs.Any(o=>o.id==d.id)).Select(d=>{var c=Saved(d.id);c.selected=true;c.fixedDelayOnly=Kind(d.id)=="CAST TV";return c;}).ToArray();
        if(additions.Length==0)return;membershipBusy=true;lastJoinAttempt=DateTime.UtcNow;
        try{await Guard(async()=>{
            var next=await engine.LiveAddOutputs(new{requestId=job.requestId,commandId=Guid.NewGuid().ToString(),outputs=additions});
            if(route.active&&route.job?.requestId==job.requestId)Receive(next,true);
        });}finally{membershipBusy=false;}
    }
    async Task RefreshInventory(){
        if(inventoryBusy){inventoryAgain=true;return;}inventoryBusy=true;
        try{do{inventoryAgain=false;await Guard(async()=>{inventory=await engine.WindowsInventory();settings.host=inventory.host;foreach(var device in inventory.outputs)Saved(device.id).name=device.name;EnsureStrips();await ApplyMaster(MasterVolume(),false);foreach(var strip in appStrips.Values)strip.RefreshOutputs();Paint();});}while(inventoryAgain&&IsLoaded);}
        finally{inventoryBusy=false;}
        await JoinSpeakers();
    }
    void RouteEvent(System.Text.Json.Nodes.JsonObject data){
        if(closed)return;
        lastRouteEvent=DateTime.UtcNow;
        try{Receive(data.Deserialize<Route>(json)??new());}catch(Exception ex){status.Text="Engine event: "+ex.Message;}
    }
    void WindowsEvent(System.Text.Json.Nodes.JsonObject data){
        if(closed)return;
        testActive=data["job"] is System.Text.Json.Nodes.JsonObject job&&job["state"]?.GetValue<string>() is not ("rendered" or "stopped" or "error" or "unknown");Paint();
    }
    void Paint(){
        if(!IsVisible)return;
        lastUiPaint=DateTime.UtcNow;
        var src=strips.Keys.FirstOrDefault(Source);if(src!=null&&stripRow.Children.IndexOf(strips[src].Root)!=1){stripRow.Children.Remove(strips[src].Root);stripRow.Children.Insert(1,strips[src].Root);}
        painting=true;try{
            masterStrip.Paint();foreach(var s in strips.Values)s.Paint();foreach(var strip in appStrips.Values)strip.Paint();PaintAgentVoice();
            int hiddenCount=0;
            foreach(var kv in strips){
                if(!ShowStrip(kv.Key)){kv.Value.Root.Visibility=Visibility.Collapsed;continue;}
                bool hide=IsHidden(kv.Key);
                kv.Value.Root.Visibility=hide?Visibility.Collapsed:Visibility.Visible;
                if(hide)hiddenCount++;
            }
            if(hiddenCount>0){hiddenRail.Visibility=Visibility.Visible;hiddenRail.Content=$"Hidden ({hiddenCount})";}
            else hiddenRail.Visibility=Visibility.Collapsed;
            speak.IsEnabled=!actionBusy&&(!route.active&&!testActive);testStop.IsEnabled=testActive&&!actionBusy;
            var missing=strips.Keys.Where(id=>ShowStrip(id)&&!IsHidden(id)&&!Source(id)&&!Available(id)).Select(FriendlyName).FirstOrDefault();
            var playing=route.active&&route.job!=null?route.job.outputs.Count(o=>o.available&&o.enabled):0;
            status.Text=(ProcessRoute?route.job?.error:null)??lastError??route.job?.error??(missing!=null?$"{missing} disconnected · rejoins automatically":route.active?$"Playing to {playing} speaker{(playing==1?"":"s")}":testActive?"Speaking":"Not playing");
            statusDot.Fill=route.job?.error!=null?Brush("#e05a4f"):missing!=null?Brush("#e0b83c"):route.active||testActive?Green:Brush("#777777");
            autoSync.Background=settings.autoSync?Green:Brush("#555555");autoSync.IsEnabled=!actionBusy;syncPanel.Paint(route.active,route.job?.sync,settings.autoSync,id=>strips.ContainsKey(id)&&ShowStrip(id)&&Available(id)&&route.job?.outputs.Any(o=>o.id==id&&o.enabled&&o.available)==true);
        }finally{painting=false;}
        Resume();
    }
    async Task Change(string id,string field,object value){
        Trace.Write("ui",new(){["speaker"]=Trace.Name(id),["field"]=field,["value"]=System.Text.Json.Nodes.JsonValue.Create(value.ToString())});
        // Mike 2026-10-15: "the master knob ... it's only linked to one speaker". Master scales every present speaker together.
        if((id=="$master"||id==defaultId)&&field=="volume"){await ApplyMaster(Convert.ToDouble(value),true);return;}
        if(field=="volume"||id=="$master"||field=="enabled"&&Source(id)){
            var endpointId=id=="$master"?defaultId:id;
            await Guard(async()=>{if(windowsPanel==null)throw new Exception("Windows audio is not ready.");if(field=="volume"){settings.levels[id]=Math.Clamp(Convert.ToDouble(value),0,1);Save();await Write(endpointId,Effective(id,MasterVolume()));Paint();return;}var confirmed=await windowsPanel.SetAsync(endpointId,null,field=="enabled"?(bool)value:null);windowsLevels[endpointId]=new(){volume=confirmed.volume,enabled=confirmed.enabled};Paint();});return;
        }
        if(!route.active){var c=Saved(id);switch(field){case "enabled":c.enabled=(bool)value;c.selected=true;break;case "volume":c.volume=Convert.ToDouble(value);break;case "delayMs":c.delayMs=Convert.ToInt32(value);break;case "latencyMs":c.latencyMs=Convert.ToInt32(value);break;}Save();Paint();return;}
        await Guard(async()=>{var j=route.job!;var command=new Dictionary<string,object>{{"id",id},{field,value},{"requestId",j.requestId},{"commandId",Guid.NewGuid().ToString()}};
            Receive(await (field=="delayMs"?engine.LiveDelay(command):field=="latencyMs"?engine.LiveLatency(command):engine.LiveControl(command)),true);});
        if(!soloing&&field=="enabled"&&!(bool)value&&route.active&&route.job!=null&&!route.job.outputs.Any(o=>o.enabled&&o.available)){settings.playing=false;Save();await Stop();}
    }
    async Task Start(){
        if(actionBusy||route.active||testActive)return;actionBusy=true;Paint();Trace.Write("ui",new(){["action"]="start"});
        await Guard(()=>StartRoute(defaultId));actionBusy=false;Paint();
    }
    async Task StartProcessRoute(){
        var identity=processIdentity??throw new InvalidOperationException("Original application identity is unavailable; select the application explicitly.");
        if(!processPlaying||identity.Endpoint.Length==0||identity.Session.Length==0||identity.Pid==0||identity.StartedAt.Length==0)
            throw new InvalidOperationException("Original application handoff is unavailable; select the application explicitly.");
        // Native ProcessSource validates this exact session and process lifetime, including PID reuse.
        // Retain only selected outputs; unrelated arrivals never reset healthy process-route peers.
        var targets=identity.Outputs.Select(id=>Saved(id)).ToArray();
        Receive(await engine.LiveStart(new{host=inventory.host,requestId=Guid.NewGuid().ToString(),sourceId=identity.Endpoint,sourceSessionInstanceId=identity.Session,sourceProcessId=identity.Pid,sourceProcessStartedAt=identity.StartedAt,replaceOriginal=true,outputs=targets,syncEnabled=settings.autoSync}),true);
    }
    async Task StartRoute(string id){
            if(id.Length==0)throw new Exception("Windows default output is unavailable.");
            processPlaying=false;processIdentity=null;settings.sourceId=id;settings.sourceSessionInstanceId="";
            var targets=inventory.outputs.Where(d=>d.routable&&d.id!=id).Select(d=>{var c=Saved(d.id);c.selected=true;c.fixedDelayOnly=Kind(d.id)=="CAST TV";return c;}).Concat(settings.devices.Values.Where(c=>c.selected&&c.id!=id&&!inventory.outputs.Any(d=>d.id==c.id))).ToList();
            Receive(await engine.LiveStart(new{host=inventory.host,requestId=Guid.NewGuid().ToString(),sourceId=id,sourceLatencyMs=Saved(id).latencyMs,outputs=targets,syncEnabled=settings.autoSync}),true);
            // A failed restart/recovery must retain the owner's intent to keep playing.
            settings.playing=route.active||settings.playing;Save();
    }
    async Task ToggleAutoSync(){if(painting)return;var want=!settings.autoSync;if(route.active&&route.job!=null){try{Receive(await engine.LiveSync(new{enabled=want,requestId=route.job.requestId,commandId=Guid.NewGuid().ToString("N")}),true);}catch(Exception ex){status.Text="Sync: "+ex.Message;Paint();return;}}settings.autoSync=want;Save();Paint();}
    async Task FollowSourceMute(bool on){if(windowsPanel==null||route.job==null)return;foreach(var o in route.job.outputs.Where(o=>o.available).ToList()){try{var confirmed=await windowsPanel.SetAsync(o.id,null,on);windowsLevels[o.id]=new(){volume=confirmed.volume,enabled=confirmed.enabled};}catch(Exception ex){lastError="Mute follow: "+ex.Message;}}Paint();}
    // Mike 2026-10-15: "it should start thing". If it was playing when the app closed or restarted, it plays again on open with each speaker's own on/off (W5).
    bool resumeTried;
    void Resume(){if(resumeTried||actionBusy||ProcessRoute||settings.sourceSessionInstanceId.Length>0||!loaded||defaultId.Length==0||!inventory.outputs.Any(d=>d.routable))return;resumeTried=true;if(settings.playing&&!route.active)_=Start();}
    // FL right-click: solo this speaker (others off); right-click it again restores; Ctrl+right-click turns every speaker on.
    string? soloId;Dictionary<string,bool>? beforeSolo;bool soloing;
    async Task Solo(string id,bool all){
        var ids=strips.Keys.Where(k=>k!="$master"&&ShowStrip(k)&&Available(k)).ToList();
        Dictionary<string,bool> want;
        if(all){want=ids.ToDictionary(k=>k,_=>true);soloId=null;beforeSolo=null;}
        else if(soloId==id&&beforeSolo!=null){want=beforeSolo;soloId=null;beforeSolo=null;}
        else{beforeSolo??=ids.ToDictionary(k=>k,k=>Current(k)?.enabled==true);soloId=id;
            // The main speaker is the capture point and its copies follow its mute, so soloing another speaker leaves the main speaker on.
            want=ids.ToDictionary(k=>k,k=>k==id||k==defaultId&&id!=defaultId);}
        soloing=true;try{foreach(var (k,on) in want)if(ids.Contains(k)&&Current(k)?.enabled!=on)await Change(k,"enabled",on);}finally{soloing=false;}Paint();
    }
    async Task Stop(){if(actionBusy)return;actionBusy=true;processPlaying=false;settings.playing=false;recoverAt=null;Save();Paint();Trace.Write("ui",new(){["action"]="stop"});try{await Guard(()=>StopAudioCleanly());}finally{actionBusy=false;Paint();}}
    async Task Speak(){await Guard(async()=>{
        var id=settings.agentVoiceId.Length>0?settings.agentVoiceId:defaultId;if(id.Length==0||!inventory.outputs.Any(d=>d.routable&&string.Equals(d.id,id,StringComparison.OrdinalIgnoreCase)))throw new Exception("Choose a Windows speaker for Agent voice.");List<ControlState> chosen=[Saved(id)];
        var shift=Math.Max(0,-chosen.Select(c=>c.delayMs).DefaultIfEmpty(0).Min());
        await engine.WindowsPlay(new{host=inventory.host,requestId=Guid.NewGuid().ToString(),kind="tts",text=phrase.Text,outputs=chosen.Select(c=>new{id=c.id,delayMs=c.delayMs+shift})});testActive=true;Paint();});}
    void PaintAgentVoice(){
        if(agentVoice.IsDropDownOpen)return;
        var choices=inventory.outputs.Where(d=>d.routable).Select(d=>new Device{id=d.id,name=FriendlyName(d.id)}).ToList();

        if(settings.agentVoiceId.Length>0&&!choices.Any(d=>string.Equals(d.id,settings.agentVoiceId,StringComparison.OrdinalIgnoreCase)))choices.Add(new(){id=settings.agentVoiceId,name=FriendlyName(settings.agentVoiceId)+" (disconnected)"});
        var same=agentVoice.Items.OfType<Device>().Select(d=>d.id).SequenceEqual(choices.Select(d=>d.id),StringComparer.OrdinalIgnoreCase);
        if(!same)agentVoice.ItemsSource=choices;
        var id=settings.agentVoiceId.Length>0?settings.agentVoiceId:defaultId;
        if(!string.Equals(agentVoice.SelectedValue as string,id,StringComparison.OrdinalIgnoreCase))agentVoice.SelectedValue=id;
    }
    void ReadTest(){var result=engine.WindowsState();testActive=result.TryGetProperty("job",out var job)&&job.ValueKind==JsonValueKind.Object&&job.GetProperty("state").GetString() is not ("rendered" or "stopped" or "error" or "unknown");}

    void PaintMeters(){
        if(!IsVisible)return;
        masterStrip.PaintMeter();foreach(var strip in strips.Values)strip.PaintMeter();foreach(var strip in appStrips.Values)strip.PaintMeter();
    }
    void EnsureAppStrips(){
        var groups=appSessions.Values.Where(s=>s.state!=2&&!RoutingHelper(s)).Select(AppGroupKey).Distinct().ToHashSet();
        foreach(var key in appStrips.Keys.Where(key=>!groups.Contains(key)).ToArray()){
            appStrips[key].Dispose();appList.Children.Remove(appStrips[key].Root);appStrips.Remove(key);
        }
        foreach(var key in groups)if(!appStrips.ContainsKey(key)){
            var strip=new AppStrip(this,key);appStrips.Add(key,strip);appList.Children.Add(strip.Root);
        }
    }
    static string AppGroupKey(WindowsSessionState session)=>session.processId==0?"system":string.IsNullOrEmpty(session.processStartedAt)?session.key:session.processId+":"+session.processStartedAt;
    WindowsSessionState[] AppMembers(string key)=>appSessions.Values.Where(s=>AppGroupKey(s)==key).OrderByDescending(s=>s.state==1).ThenByDescending(s=>s.endpointId==defaultId).ToArray();
    WindowsSessionState? AppSession(string key)=>AppMembers(key).FirstOrDefault();
    void ThrowAppError(string key){if(appStrips.TryGetValue(key,out var strip)&&strip.Error.Length>0)throw new InvalidOperationException(strip.Error);}
    static bool RoutingHelper(WindowsSessionState session)=>string.Equals(session.processPath,Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","windows","SpeakerBlast.LiveAudio.v3.4.exe")),StringComparison.OrdinalIgnoreCase);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,Task<ImageSource?>> appIcons=new(StringComparer.OrdinalIgnoreCase);
    static Task<ImageSource?> AppIcon(string path)=>appIcons.GetOrAdd(path,p=>Task.Run<ImageSource?>(()=>{try{if(p.EndsWith(".ico",StringComparison.OrdinalIgnoreCase)){var bitmap=new System.Windows.Media.Imaging.BitmapImage(new Uri(p));bitmap.Freeze();return bitmap;}using var icon=Drawing.Icon.ExtractAssociatedIcon(p);if(icon==null)return null;var image=Imaging.CreateBitmapSourceFromHIcon(icon.Handle,Int32Rect.Empty,System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());image.Freeze();return image;}catch{return null;}}));
    bool AppFanout(WindowsSessionState session)=>(route.active||processPlaying)&&route.job?.sourceSessionInstanceId==session.sessionInstanceId&&route.job.sourceId==session.endpointId;
    // Cancel by exact process lifetime without selecting a replacement capture session.
    bool AppOwnsFanout(WindowsSessionState session)=>AppFanout(session)||(processPlaying&&processIdentity is { } identity&&identity.Pid==session.processId&&identity.StartedAt.Length>0&&identity.StartedAt==session.processStartedAt);
    async Task GuardApp(string key,Func<Task> action){
        if(appStrips.TryGetValue(key,out var strip))strip.Error="";
        try{await action();}catch(Exception ex){if(appStrips.TryGetValue(key,out strip))strip.Error=ex.Message;status.Text=ex.Message;}Paint();
    }
    async Task SetAppLevel(string key,double? volume,bool? mute){
        await GuardApp(key,async()=>{
            if(windowsPanel==null)throw new InvalidOperationException("Windows audio is not ready.");
            var members=AppMembers(key);if(members.Length==0)throw new InvalidOperationException("This app ended.");
            foreach(var session in members)if(mute.HasValue&&AppFanout(session))await StopAppFanout(session);
            foreach(var session in members){var confirmed=await windowsPanel.SetSessionAsync(session.key,volume,mute);appSessions[session.key]=confirmed;}Paint();
        });
    }
    async Task SetAppOutput(string key,string output){
        if(actionBusy)return;actionBusy=true;Paint();
        await GuardApp(key,async()=>{
            var session=AppSession(key);if(windowsPanel==null||session==null)throw new InvalidOperationException("This app session ended.");
            if(RoutingHelper(session))throw new InvalidOperationException("SpeakerBlast routing follows the Mixer outputs.");
            if(AppOwnsFanout(session)){await StopAppFanout(session);windowsPanel.RefreshSessions();}
            var confirmed=await windowsPanel.SetSessionOutputAsync(session.key,output);appSessions[session.key]=confirmed;Paint();
        });actionBusy=false;Paint();
    }
    async Task StopAppFanout(WindowsSessionState session){
        if(!AppOwnsFanout(session))return;
        processPlaying=false;settings.playing=false;recoverAt=null;Save();
        var next=engine.LiveStop();var wait=Stopwatch.StartNew();
        while(next.active&&wait.ElapsedMilliseconds<5000){await Task.Delay(100);next=engine.LiveState();}
        if(next.active||next.job?.state!="stopped")throw new InvalidOperationException("The previous fan-out has not stopped cleanly.");Receive(next,true);
    }
    async Task FanoutApp(string key,IReadOnlyList<string> outputs){
        if(actionBusy)return;actionBusy=true;Paint();
        await GuardApp(key,async()=>{
            var session=AppSession(key);if(session==null||session.processId==0||string.IsNullOrEmpty(session.processStartedAt))throw new InvalidOperationException("Choose a running application with an audio session.");
            if(RoutingHelper(session))throw new InvalidOperationException("SpeakerBlast cannot capture its own routing output.");
            if(outputs.Count<2)throw new InvalidOperationException("Choose at least two speakers; use Output for one speaker.");
            if(route.active&&!AppFanout(session))throw new InvalidOperationException("Stop the current route before sending this app to several speakers.");
            await StopAppFanout(session);
            processPlaying=false;settings.playing=false;recoverAt=null;
            if(string.IsNullOrEmpty(session.sessionInstanceId))throw new InvalidOperationException("Choose an exact application audio session.");
            processIdentity=new(session.endpointId,session.sessionInstanceId,session.processId,session.processStartedAt,outputs.ToArray());
            settings.sourceId=session.endpointId;settings.sourceSessionInstanceId=session.sessionInstanceId;Save();
            Receive(await engine.LiveStart(new{host=inventory.host,requestId=Guid.NewGuid().ToString(),sourceId=session.endpointId,sourceSessionInstanceId=session.sessionInstanceId,sourceProcessId=session.processId,sourceProcessStartedAt=session.processStartedAt,replaceOriginal=true,outputs=outputs.Select(id=>new{id,delayMs=Saved(id).delayMs,latencyMs=Saved(id).latencyMs,fixedDelayOnly=Kind(id)=="CAST TV",enabled=true,volume=1}),syncEnabled=settings.autoSync}),true);
            processPlaying=route.active;
        });actionBusy=false;Paint();
    }

    sealed class AppStrip : IDisposable {
        readonly MainWindow owner;readonly string key;public readonly Border Root;
        readonly TextBlock name=Text("",14),level=Text("",12),state=Text("",11);
        readonly Image icon=new(){Width=32,Height=32};
        readonly Button mute=new(){Width=32,Height=32,Padding=new Thickness(0)},several=new(){Content="Several speakers…",Width=148,Height=34},expand=new(){Width=32,Height=32,Padding=new Thickness(0)};
        readonly TextBlock muteGlyph=Text("\uE767",18),expandGlyph=Text("\uE70D",12);
        readonly StackPanel details=new(){Visibility=Visibility.Collapsed,Margin=new Thickness(44,0,0,12)};
        string iconPath="";
        readonly ComboBox output=new(){MinWidth=160,FontSize=12,DisplayMemberPath="name",SelectedValuePath="id",VerticalAlignment=VerticalAlignment.Center};
        readonly Slider fader=new(){Orientation=Orientation.Horizontal,Minimum=0,Maximum=100,SmallChange=1,LargeChange=5,IsMoveToPointEnabled=true,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8,0,8,0)};
        readonly DispatcherTimer sendVolume=new(){Interval=TimeSpan.FromMilliseconds(50)};
        bool painting,sending,pending,disposed,editingVolume;public string Error="";
        public AppStrip(MainWindow owner,string key){
            this.owner=owner;this.key=key;
            var panel=new StackPanel();var header=new Grid{Height=72};
            foreach(var width in new[]{new GridLength(44),new GridLength(1,GridUnitType.Star),new GridLength(40),new GridLength(44),new GridLength(200),new GridLength(36)})header.ColumnDefinitions.Add(new(){Width=width});
            header.Children.Add(icon);name.TextTrimming=TextTrimming.CharacterEllipsis;Grid.SetColumn(name,1);header.Children.Add(name);
            muteGlyph.FontFamily=expandGlyph.FontFamily=new FontFamily("Segoe MDL2 Assets");muteGlyph.HorizontalAlignment=expandGlyph.HorizontalAlignment=HorizontalAlignment.Center;mute.Content=muteGlyph;expand.Content=expandGlyph;
            mute.VerticalAlignment=expand.VerticalAlignment=VerticalAlignment.Center;Grid.SetColumn(mute,2);header.Children.Add(mute);Grid.SetColumn(level,3);header.Children.Add(level);
            fader.Style=(Style)owner.FindResource("AppVolume");Grid.SetColumn(fader,4);header.Children.Add(fader);Grid.SetColumn(expand,5);header.Children.Add(expand);panel.Children.Add(header);
            var routing=new WrapPanel{Margin=new Thickness(0,0,0,8)};routing.Children.Add(Text("Output",12,new Thickness(0,0,12,0)));output.Width=220;output.Height=34;routing.Children.Add(output);several.Margin=new Thickness(8,0,0,0);routing.Children.Add(several);details.Children.Add(routing);
            state.Foreground=Muted;state.TextWrapping=TextWrapping.Wrap;details.Children.Add(state);panel.Children.Add(details);
            Root=new(){Margin=new Thickness(0,0,0,8),Background=Brush("#353b42"),BorderBrush=Brush("#1f2327"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(3),Padding=new Thickness(16,0,12,0),Child=panel};
            Root.SizeChanged+=(_,_)=>header.ColumnDefinitions[4].Width=new GridLength(Root.ActualWidth<650?120:200);
            expand.Click+=(_,_)=>{details.Visibility=details.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;expandGlyph.Text=details.Visibility==Visibility.Visible?"\uE70E":"\uE70D";};
            expand.ToolTip="App output and session details";
            RefreshOutputs();
            mute.Click+=async(_,_)=>{var sessions=owner.AppMembers(key);if(sessions.Length>0)await owner.SetAppLevel(key,null,!sessions.All(s=>s.mute));};
            fader.ValueChanged+=(_,_)=>{if(painting)return;editingVolume=pending=true;level.Text=$"{fader.Value:0}%";sendVolume.Start();};
            sendVolume.Tick+=async(_,_)=>{if(sending||!pending||disposed)return;pending=false;sending=true;await owner.SetAppLevel(key,fader.Value/100,null);sending=false;if(!pending){editingVolume=false;sendVolume.Stop();Paint();}};
            output.SelectionChanged+=async(_,_)=>{if(painting||output.SelectedValue is not string id)return;await owner.SetAppOutput(key,id);};
            several.Click+=(_,_)=>ShowSpeakers();
            owner.Closed+=WindowClosed;
        }
        public void RefreshOutputs(){
            painting=true;try{
                var choices=new List<Device>{new(){id="",name="Windows default"}};choices.AddRange(owner.inventory.outputs.Where(d=>d.routable).Select(d=>new Device{id=d.id,name=owner.FriendlyName(d.id)}));
                var session=owner.AppSession(key);if(session!=null&&session.outputId.Length>0&&!choices.Any(d=>d.id==session.outputId))choices.Add(new(){id=session.outputId,name=owner.FriendlyName(session.outputId)+" (disconnected)"});
                output.ItemsSource=choices;
            }finally{painting=false;}
        }
        public void Paint(){
            var session=owner.AppSession(key);if(disposed||session==null)return;
            painting=true;try{
                var members=owner.AppMembers(key);bool helper=RoutingHelper(session);name.Text=helper?"SpeakerBlast routing":session.name;name.ToolTip=name.Text;
                var path=helper?Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","assets","speakerblast.ico")):File.Exists(session.iconPath)?session.iconPath:session.processPath;
                if(path.Length==0)path=Environment.ProcessPath!;if(path!=iconPath){iconPath=path;_=LoadIcon(path);}
                bool fanout=members.Any(owner.AppFanout);mute.IsEnabled=fader.IsEnabled=!owner.actionBusy;muteGlyph.Text=members.All(s=>s.mute)?"\uE74F":"\uE767";
                if(!editingVolume){var value=members.Average(s=>s.volume);fader.Value=value*100;level.Text=members.Any(s=>Math.Abs(s.volume-value)>0.005)?"Mixed":$"{value*100:0}";}
                if(!output.Items.OfType<Device>().Any(d=>d.id==session.outputId)){RefreshOutputs();painting=true;}
                output.IsEnabled=!helper&&!owner.actionBusy&&session.processId!=0&&session.processStartedAt!=null&&session.outputError==null;output.SelectedValue=session.outputId;
                several.IsEnabled=!helper&&!owner.actionBusy&&session.processId!=0&&session.processStartedAt!=null&&owner.inventory.outputs.Count(d=>d.routable)>1&&(!owner.route.active||fanout);
                state.Text=(Error.Length>0?Error+"\n":"")+(helper?"SpeakerBlast routing follows the Mixer outputs.\n":"")+(session.outputError!=null?"Output unavailable: "+session.outputError+"\n":"")+(fanout?"Fan-out · "+owner.route.job!.outputs.Count(o=>o.enabled)+" speakers · original muted\n":"")+string.Join("\n",members.Select(s=>owner.FriendlyName(s.endpointId)+" · "+(s.state==1?"Playing":"Idle")+" · "+$"{s.volume*100:0}%"+(s.mute?" · Muted":"")));
                if(Error.Length>0){details.Visibility=Visibility.Visible;expandGlyph.Text="\uE70E";}
                mute.ToolTip=fanout?"Unmute ends fan-out and restores this app's original output.":"Windows session mute";
                output.ToolTip="Windows per-app output. Applies to this application's audio sessions.";several.ToolTip="Send this app to two or more speakers. Stop returns its original audio.";
                AutomationProperties.SetName(fader,"Windows volume for "+session.name);AutomationProperties.SetName(mute,"Mute "+session.name);AutomationProperties.SetName(output,"Output for "+session.name);
                AutomationProperties.SetName(expand,"Output and sessions for "+name.Text);
                PaintMeter();
            }finally{painting=false;}
        }
        async Task LoadIcon(string path){var image=await AppIcon(path);if(!disposed&&iconPath==path)icon.Source=image;}
        public void PaintMeter(){}
        public object Describe(){var members=owner.AppMembers(key);var session=members.FirstOrDefault();return new{id=Convert.ToBase64String(Encoding.UTF8.GetBytes(key)),name=name.Text,processId=session?.processId,volume=members.Length>0?members.Average(s=>s.volume):0,mute=members.All(s=>s.mute),routingHelper=session!=null&&RoutingHelper(session),iconLoaded=icon.Source!=null,expanded=details.Visibility==Visibility.Visible,outputEnabled=output.IsEnabled,fanoutEnabled=several.IsEnabled,sessions=members.Select(s=>new{endpointId=s.endpointId,volume=s.volume,mute=s.mute,state=s.state,outputId=s.outputId}).ToArray()};}
        void ShowSpeakers(){
            var session=owner.AppSession(key);if(session==null||RoutingHelper(session))return;
            var menu=new ContextMenu();var picks=new List<(string id,MenuItem item)>();
            foreach(var device in owner.inventory.outputs.Where(d=>d.routable)){
                var item=new MenuItem{Header=owner.FriendlyName(device.id),IsCheckable=true,StaysOpenOnClick=true,IsChecked=owner.AppFanout(session)&&owner.route.job!.outputs.Any(o=>o.id==device.id&&o.enabled)};picks.Add((device.id,item));menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());var apply=new MenuItem{Header="Send to selected speakers",IsEnabled=picks.Count(p=>p.item.IsChecked)>=2};
            foreach(var pick in picks){pick.item.Checked+=(_,_)=>apply.IsEnabled=picks.Count(p=>p.item.IsChecked)>=2;pick.item.Unchecked+=(_,_)=>apply.IsEnabled=picks.Count(p=>p.item.IsChecked)>=2;}
            apply.Click+=async(_,_)=>await owner.FanoutApp(key,picks.Where(p=>p.item.IsChecked).Select(p=>p.id).ToArray());menu.Items.Add(apply);
            if(owner.AppFanout(session)){var stop=new MenuItem{Header="Stop fan-out"};stop.Click+=async(_,_)=>await owner.Stop();menu.Items.Add(stop);}
            menu.PlacementTarget=several;menu.IsOpen=true;
        }
        void WindowClosed(object? sender,EventArgs args)=>Dispose();
        public void Dispose(){disposed=true;sendVolume.Stop();owner.Closed-=WindowClosed;}
    }

    sealed class Strip {
        readonly MainWindow owner;readonly string id;
        public readonly Border Root;
        readonly TextBlock name=Text("",14),role=Text("",10),level=Text("100%",12),db=Text("−∞ dB",10),disconnect=Text("",10);
        readonly Button led;
        readonly Slider fader=new(){Orientation=Orientation.Vertical,Minimum=0,Maximum=100,SmallChange=1,LargeChange=5,IsMoveToPointEnabled=true,Width=40,HorizontalAlignment=HorizontalAlignment.Center};
        readonly MeterBar meter=new(){Width=8,Margin=new Thickness(4,8,4,8)};
        readonly DelayKnob offset,latency;
        readonly Grid knobSlots=new(),faderPanel=new();
        readonly DispatcherTimer sendVolume=new(){Interval=TimeSpan.FromMilliseconds(50)};
        bool sending,pendingVolume;
        public Strip(MainWindow window,string endpoint){
            owner=window;id=endpoint;
            var panel=new Grid{Margin=new Thickness(8,10,8,8)};
            foreach(var h in new[]{new GridLength(42),new GridLength(18),new GridLength(30),new GridLength(170),new GridLength(1,GridUnitType.Star),new GridLength(20),new GridLength(18),new GridLength(30)})panel.RowDefinitions.Add(new(){Height=h});
            name.TextAlignment=TextAlignment.Center;name.TextWrapping=TextWrapping.Wrap;name.FontWeight=FontWeights.SemiBold;panel.Children.Add(name);
            role.Foreground=Muted;role.TextAlignment=TextAlignment.Center;Grid.SetRow(role,1);panel.Children.Add(role);
            led=new Button{Style=(Style)owner.FindResource("OnLed"),Width=22,Height=22,HorizontalAlignment=HorizontalAlignment.Center};Grid.SetRow(led,2);panel.Children.Add(led);
            knobSlots.RowDefinitions.Add(new(){Height=new GridLength(85)});knobSlots.RowDefinitions.Add(new(){Height=new GridLength(85)});
            offset=new DelayKnob(-200,200,"Delay");latency=new DelayKnob(0,1000,"TV latency");knobSlots.Children.Add(offset);Grid.SetRow(latency,1);knobSlots.Children.Add(latency);Grid.SetRow(knobSlots,3);panel.Children.Add(knobSlots);
            faderPanel.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});faderPanel.ColumnDefinitions.Add(new(){Width=new GridLength(14)});
            fader.Style=(Style)owner.FindResource("ChannelFader");fader.Foreground=id=="$master"?Brush("#7ac143"):Brush("#c8ccd0");faderPanel.Children.Add(fader);Grid.SetColumn(meter,1);faderPanel.Children.Add(meter);Grid.SetRow(faderPanel,4);panel.Children.Add(faderPanel);
            level.TextAlignment=db.TextAlignment=TextAlignment.Center;Grid.SetRow(level,5);Grid.SetRow(db,6);panel.Children.Add(level);panel.Children.Add(db);
            disconnect.TextWrapping=TextWrapping.Wrap;disconnect.TextAlignment=TextAlignment.Center;disconnect.Foreground=Muted;Grid.SetRow(disconnect,7);panel.Children.Add(disconnect);
            Root=new(){Width=120,Margin=new Thickness(0,0,2,0),Background=Brush("#353b42"),BorderBrush=Brush("#1f2327"),BorderThickness=new Thickness(1),Child=panel};
            AutomationProperties.SetName(fader,id=="$master"?"Master volume":"Volume for "+owner.FriendlyName(id));AutomationProperties.SetName(led,"On/off for "+owner.FriendlyName(id));
            // FL Studio mixer (image-line mixer.htm): "Left-click to mute/un-mute the individual track", "Right-Click to solo/un-solo the individual track", "Unmute All - Ctrl+Right-Click". Master light = play/stop.
            led.Click+=async(_,_)=>{if(id=="$master"){if(owner.route.active){owner.settings.playing=false;owner.Save();await owner.Stop();}else await owner.Start();return;}var c=owner.Current(id);if(c==null)return;await owner.Change(id,"enabled",!c.enabled);};
            led.ContextMenuOpening+=(_,e)=>e.Handled=true;
            led.PreviewMouseRightButtonUp+=async(_,e)=>{e.Handled=true;if(id=="$master")return;await owner.Solo(id,(Keyboard.Modifiers&ModifierKeys.Control)!=0);};
            Action showModes=()=>{
                if(id!="$master"&&id==owner.defaultId)return;
                var modes=new ContextMenu{PlacementTarget=fader};var titles=new[]{("cap","Cap to master"),("proportional","Follow master proportionally"),("independent","Independent")};
                if(id=="$master"){
                    foreach(var (mode,title) in titles){var item=new MenuItem{Header=title,IsCheckable=true,IsChecked=owner.GroupMode==mode};item.Click+=async(_,_)=>await owner.SelectMode(id,mode);modes.Items.Add(item);}
                    modes.Items.Add(new Separator());
                    var all=new MenuItem{Header="Apply to all speakers",IsEnabled=owner.settings.volumeModes.Count>0};all.Click+=async(_,_)=>await owner.SetModes(()=>owner.settings.volumeModes.Clear());modes.Items.Add(all);
                }else{
                    bool own=owner.settings.volumeModes.ContainsKey(id);
                    var follow=new MenuItem{Header="Follow Master ("+titles.First(t=>t.Item1==owner.GroupMode).Item2.ToLowerInvariant()+")",IsCheckable=true,IsChecked=!own};follow.Click+=async(_,_)=>await owner.SelectMode(id,"follow");modes.Items.Add(follow);modes.Items.Add(new Separator());
                    foreach(var (mode,title) in titles){var item=new MenuItem{Header=title,IsCheckable=true,IsChecked=own&&owner.VolumeMode(id)==mode};item.Click+=async(_,_)=>await owner.SelectMode(id,mode);modes.Items.Add(item);}
                }
                modes.Items.Add(new Separator());
                var linked=owner.SelectedMode(id)=="independent"?owner.LinkedMode(id):owner.SelectedMode(id);
                modes.Items.Add(new MenuItem{Header="Right-click: "+ModeTitle(linked)+" ↔ Independent",IsEnabled=false});
                modes.IsOpen=true;
            };
            role.Cursor=Cursors.Hand;role.ToolTip="Click to choose a volume mode. Right-click the fader to toggle Independent and the selected linked mode.";
            role.MouseLeftButtonUp+=(_,e)=>{e.Handled=true;showModes();};
            fader.ContextMenuOpening+=(_,e)=>e.Handled=true;
            fader.PreviewMouseRightButtonUp+=async(_,e)=>{
                e.Handled=true;if(owner.actionBusy||(id!="$master"&&id==owner.defaultId))return;
                await owner.ToggleMode(id);
            };
            fader.ValueChanged+=(_,_)=>{if(owner.painting)return;owner.dirty.Add(id+"/volume");pendingVolume=true;level.Text=$"{fader.Value:0}%";sendVolume.Start();};
            sendVolume.Tick+=async(_,_)=>{if(sending||!pendingVolume)return;pendingVolume=false;sending=true;var value=fader.Value/100;await owner.Change(id,"volume",value);sending=false;if(!pendingVolume){sendVolume.Stop();owner.dirty.Remove(id+"/volume");owner.Paint();}};
            owner.Closed+=(_,_)=>sendVolume.Stop();
            Wire(offset,"delayMs");Wire(latency,"latencyMs");

            var menu=new ContextMenu();
            if(id!="$master"){
                if(MainWindow.Kind(id)=="BLUETOOTH"){
                    var connection=new MenuItem();menu.Opened+=(_,_)=>{connection.Header=owner.Available(id)?"Disconnect Bluetooth":"Connect Bluetooth";connection.IsEnabled=!owner.actionBusy;};
                    connection.Click+=async(_,_)=>await owner.BluetoothConnection(id,!owner.Available(id));menu.Items.Add(connection);
                }
                var setDefault=new MenuItem{Header="Set Default"};
                setDefault.Click+=async(_,_)=>await owner.SetWindowsDefault(id);
                menu.Items.Add(setDefault);
                var setDefaultComm=new MenuItem{Header="Set Default Communication"};
                setDefaultComm.Click+=async(_,_)=>await owner.SetWindowsDefault(id,true);
                menu.Items.Add(setDefaultComm);
                var disable=new MenuItem{Header="Disable"};
                disable.Click+=(_,_)=>{
                    var res=MessageBox.Show($"Disable audio device '{owner.FriendlyName(id)}'?","Disable Device",MessageBoxButton.YesNo,MessageBoxImage.Warning);
                    if(res==MessageBoxResult.Yes){
                        object? instance=null;
                        try{
                            instance=new PolicyConfigClient();var policy=(IPolicyConfig)instance;
                            Marshal.ThrowExceptionForHR(policy.SetEndpointVisibility(id,0));
                        }catch(Exception ex){owner.lastError=ex.Message;owner.Paint();}finally{if(instance!=null)Marshal.ReleaseComObject(instance);}
                    }
                };
                menu.Items.Add(disable);
                var hide=new MenuItem{Header="Hide"};
                hide.Click+=(_,_)=>owner.HideDevice(id);
                menu.Items.Add(hide);
                menu.Items.Add(new Separator());
            }
            var rec=new MenuItem{Header="Recording devices"};rec.Click+=(_,_)=>{try{Process.Start(new ProcessStartInfo("control.exe","mmsys.cpl,,1"){UseShellExecute=true});}catch{}};menu.Items.Add(rec);
            var sound=new MenuItem{Header="Sound devices (Windows)"};sound.Click+=(_,_)=>owner.OpenSound();menu.Items.Add(sound);
            var props=new MenuItem{Header="Properties"};
            props.Click+=(_,_)=>owner.OpenSound();
            menu.Items.Add(props);
            Root.ContextMenu=menu;
        }
        void Wire(DelayKnob knob,string field){knob.Preview+=_=>owner.dirty.Add(id+"/"+field);knob.Commit=async value=>{await owner.Change(id,field,value);owner.dirty.Remove(id+"/"+field);owner.Paint();};}
        public void Paint(){
            name.Text=owner.FriendlyName(id);var c=owner.Current(id);var source=owner.Source(id);var master=id=="$master";var available=owner.Available(id);
            var kind=master?"MASTER":MainWindow.Kind(id);var fixedOnly=kind=="CAST TV";
            var mode=master?owner.GroupMode:owner.VolumeMode(id);var modeName=mode=="proportional"?"Proportional":mode=="independent"?"Independent":"Cap";
            role.Text=source?"SOURCE":master?modeName+" ▾":(owner.settings.volumeModes.ContainsKey(id)?modeName:"Follow Master")+" ▾";fader.Visibility=level.Visibility=Visibility.Visible;
            if(!available&&!master){
                Root.Width=36;Root.Opacity=0.45;
                faderPanel.Visibility=Visibility.Collapsed;knobSlots.Visibility=Visibility.Collapsed;
                led.Visibility=Visibility.Collapsed;level.Visibility=Visibility.Collapsed;db.Visibility=Visibility.Collapsed;
                name.FontSize=10;disconnect.Text="off";disconnect.Visibility=Visibility.Visible;
                Root.ToolTip=$"{owner.FriendlyName(id)} (Disconnected — rejoins automatically)";
            }else{
                Root.Width=120;Root.Opacity=available?1:.4;
                faderPanel.Visibility=Visibility.Visible;knobSlots.Visibility=Visibility.Visible;
                led.Visibility=Visibility.Visible;level.Visibility=Visibility.Visible;db.Visibility=Visibility.Visible;
                name.FontSize=14;disconnect.Text=available?"":"disconnected — rejoins automatically";
                Root.ToolTip=null;
            }
            bool usable=available&&!owner.actionBusy&&(!owner.route.active||owner.route.job?.controlsReady==true)&&c!=null;
            led.IsEnabled=usable;fader.IsEnabled=usable&&!(id!="$master"&&id==owner.defaultId);led.Background=master?(owner.route.active?Green:Brush("#555555")):available&&c?.enabled==true?Green:Brush("#555555");
            offset.Visibility=master?Visibility.Hidden:Visibility.Visible;offset.IsEnabled=usable&&!source;offset.Caption=source?"plays live":fixedOnly?"TV offset":"Delay";
            latency.Visibility=(fixedOnly||source)&&!master?Visibility.Visible:Visibility.Hidden;latency.IsEnabled=usable&&!master;latency.Caption=source?"Main latency":"Latency";
            fader.Foreground=master?ModeBrush(owner.GroupMode):id==owner.defaultId?Brush("#c8ccd0"):ModeBrush(owner.VolumeMode(id));
            if(c!=null){if(!owner.dirty.Contains(id+"/volume")){fader.Value=c.volume*100;var effective=owner.Effective(id,owner.MasterVolume());level.Text=!master&&id!=owner.defaultId&&owner.VolumeMode(id)=="cap"&&effective<c.volume-0.005?$"{fader.Value:0} → {effective*100:0}":$"{fader.Value:0}%";}if(!owner.dirty.Contains(id+"/delayMs"))offset.Value=c.delayMs;if(!owner.dirty.Contains(id+"/latencyMs"))latency.Value=c.latencyMs;}
            if(source)offset.HideDial=true;else offset.HideDial=false;
            PaintMeter();
        }
        public void PaintMeter(){
            double peak=owner.peaks.GetValueOrDefault(id=="$master"?owner.defaultId:id);
            var decibels=peak>0?20*Math.Log10(peak):double.NegativeInfinity;meter.Decibels=decibels;db.Text=peak>0?$"{decibels:0.0} dB":"−∞ dB";
        }
    }
    sealed class MeterBar : Grid {
        readonly Border fill=new(){Background=Green,VerticalAlignment=VerticalAlignment.Bottom,Height=0};
        double fraction,holdUntil,lastUpdate;
        public MeterBar(){Background=Brush("#20252a");ClipToBounds=true;Children.Add(fill);SizeChanged+=(_,_)=>SizeFill();}
        public double Decibels {set{
            double now=Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency,seconds=lastUpdate==0?0:Math.Min(.25,now-lastUpdate);lastUpdate=now;
            double target=double.IsFinite(value)?Math.Clamp((value+60)/60,0,1):0;
            if(target>=fraction){fraction=target;holdUntil=now+.15;}else if(now>=holdUntil)fraction=Math.Max(target,fraction-.6*seconds);
            SizeFill();
        }}
        void SizeFill()=>fill.Height=Math.Max(0,ActualHeight)*fraction;
    }
    sealed class DelayKnob : Grid {
        readonly Dial dial=new();readonly TextBlock caption=Text("",10),valueLabel=Text("0 ms",11);
        readonly DispatcherTimer wheelEnd=new(){Interval=TimeSpan.FromMilliseconds(150)};
        double dragY;int dragValue,value;bool dragging;
        public int Minimum{get;set;} public int Maximum{get;}
        public string Caption{set=>caption.Text=value;}
        public bool HideDial{set{dial.Visibility=value?Visibility.Hidden:Visibility.Visible;valueLabel.Visibility=value?Visibility.Hidden:Visibility.Visible;}}
        public event Action<int>? Preview;public Func<int,Task>? Commit;
        public int Value{get=>value;set{this.value=Math.Clamp(value,Minimum,Maximum);valueLabel.Text=$"{this.value} ms";dial.Position=(double)(this.value-Minimum)/(Maximum-Minimum);dial.InvalidateVisual();}}
        public DelayKnob(int minimum,int maximum,string label){
            Minimum=minimum;Maximum=maximum;
            RowDefinitions.Add(new(){Height=new GridLength(16)});RowDefinitions.Add(new(){Height=new GridLength(48)});RowDefinitions.Add(new(){Height=new GridLength(20)});
            caption.Text=label;caption.Foreground=Muted;caption.TextAlignment=valueLabel.TextAlignment=TextAlignment.Center;Children.Add(caption);
            dial.Width=48;dial.Height=48;dial.HorizontalAlignment=HorizontalAlignment.Center;Grid.SetRow(dial,1);Children.Add(dial);Grid.SetRow(valueLabel,2);Children.Add(valueLabel);
            dial.MouseLeftButtonDown+=(_,e)=>{if(e.ClickCount==2){Edit();e.Handled=true;return;}dragging=true;dragY=e.GetPosition(this).Y;dragValue=Value;dial.CaptureMouse();e.Handled=true;};
            dial.MouseMove+=(_,e)=>{if(dragging){Value=dragValue+(int)Math.Round((dragY-e.GetPosition(this).Y)*2);Preview?.Invoke(Value);}};
            dial.MouseLeftButtonUp+=async(_,e)=>{if(!dragging)return;dragging=false;dial.ReleaseMouseCapture();e.Handled=true;if(Commit!=null)await Commit(Value);};
            dial.MouseWheel+=(_,e)=>{Value+=e.Delta>0?5:-5;Preview?.Invoke(Value);wheelEnd.Stop();wheelEnd.Start();e.Handled=true;};
            wheelEnd.Tick+=async(_,_)=>{wheelEnd.Stop();if(Commit!=null)await Commit(Value);};
            Unloaded+=(_,_)=>wheelEnd.Stop();Value=0;
        }
        void Edit(){
            var entry=new TextBox{Text=Value.ToString(),Width=76,MaxLength=5};var popup=new Popup{PlacementTarget=dial,Placement=PlacementMode.Bottom,StaysOpen=false,AllowsTransparency=true,Child=entry};
            entry.KeyDown+=async(_,e)=>{if(e.Key==Key.Escape){popup.IsOpen=false;e.Handled=true;}if(e.Key!=Key.Enter)return;e.Handled=true;if(!int.TryParse(entry.Text,out var n)||n<Minimum||n>Maximum){entry.BorderBrush=Brush("#d97b6b");return;}Value=n;Preview?.Invoke(n);popup.IsOpen=false;if(Commit!=null)await Commit(n);};
            popup.IsOpen=true;entry.Focus();entry.SelectAll();
        }
        sealed class Dial : FrameworkElement {
            public double Position;
            protected override void OnRender(DrawingContext dc){base.OnRender(dc);var center=new Point(24,24);dc.DrawEllipse(Brush("#24292e"),new Pen(Brush("#1f2327"),2),center,20,20);var angle=(-135+270*Position)*Math.PI/180;var end=new Point(24+14*Math.Sin(angle),24-14*Math.Cos(angle));dc.DrawLine(new Pen(Brush("#c8ccd0"),3),center,end);dc.DrawEllipse(Brush("#353b42"),null,center,3,3);}
        }
    }
}

sealed class DarkTrayRenderer : Forms.ToolStripProfessionalRenderer {
    static readonly Drawing.Color Surface=Drawing.Color.FromArgb(0x2B,0x30,0x36);
    static readonly Drawing.Color Strip=Drawing.Color.FromArgb(0x35,0x3B,0x42);
    static readonly Drawing.Color Line=Drawing.Color.FromArgb(0x1F,0x23,0x27);
    static readonly Drawing.Color Ink=Drawing.Color.FromArgb(0xD8,0xDD,0xE2);
    static readonly Drawing.Color Muted=Drawing.Color.FromArgb(0x7C,0x86,0x8E);
    public DarkTrayRenderer(){RoundedEdges=false;}
    protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e){using var brush=new Drawing.SolidBrush(Surface);e.Graphics.FillRectangle(brush,e.AffectedBounds);}
    protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e){}
    protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e){var rect=e.AffectedBounds;rect.Width-=1;rect.Height-=1;using var pen=new Drawing.Pen(Line);e.Graphics.DrawRectangle(pen,rect);}
    protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e){using var brush=new Drawing.SolidBrush(e.Item.Selected&&e.Item.Enabled?Strip:Surface);e.Graphics.FillRectangle(brush,new Drawing.Rectangle(Drawing.Point.Empty,e.Item.Size));}
    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e){e.TextColor=e.Item.Enabled?Ink:Muted;base.OnRenderItemText(e);}
    protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e){int y=e.Item.Height/2;using var pen=new Drawing.Pen(Line);e.Graphics.DrawLine(pen,4,y,e.Item.Width-4,y);}
}
