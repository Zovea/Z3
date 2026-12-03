using System;
using System.Collections.Generic;
namespace SpeakerBlast {
 public static class RouteMath {
  // Receiver latency is separate from added buffer delay and clock-rate correction.
  public static int Compensation(int latencyMs,int slowestMs){return Math.Max(0,slowestMs-latencyMs);}
 }
 public sealed class FrameLedger {
  sealed class Span { public long First,Count;public double Source,Step; }
  readonly List<Span> spans=new List<Span>();
  public void Clear(){spans.Clear();}
  public void Add(long first,int count,double source,double step){
   if(count<1||Double.IsNaN(source)||Double.IsInfinity(source)||step<=0||Double.IsNaN(step))throw new ArgumentException("Invalid frame mapping.");
   spans.Add(new Span{First=first,Count=count,Source=source,Step=step});if(spans.Count>128)spans.RemoveAt(0);
  }
  public bool SourceAt(long frame,out double source){
   source=0;for(int i=0;i<spans.Count;i++){var s=spans[i];if(frame>=s.First&&frame<=s.First+s.Count){source=s.Source+(frame-s.First)*s.Step;if(i>1)spans.RemoveRange(0,i-1);return true;}}return false;
  }
 }
 public sealed class DriftController {
  public double Ppm;double integral;
  public void Reset(){Ppm=integral=0;}
  public double Update(double errorMs,double seconds){
   if(Double.IsNaN(errorMs)||Double.IsInfinity(errorMs)||seconds<=0||seconds>2)throw new ArgumentException("Invalid drift input.");
   if(Math.Abs(errorMs)<0.8)errorMs=0;
   integral=Math.Max(-500,Math.Min(500,integral+errorMs*seconds*2));
   double desired=Math.Max(-2500,Math.Min(2500,-errorMs*280-integral));
   double limit=seconds*500;Ppm+=Math.Max(-limit,Math.Min(limit,desired-Ppm));return Ppm;
  }
 }
 public sealed class MedianClock {
  readonly Queue<double> samples=new Queue<double>();
  public void Clear(){samples.Clear();}
  public double Push(double value){samples.Enqueue(value);if(samples.Count>15)samples.Dequeue();double[] sorted=samples.ToArray();Array.Sort(sorted);return sorted[sorted.Length/2];}
 }
 public static class SourceClock {
  public static double At(long frame,ulong packetQpc100ns,ulong nowQpc100ns,int rate){
   if(rate<1||packetQpc100ns==0)throw new ArgumentException("Invalid source clock.");
   return frame+((double)nowQpc100ns-packetQpc100ns)*(rate/10000000.0);
  }
  public static double Normalize(ulong position,ulong frequency){if(frequency==0)throw new ArgumentException("Clock frequency is zero.");return position/(double)frequency;}
 }
}
