using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SpeakerBlast;

// Layout reference docs/layout.html, Mixer tab (Mike approved 2026-10-14): the sync engine is its own panel beside the mixer.
// Delay dials stay on the strips. Reads the native sync state (windows/LiveAudio.v3.cs State) from route.job.sync.
public class SyncPanel : Border {
    static SolidColorBrush Brush(string hex)=>(SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    static readonly Brush Ink=Brush("#d8dde2"),Muted=Brush("#a0a8b0"),Green=Brush("#8fdc3c"),Amber=Brush("#e0b83c");
    static TextBlock Text(string value,double size,Brush color)=>new(){Text=value,FontSize=size,Foreground=color,TextWrapping=TextWrapping.Wrap};
    readonly TextBlock phase=Text("",13,Ink);
    readonly StackPanel rows=new(){Margin=new Thickness(0,6,0,0)};
    readonly Func<string,string> name;
    public SyncPanel(Button autoCorrect,Func<string,string> friendlyName){
        name=friendlyName;Width=270;Margin=new Thickness(0,12,16,12);Background=Brush("#2f353c");BorderBrush=Brush("#1f2327");BorderThickness=new Thickness(1);CornerRadius=new CornerRadius(4);Padding=new Thickness(14,12,14,12);
        var body=new StackPanel();
        var head=new DockPanel();var title=Text("Sync engine",16,Ink);title.FontWeight=FontWeights.SemiBold;
        autoCorrect.VerticalAlignment=VerticalAlignment.Center;DockPanel.SetDock(autoCorrect,Dock.Right);head.Children.Add(autoCorrect);head.Children.Add(title);body.Children.Add(head);
        phase.Margin=new Thickness(0,10,0,0);body.Children.Add(phase);body.Children.Add(rows);
        Child=new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=body};
    }
    // Mike 2026-10-15: "maybe this list shouldn't be text blocks that are trying to preserve thsemvles"; "your synch engine is not reflecting what hte active mixer list is why is it perpetuating the 32 cast thing".
    // One live row per speaker that is in the mixer and on right now: name, drift bar (centre = its Delay dial), short state. Nothing for absent speakers.
    public void Paint(bool active,JsonElement? sync,bool autoOn,Func<string,bool> inMixer){
        rows.Children.Clear();
        if(!active){phase.Text="Idle";return;}
        if(sync is not JsonElement s||s.ValueKind!=JsonValueKind.Object){phase.Text=autoOn?"Measuring · PC clock":"Holding off · Delay dials only";return;}
        phase.Text=autoOn?(Str(s,"phase")??"Measuring · PC clock"):"Holding off · Delay dials only";
        if(!s.TryGetProperty("outputs",out var outputs)||outputs.ValueKind!=JsonValueKind.Array)return;
        foreach(var o in outputs.EnumerateArray()){
            var id=Str(o,"id")??"";if(!inMixer(id))continue;
            var cast=Bool(o,"fixedDelayOnly");var clock=Bool(o,"clockValid");var error=Num(o,"phaseErrorMs");
            var (label,color)=cast?("fixed",Muted):!clock?("no clock",Amber):error is double e?($"{e:+0;-0;0} ms",Math.Abs(e)<=5?Green:Amber):("–",Muted);
            var row=new Grid{Margin=new Thickness(0,6,0,0)};
            row.ColumnDefinitions.Add(new(){Width=new GridLength(96)});row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});row.ColumnDefinitions.Add(new(){Width=new GridLength(52)});
            var n=Text(name(id),12,Ink);n.TextWrapping=TextWrapping.NoWrap;n.TextTrimming=TextTrimming.CharacterEllipsis;row.Children.Add(n);
            var bar=new Grid{Height=10,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(6,0,6,0)};
            bar.Children.Add(new Border{Height=6,Background=Brush("#1f2327"),CornerRadius=new CornerRadius(3),VerticalAlignment=VerticalAlignment.Center});
            bar.Children.Add(new Border{Width=1,Background=Brush("#555555"),HorizontalAlignment=HorizontalAlignment.Center});
            if(!cast&&clock&&error is double ev){var pos=Math.Clamp(ev/40.0,-1,1);var mark=new Border{Width=3,Height=10,Background=color,HorizontalAlignment=HorizontalAlignment.Center};mark.RenderTransform=new TranslateTransform(0,0);bar.SizeChanged+=(_,_)=>{((TranslateTransform)mark.RenderTransform).X=pos*bar.ActualWidth/2;};bar.Children.Add(mark);}
            Grid.SetColumn(bar,1);row.Children.Add(bar);
            var st=Text(label,11,color);st.TextAlignment=TextAlignment.Right;Grid.SetColumn(st,2);row.Children.Add(st);
            rows.Children.Add(row);
        }
    }
    static string? Str(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    static double? Num(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.Number?v.GetDouble():null;
    static bool Bool(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.True;
}
