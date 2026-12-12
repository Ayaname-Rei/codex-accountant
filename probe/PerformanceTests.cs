using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private static UsageAttempt Timed(string id,long start,string state="completed")
        {
            var pre=new Record{{"thread","synthetic"},{"turn","one"},{"request",id},{"attempt",1},
                {"tick",start},{"frequency",Stopwatch.Frequency},{"utc",DateTime.UtcNow.AddSeconds(-10).ToString("o")}};
            var post=new Record(pre);
            post["tick"]=start+10*Stopwatch.Frequency;post["output"]=420;post["input"]=6000;post["cached"]=0;
            post["model"]="gpt-6-sol";post["status"]=state;post["utc"]=DateTime.UtcNow.ToString("o");
            return new UsageAttempt{Pre=pre,Post=post};
        }
        private void CheckPerformance()
        {
            long freq=Stopwatch.Frequency,start=100*freq;
            var normal=Timed("safe",start);
            normal.Price=prices.Cost(normal);
            var oldPrice=normal.Price;
            Expect(ResponseTiming.Throughput(normal)==42 && !ResponseTiming.First(normal).HasValue,"average without first letter");
            var tail=new TailDetector();
            Expect(DesktopPerformance.Markdown("Paragraph-Abc") && !DesktopPerformance.Markdown("bg-user-message") &&
                !DesktopPerformance.Markdown("group/activity-header"),"assistant blocks");
            tail.Observe("synthetic","old",80,start-freq);
            Expect(tail.Observe("synthetic","new",5,start+82*freq/100)==null,"wait for incremental text");
            var point=tail.Observe("synthetic","new",20,start+freq);
            Expect(point!=null && tail.Observe("synthetic","new",25,start+2*freq)==null,"first only");
            var paragraphs=new TailDetector();
            paragraphs.Observe("synthetic",null,0,start-freq);
            paragraphs.Observe("synthetic","one-shot",10,start+freq);
            paragraphs.Observe("synthetic","second",5,start+2*freq);
            var later=paragraphs.Observe("synthetic","second",9,start+3*freq);
            Expect(later!=null && !VisualSignal.Match(normal,later) &&
                VisualSignal.Match(Timed("later",start+freq+freq/2),later),"later paragraphs cannot replace a missed first");
            var other=Timed("other",start);
            Expect(!point.Apply(new List<UsageAttempt>{normal,other},null),"overlap");
            other.Post["agent"]="sub";
            Expect(point.Apply(new List<UsageAttempt>{normal,other},timings),"child independent");
            Expect(Math.Abs(ResponseTiming.First(normal).Value-820)<.01 && ResponseTiming.Throughput(normal)==42 &&
                normal.Price==oldPrice && normal.Total==6420 && !point.Apply(new List<UsageAttempt>{normal},timings),"820 ms capture without rebilling");
            var clone=new UsageAttempt{Pre=normal.Pre,Post=normal.Post};
            var disk=new TimingStore(home);disk.Restore(clone);
            Expect(ResponseTiming.First(clone)==820 && !File.ReadAllText(Path.Combine(home,"first-visible-v1.txt")).Contains("synthetic"),"private timing roundtrip");
            var retry=Timed("safe",start);
            retry.Pre["attempt"]=2;retry.Pre["utc"]=normal.Pre["utc"];disk.Restore(retry);
            Expect(!ResponseTiming.First(retry).HasValue,"retry isolation");
            var cancelled=Timed("cancel",start,"cancelled");
            Expect(!point.Apply(new List<UsageAttempt>{cancelled},null) && ResponseTiming.Throughput(cancelled)==null,"cancelled");
            var wrong=Timed("wrong",start);wrong.Post["thread"]="different";
            Expect(!VisualSignal.Match(wrong,point),"switch thread");
            var late=Timed("late",start);late.Post["tick"]=start+freq/2;
            Expect(!VisualSignal.Match(late,point),"late first");
            var early=Timed("early",start-2*freq);
            Expect(!VisualSignal.Match(early,point),"unobserved request start");
            var incomplete=Timed("live",start);incomplete.Post=null;
            Expect(PerformanceText(incomplete,false)[1].StartsWith("等待") && point.Apply(new List<UsageAttempt>{incomplete},null) &&
                ResponseTiming.First(incomplete)==820 && ResponseTiming.Throughput(incomplete)==null,"streaming wait and first");
            var invalid=Timed("invalid",start);invalid.Post["tick"]=start;
            Expect(ResponseTiming.Throughput(invalid)==null,"zero length");
            var history=new UsageAttempt{Post=normal.Post};
            Expect(ResponseTiming.Throughput(history)==null,"history missing hook");
            var book=new HistoryThread{Id="synthetic",Title="test",Project="model",Rows=new List<UsageAttempt>{other,normal}};
            Expect(PrimaryRow(book)==normal && Delays(book.Rows,true).Count==1 && MedianRate(book.Rows)==42,"main request and distributions");
            var report=Report(new[]{book},true).ToList();
            Expect(report[0].Length==report[1].Length && report[0].Contains("首字延迟 ms") &&
                report.Any(row=>row.Contains(820d) && row.Contains(42d)),"export measurements");
            ReadOptions(new[]{"slots=1,2,6,7","layout=0,13,100,0"});
            Expect(performance && observeFirst && slots.Length==4 && BarWidth==560,"legacy four positions");
            EnsureSlot(3);Expect(slots.SequenceEqual(new[]{1,2,6,7}),"never displace existing setting");
            var bar=CreateCapsule();bar.Resources=ControlTheme();
            Expect(FitCapsule(590)==560 && !compactBar && FitCapsule(430)==430 && compactBar,"compact");
            Expect(FitCapsule(561)>0 && compactBar && FitCapsule(572)==560 && !compactBar && FitCapsule(200)==0,"hysteresis and tray");
            foreach(double scale in new[]{1d,1.25d,1.5d,2d})
            {
                var size=new Size(FitCapsule(700),30);
                bar.Measure(size);bar.Arrange(new Rect(size));bar.UpdateLayout();
                Expect(bar.ActualHeight==30 && performancePanel.ActualWidth>150 &&
                    Math.Ceiling(bar.ActualHeight*scale)==Math.Ceiling(30*scale),"fixed height and field");
            }
            ReadOptions(new[]{"slots=1,2,6,7","layout=350,12,100,0"});
            double saved=BarWidth;
            ReadOptions(OptionLines());
            Expect(BarWidth==saved && saved==350+PerformanceWidth,"no compounded width");
            ReadOptions(new[]{"slots=1,2,6,7","performance=off","observeFirst=off"});
            Expect(!performance && !observeFirst && BarWidth==350 && slots.Length==4,"independent switch");
            ReadOptions(new[]{"layout=0,13,100,0","slots=1,2,3,0"});
            Console.WriteLine("PASS 30 DIP, four preserved slots + one performance field, first-visible correlation, 42 tok/s, 820 ms, privacy, exports and retry isolation");
        }
    }
}
