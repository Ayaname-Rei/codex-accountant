using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Generic;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private static UsageAttempt DemoCost(string thread,DateTimeOffset at,decimal? cost)
        {
            return new UsageAttempt{Post=new Record{{"thread",thread},{"utc",at.UtcDateTime.ToString("o")},
                {"model","demo-pro"},{"input",120000},{"cached",0},{"output",12000}},
                Price=cost,Reason=cost.HasValue?null:"缺少单价"};
        }
        private void CheckLocalOnlyQuota()
        {
            var now=DateTimeOffset.UtcNow;
            var five=new QuotaWindow{Id="codex/primary",Minutes=300,Reset=now.AddHours(4).ToUnixTimeSeconds(),Used=48};
            var week=new QuotaWindow{Id="codex/secondary",Minutes=10080,Reset=now.AddDays(6).ToUnixTimeSeconds(),Used=10};
            historyReady=true;
            all=new List<UsageAttempt>{DemoCost("a",now.AddMinutes(-15),12m),DemoCost("b",now.AddHours(-2),8m),
                DemoCost("unknown",now.AddMinutes(-10),null)};
            int step=0;
            foreach(string owner in new string[]{null,null,"A",null,"A",null,"B"})
            {
                quotaSample=new QuotaSample{At=now.AddMinutes(step++*4),Owner=owner};
                quotaSample.Windows.Add(five);quotaSample.Windows.Add(week);quotaTrend.Add(quotaSample);
                var h=EstimateWindow(five,quotaSample.At);var w=EstimateWindow(week,quotaSample.At);
                if(owner=="B")
                {
                    Expect(!h.Capacity.HasValue && !w.Capacity.HasValue,"detected switch despite missing identity in between");
                    continue;
                }
                Expect(h.LocalOnly==(owner==null) && h.Capacity==25 && h.Remaining==13 && w.Remaining==180 &&
                    w.Partial && w.LocalOnly==h.LocalOnly,"fresh limits without identity and same-account recovery");
                if(owner!=null)continue;
                Expect(quotaTrend.Speed(five,quotaSample.At)==null && quotaTrend.Period(week)==null,"local only cannot feed forecast");
                foreach(var window in quotaSample.Windows)
                {
                    var body=new System.Windows.Controls.StackPanel();
                    AddWindowValue(body,window,quotaSample.At,false);
                    var line=body.Children.OfType<System.Windows.Controls.DockPanel>().Single();
                    Expect(line.Children.OfType<System.Windows.Controls.TextBlock>().Count(t=>t.Text.Contains("约"))==2 &&
                        body.Children.OfType<System.Windows.Controls.TextBlock>().Any(t=>t.Text.Contains("账户未核实")),"both amounts and notice on card");
                    AddWindowValue(body,window,quotaSample.At,true);
                    Expect(body.Children.OfType<System.Windows.Controls.TextBlock>().Any(t=>t.Text.Contains("API 剩余约")),"compact local estimate");
                }
                fromDisk=true;Expect(!EstimateWindow(five,quotaSample.At).Capacity.HasValue,"no disk fallback");fromDisk=false;
                Expect(!EstimateWindow(week,quotaSample.At.AddMinutes(6)).Capacity.HasValue,"no stale fallback");
            }
            Console.WriteLine("PASS missing identity: fresh 5h + week amounts on both views, identity recovery, switch isolation");
        }
        private void CheckQuotaValues()
        {
            var now=new DateTimeOffset(2026,12,12,6,0,0,TimeSpan.Zero);
            var sample=new QuotaSample{At=now,Owner="test-owner"};
            var five=new QuotaWindow{Id="codex/primary",Minutes=300,Reset=now.AddHours(2).ToUnixTimeSeconds(),Used=25};
            var week=new QuotaWindow{Id="codex/secondary",Minutes=10080,Reset=now.AddDays(4).ToUnixTimeSeconds(),Used=40};
            sample.Windows.Add(five);sample.Windows.Add(week);
            quotaSample=sample;quotaTrend.Add(sample);historyReady=true;
            all=new List<UsageAttempt>{DemoCost("a",now.AddHours(-3),3m),DemoCost("a",now.AddMinutes(-2),2m),
                DemoCost("b",now.AddHours(-4),15m),DemoCost("outside",now.AddDays(-4),300),
                DemoCost("future",now.AddSeconds(1),500),DemoCost("external",now.AddHours(-1),100)};
            imported["external"]=new HistoryThread();
            var h=EstimateWindow(five,now);var w=EstimateWindow(week,now);
            Expect(h.Capacity==20m && h.Remaining==15m && w.Capacity==50m && w.Remaining==30m,"independent 5h / week API values and time bounds");
            Expect(EstimateWindow(five,now.AddMinutes(6)).Capacity==null,"stale quota");
            quotaFailed=true;Expect(EstimateWindow(week,now).Capacity==null,"failed refresh");quotaFailed=false;
            var foreign=new QuotaWindow{Id="other/primary",Minutes=300,Reset=five.Reset,Used=25};
            sample.Windows.Add(foreign);
            Expect(EstimateWindow(foreign,now).Capacity==null && EstimateWindow(five,now).Capacity==20,"separate quota pools");
            sample.Windows.Remove(foreign);
            var actual=DemoCost("a",now.AddMinutes(-20),500);
            actual.Post["model"]="gpt-6-sol";
            all.Add(actual);
            prices.Current=true;
            var historical=EstimateWindow(five,now);
            Expect(historical.Cost>0 && historical.Cost<500 && actual.Price==500 && actual.Basis==null,"use historical prices without modifying a trial");
            prices.Current=false;all.Remove(actual);
            fromDisk=true;Expect(!EstimateWindow(week,now).Capacity.HasValue,"unverified disk");fromDisk=false;
            five.Used=0;Expect(EstimateWindow(five,now).Capacity==null,"zero use");
            five.Used=100;Expect(EstimateWindow(five,now).Remaining==0,"exhausted");five.Used=25;
            var missing=DemoCost("missing",now.AddMinutes(-40),null);
            all.Add(missing);
            var unpriced=QuotaValue.Measure(new[]{missing},now.AddHours(-1),now,5,95,false,null);
            Expect(unpriced.Capacity==null && unpriced.Missing==1,"no fabricated price");
            var initial=EstimateWindow(five,now);
            Expect(initial.Capacity==20 && initial.Partial && initial.Count==2 && initial.Missing==1 &&
                initial.Samples==1 && EstimateWindow(week,now).Remaining==30,"initial estimate with an unpriced model");
            missing.Price=100m;missing.Uncertain=true;
            Expect(EstimateWindow(five,now).Capacity==20,"exclude uncertain even with a price");
            missing.Uncertain=false;missing.Price=1m;
            Expect(EstimateWindow(five,now).Capacity==24 && !EstimateWindow(five,now).Partial,"late pricing updates the cycle");
            historyReady=false;
            Expect(EstimateWindow(week,now).Partial && EstimateWindow(week,now).Capacity==52.5m,"existing rows while syncing");
            historyReady=true;
            books["gap"]=new HistoryThread{Id="gap",Error="retry",Updated=now.ToUnixTimeSeconds()};
            Expect(EstimateWindow(five,now).Partial && EstimateWindow(five,now).Remaining==18,"gap does not erase estimate");
            books.Remove("gap");
            five.Used=.5;
            Expect(EstimateWindow(five,now).Capacity==1200,"fractional percent");five.Used=25;
            var next=new QuotaSample{At=now.AddMinutes(4),Owner=sample.Owner};
            var nextFive=new QuotaWindow{Id=five.Id,Minutes=300,Reset=five.Reset,Used=30};
            var nextWeek=new QuotaWindow{Id=week.Id,Minutes=10080,Reset=week.Reset,Used=42};
            next.Windows.Add(nextFive);next.Windows.Add(nextWeek);
            all.RemoveAll(r=>r.Thread=="future");
            all.Add(DemoCost("a",now.AddMinutes(2),3m));
            quotaSample=next;quotaTrend.Add(next);
            var update=EstimateWindow(nextFive,next.At);
            Expect(update.Cost==9 && update.Capacity==30 && update.Remaining==21 && update.Samples==2 &&
                EstimateWindow(nextWeek,next.At).Cost==24 && EstimateWindow(nextFive,next.At).Cost==9 &&
                quotaTrend.Speed(nextFive,next.At)==null,"second snapshot updates both windows once before forecast");
            var rollover=new QuotaSample{At=now.AddHours(2),Owner=next.Owner};
            var fresh=new QuotaWindow{Id=five.Id,Minutes=300,Reset=now.AddHours(7).ToUnixTimeSeconds(),Used=0};
            rollover.Windows.Add(fresh);
            var lower=new QuotaSample{At=now.AddMinutes(5),Owner=sample.Owner};
            var rollback=new QuotaWindow{Id=five.Id,Minutes=300,Reset=five.Reset,Used=1};
            lower.Windows.Add(rollback);quotaTrend.Add(lower);quotaSample=lower;
            Expect(!EstimateWindow(rollback,lower.At).Capacity.HasValue,"same-window decrease cannot reuse prior costs");
            for(int i=1;i<=3;i++)
            {
                quotaSample=new QuotaSample{At=now.AddMinutes(6*i),Owner="different"};
                var changed=new QuotaWindow{Id=five.Id,Minutes=300,Reset=five.Reset,Used=10+i};
                quotaSample.Windows.Add(changed);quotaTrend.Add(quotaSample);
                if(i==1)Expect(EstimateWindow(changed,quotaSample.At).Capacity==null,"no mixing after account switch");
                if(i==3)
                {
                    all.Add(DemoCost("a",now.AddMinutes(10),1m));
                    var result=EstimateWindow(changed,quotaSample.At);
                    Expect(result.Recent && result.Capacity==50 && result.Remaining==43.5m,"clean interval fallback");
                }
            }
            quotaSample=new QuotaSample{At=now.AddMinutes(20),Owner="different"};
            var reset=new QuotaWindow{Id=five.Id,Minutes=300,Reset=now.AddHours(5).ToUnixTimeSeconds(),Used=3};
            quotaSample.Windows.Add(reset);quotaTrend.Add(quotaSample);
            Expect(EstimateWindow(reset,quotaSample.At).Capacity==null,"no old window carryover");
            quotaSample.Owner=null;
            Expect(!EstimateWindow(reset,quotaSample.At).Capacity.HasValue,"missing owner after abnormal reset");
            quotaSample=rollover;quotaTrend.Add(rollover);
            Expect(EstimateWindow(fresh,rollover.At).Capacity==null,"no previous reference across accounts");
            all.Add(DemoCost("a",rollover.At.AddMinutes(10),2));
            var active=new QuotaSample{At=rollover.At.AddMinutes(90),Owner=rollover.Owner};
            var recharge=new QuotaWindow{Id=fresh.Id,Minutes=300,Reset=fresh.Reset,Used=10};
            active.Windows.Add(recharge);quotaTrend.Add(active);quotaSample=active;
            Expect(EstimateWindow(recharge,active.At).Capacity==20,"stable interval beyond forecast retention");
            var clean=new QuotaSample{At=now.AddHours(7),Owner=active.Owner};
            var zero=new QuotaWindow{Id=fresh.Id,Minutes=300,Reset=now.AddHours(12).ToUnixTimeSeconds(),Used=0};
            clean.Windows.Add(zero);quotaTrend.Add(clean);quotaSample=clean;
            Expect(!EstimateWindow(zero,clean.At).Capacity.HasValue,"no reference when prior period included account switch");
            var measured=new QuotaSample{At=clean.At.AddHours(1),Owner=clean.Owner};
            var measuredWin=new QuotaWindow{Id=zero.Id,Minutes=300,Reset=zero.Reset,Used=20};
            measured.Windows.Add(measuredWin);quotaTrend.Add(measured);
            all.Add(DemoCost("a",clean.At.AddMinutes(5),5));
            var another=new QuotaSample{At=now.AddHours(12),Owner=clean.Owner};
            var empty=new QuotaWindow{Id=zero.Id,Minutes=300,Reset=now.AddHours(17).ToUnixTimeSeconds(),Used=0};
            another.Windows.Add(empty);quotaTrend.Add(another);quotaSample=another;
            var reference=EstimateWindow(empty,another.At);
            Expect(reference.Previous && reference.Remaining==25,"same-account zero uses last real cycle");
            var positive=new QuotaSample{At=another.At.AddMinutes(4),Owner=another.Owner};
            var first=new QuotaWindow{Id=zero.Id,Minutes=300,Reset=empty.Reset,Used=2};
            positive.Windows.Add(first);quotaTrend.Add(positive);quotaSample=positive;
            all.Add(DemoCost("a",another.At.AddMinutes(1),.3m));
            var after=EstimateWindow(first,positive.At);
            Expect(!after.Previous && after.Capacity==15 && after.Remaining==14.7m,"own costs replace prior cycle");
            Console.WriteLine("PASS 5h / week partial pricing, cumulative updates, coverage, isolation and clean reset");
        }
        private void CheckReview()
        {
            var day=new DateTimeOffset(2026,12,12,0,0,0,TimeSpan.FromHours(8));
            var rows=new List<UsageAttempt>();
            for(int i=0;i<88;i++)
            {
                var r=DemoCost("a",day,i==0?3.60m:.40m);
                r.Post["model"]="known";
                r.Post["input"]=i==0?3600000:400000;r.Post["output"]=0;
                rows.Add(r);
            }
            for(int i=0;i<10;i++)rows.Add(DemoCost("a",i<6?day.AddDays(-6):day,null));
            for(int i=0;i<2;i++)
            {
                var r=DemoCost("a",day,null);r.Post.Remove("cached");r.Reason="缺少用量";rows.Add(r);
            }
            var candidate=DemoCost("a",day,null);candidate.Uncertain=true;rows.Add(candidate);
            var stats=new CoverageStats(rows);
            Expect(stats.Count==100 && stats.Priced==88 && stats.Ratio=="88%" && stats.MissingRate==10 &&
                stats.MissingUsage==2 && stats.Excluded==1 && new CoverageStats(new UsageAttempt[0]).Ratio=="—","coverage groups");
            var keys=new Dictionary<string,string>{{"a","Atlas"},{"b","Other"}};
            var selected=new HashSet<UsageAttempt>(rows);
            var known=new RateRule{From="2026-01-01",Model="known",Input=1};
            var rule=new RateRule{From="2026-12-01",Model="demo-pro",Input=2,Output=10};
            var trial=prices.WithRules(new List<RateRule>{known,rule});
            Func<PricePreview> calculate=()=>PricePreview.Build(rows,selected,trial,keys,day.Date,day.Offset,CancellationToken.None);
            var p=calculate();
            Expect(p.Global.Added==10 && p.Global.Unknown==2 && p.Global.NewFees==3.60m && p.Global.Before==38.4m &&
                p.Global.After==42m && p.Monthly["Atlas"].After==42m && Level(p.Global.After,50)==80,"Atlas preview / 84%");
            Expect(rows[88].Price==null && rows[88].Basis==null && prices.Rules.Count==0,"no preview mutation");
            rule.From="2026-12-08";
            p=calculate();
            Expect(p.Global.After==39.84m && p.Global.Added==4 && p.Global.Unknown==8 && Level(p.Global.After,50)==50,"Atlas date / 79.68%");
            rows.Add(DemoCost("b",day,null));p=calculate();
            Expect(p.Global.Added==5 && p.Filter.Added==4 && p.Projects.Count==2,"other projects included in global impact");
            var plenty=Enumerable.Repeat(rows[0],10000).ToList();
            var large=PricePreview.Build(plenty,selected,trial,keys,day.Date,day.Offset,CancellationToken.None);
            Expect(large.Global.After==36000m,"10000 preview");
            bool stopped=false;
            try{PricePreview.Build(plenty,selected,trial,keys,day.Date,day.Offset,new CancellationToken(true));}
            catch(OperationCanceledException){stopped=true;}
            Expect(stopped,"cancel background work");
            var free=prices.WithRules(new List<RateRule>{new RateRule{Model="demo-pro",From="2025-01-01"}});
            Expect(free.Cost(DemoCost("a",day,null))==0,"explicit zero");
            var r1=DemoCost("a",day,null);r1.Post["model"]="gpt-6-sol";r1.Post["tier"]="unknown";
            Expect(prices.Cost(r1)==null && r1.Issue=="缺少档位价格","missing tier");
            var custom=Path.Combine(home,"table.json");
            File.WriteAllText(custom,Ledger.Json.Serialize(new {models=new {model=new {long_context=true,standard=new {input=1,output=1}}}}));
            var limited=new Prices(custom);
            r1.Post["model"]="model";r1.Post["tier"]="standard";r1.Post["cacheWrite"]=300;
            Expect(limited.Cost(r1)==null && r1.Issue=="缺缓存写入价","missing write rate");
            r1.Post["input"]=300000;
            Expect(limited.Cost(r1)==null && r1.Band.Contains("长上下文"),"long tier");
            Console.WriteLine("PASS coverage, Atlas 42.00 / 39.84, multiple projects, 10k preview, cancellation, price issues");
        }

        private void CheckProjectLimits()
        {
            string k1="codex-"+new string('A',64),k2="codex-"+new string('B',64);
            var a=new HistoryThread{Id="a",ProjectKey=k1,Project="Same"};
            var b=new HistoryThread{Id="b",ProjectKey=k2,Project="Same"};
            a.Rows.Add(DemoCost("a",DateTimeOffset.UtcNow,8m));
            b.Rows.Add(DemoCost("b",DateTimeOffset.UtcNow,7m));
            catalog=new Dictionary<string,HistoryThread>{{"a",a},{"b",b}};
            Reconcile();
            budgets[5]=10;overrides[k1]=0m;overrides[k2]=8m;
            var lines=OptionLines();ReadOptions(lines);
            Expect(LimitFor(k1)==0 && LimitFor(k2)==8 && projectFees[k1]==8 && projectFees[k2]==7 &&
                projectNames[k1]!=projectNames[k2],"same-name budgets and settings roundtrip");
            var alerts=BudgetEvents(books["a"]);
            Expect(alerts.Count==1 && alerts.First().Contains("80%"),"background project highest threshold only");
            receipts.Clear();LoadBudgetHistory();
            Expect(BudgetEvents(null).Count==0 && !File.ReadAllText(ReceiptPath).Contains("Same"),"restart suppression");
            overrides.Remove(k1);Expect(LimitFor(k1)==10 && BudgetEvents(null).Count==1,"inherit");
            ReadOptions(new[]{"budgets=0,0,0,0,0,10,0"});
            Expect(overrides.Count==0 && LimitFor(k2)==10,"legacy options");
            var first=new DateTime(2026,11,30);
            Expect(BudgetCrossed("5|nov|k",10,80,first) && !BudgetCrossed("5|nov|k",10,50,first)
                && BudgetCrossed("5|dec|k",10,50,first.AddDays(1)),"new month independent receipts");
            var rate=new RateRule{Model="demo-pro",Input=2,Output=10,From="2000-01-01"};
            var next=new List<RateRule>{rate};
            var original=SynchronizationContext.Current;
            var dispatcher=System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                StartPreview(new List<RateRule>(),"cancelled",false);
                ClearDraft();
                StartPreview(next,"test",false);
                var timer=System.Diagnostics.Stopwatch.StartNew();
                while(previewJob!=null && timer.ElapsedMilliseconds<5000)
                {
                    var frame=new System.Windows.Threading.DispatcherFrame();
                    dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,new Action(()=>frame.Continue=false));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }
                Expect(preview!=null && Fresh(preview) && preview.Global.After==.72m && Estimate(all)==15m,"async preview after cancellation");
            }
            finally{SynchronizationContext.SetSynchronizationContext(original);}
            var p=preview;
            preview=p;ResetTotals();ConfirmPrice(p,true);
            Expect(!File.Exists(PricePath),"stale preview");
            p.Revision=revision;p.Global.Lost=1;ConfirmPrice(p,false);
            Expect(!File.Exists(PricePath),"lost price guard");
            ConfirmPrice(p,true);
            Expect(File.Exists(PricePath) && prices.Rules.Count==1 && Estimate(all)==.72m && undoRules.Count==0,"save rules");
            Expect(Prices.ReadRules(Directory.GetFiles(Path.Combine(home,"Backups"),"*.json").Single()).Count==0,"empty backup");
            ApplyPrices(undoRules,false,true,true);
            Expect(prices.Rules.Count==0 && Estimate(all)==null && undoRules==null,"undo");
            using(var locked=File.Open(PricePath,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                bool failed=false;try{ApplyPrices(next,false,true);}catch(IOException){failed=true;}
                Expect(failed && prices.Rules.Count==0,"locked file preserves active prices");
            }
            File.WriteAllText(PricePath,"[ ]");
            bool conflict=false;try{CommitRules(next,false);}catch(IOException){conflict=true;}
            Expect(conflict && prices.Rules.Count==0 && File.ReadAllText(PricePath)=="[ ]","external price change");
            Console.WriteLine("PASS project overrides, background alerts, restart, stale and loss guards, backups, undo, I/O conflicts");
        }
    }
}
