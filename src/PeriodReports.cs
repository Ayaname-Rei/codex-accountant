using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private int overview,heat;
        private static readonly string[] HeatMetrics={"费用","Token","请求","活跃分钟","缓存净节省"};
        private double? HeatValue(List<UsageAttempt> rows)
        {
            switch(heat)
            {
                case 0:return (double?)Estimate(rows);
                case 1:return Sum(rows,r=>r.Total);
                case 2:return rows.Count(r=>!r.Uncertain);
                case 3:return rows.Select(r=>r.Time.ToUnixTimeSeconds()/60).Distinct().Count();
                default:return rows.Any(r=>r.Price.HasValue)?(double?)rows.Sum(r=>r.NetSaved):null;
            }
        }
        private void Calendar(StackPanel v,List<UsageAttempt> source)
        {
            var body=new StackPanel();
            var first=Today.AddDays(-364);
            var monday=StartOfWeek(first);
            var data=source.Where(x=>Local(x).Date>=first && Local(x).Date<=Today)
                .GroupBy(x=>Local(x).Date).ToDictionary(g=>g.Key,g=>HeatValue(g.ToList()));
            double peak=Math.Max(.000001,data.Values.Where(x=>x.HasValue).DefaultIfEmpty(0).Max().Value);
            body.Children.Add(Pair(Strong("最近一年   /   "+data.Count+" 个活跃日",15,Ink),Segments(HeatMetrics,heat,i=>{heat=i;Refresh();})));
            var cells=new UniformGrid{Columns=54,Rows=8,Height=128,Margin=new Thickness(0,10,0,6)};
            var shades=new[]{Track,Brush("#24494D"),Brush("#286D6B"),Brush("#37A798"),Mint};
            for(int day=-1;day<7;day++)
            {
                cells.Children.Add(Text(day==-1?"":"一二三四五六日"[day].ToString(),10,Muted));
                for(int week=0;week<53;week++)
                {
                    var date=monday.AddDays(7*week+day);
                    if(day<0)
                    {
                        var d=date.AddDays(1);
                        cells.Children.Add(Text(d.Day<=7?d.Month.ToString(Format):"",10,Muted));
                        continue;
                    }
                    if(date<first || date>Today){cells.Children.Add(new Border());continue;}
                    double? value;
                    bool active=data.TryGetValue(date,out value);
                    int shade=value>0?Math.Min(4,1+(int)(Math.Sqrt(value.Value/peak)*3.99)):0;
                    string title=date.ToString("yyyy-MM-dd",Format);
                    string label=!active?"无请求":!value.HasValue?"缺少数据":heat==0 || heat==4?Money((decimal)value.Value):value.Value.ToString("N0",Format);
                    var cell=new Border{Background=shades[shade],Margin=new Thickness(1.4),CornerRadius=new CornerRadius(2.5),
                        ToolTip=title+"   "+HeatMetrics[heat]+"  "+label,Cursor=System.Windows.Input.Cursors.Hand};
                    cell.MouseLeftButtonUp+=(s,e)=>{
                        range=7;customStart=customEnd=date;bucket=0;rankPage=0;overview=0;
                        Drill(title,r=>true,0);
                    };
                    cells.Children.Add(cell);
                }
            }
            body.Children.Add(cells);
            body.Children.Add(Note("颜色越亮，用量越高。点击某天查看请求。活跃分钟按有请求结束的分钟去重。",Muted));
            v.Children.Add(Block(body));
        }
        private void PeriodReport(StackPanel v,bool monthly)
        {
            var source=all.Where(x=>globalProject=="全部项目" || ProjectOf(x)==globalProject).ToList();
            DateTime start=monthly?Bucket(Today,3):StartOfWeek(Today);
            DateTime prior=monthly?start.AddMonths(-1):start.AddDays(-7);
            DateTime end=Today.AddDays(1);
            DateTime until=prior.AddDays(Math.Min((end-start).Days,(start-prior).Days));
            var now=source.Where(x=>Local(x)>=start && Local(x)<end).ToList();
            var then=source.Where(x=>Local(x)>=prior && Local(x)<until).ToList();
            var report=new List<object[]>();
            var body=new StackPanel();
            Func<DateTime,DateTime,string> label=(a,b)=>a.ToString("MM-dd",Format)+" – "+b.AddDays(-1).ToString("MM-dd",Format);
            string scope=(monthly?"月报":"周报")+" "+start.ToString("yyyy-MM-dd",Format)+" 至 "+Today.ToString("yyyy-MM-dd",Format)+"  "+Zone;
            report.Add(new object[]{"对比区间",prior.ToString("yyyy-MM-dd",Format)+" 至 "+until.AddDays(-1).ToString("yyyy-MM-dd",Format)});
            Action<string,string,string,string,bool> line=(name,a,b,c,header)=>{
                var row=new UniformGrid{Columns=4,Margin=new Thickness(0,5,0,5)};
                row.Children.Add(Text(name,13,header?Muted:Ink));
                row.Children.Add(Value(a,14,header?Muted:Mint));
                row.Children.Add(Value(b,14,Muted));
                row.Children.Add(Value(c,14,header?Muted:Accent));
                body.Children.Add(row);
                if(!header)report.Add(new object[]{name+" · 本期 / 上期 / 变化",a+" / "+b+" / "+c});
            };
            Func<double?,double?,string> change=(a,b)=>b>0 && a.HasValue?((a.Value/b.Value-1)*100).ToString("+0.#;-0.#;0",Format)+"%":"—";
            Func<List<UsageAttempt>,decimal?> average=list=>list.Average(r=>r.Price);
            var currentFee=Estimate(now);var previousFee=Estimate(then);
            line(monthly?"月度对比":"每周对比",label(start,end),label(prior,until),"变化",true);
            line("API 估值",Cost(currentFee),Cost(previousFee),change((double?)currentFee,(double?)previousFee),false);
            var aTokens=Sum(now,x=>x.Total);var bTokens=Sum(then,x=>x.Total);
            line("Token",Num(aTokens),Num(bTokens),change(aTokens,bTokens),false);
            var audit=new CoverageStats(now);var previousAudit=new CoverageStats(then);
            line("请求数",Num(audit.Count),Num(previousAudit.Count),change(audit.Count,previousAudit.Count),false);
            line("请求计价率",audit.Ratio,previousAudit.Ratio,"—",false);
            var cache=Cache(now);var old=Cache(then);
            line("缓存命中率",Percent(cache),Percent(old),cache.HasValue && old.HasValue?(cache.Value-old.Value).ToString("+0.#;-0.#;0",Format)+" 个百分点":"—",false);
            line("每次已计价均值",Cost(average(now)),Cost(average(then)),change((double?)average(now),(double?)average(then)),false);
            var groups=now.GroupBy(x=>x.Thread).Select(g=>new HistoryThread{Id=g.Key,Rows=g.ToList(),Title=TitleOf(g.First()),Project=ProjectOf(g.First())}).ToList();
            var top=now.Where(x=>x.Price.HasValue).GroupBy(x=>x.Thread).OrderByDescending(g=>Estimate(g)).FirstOrDefault();
            var busiest=now.GroupBy(x=>Local(x).Hour).OrderByDescending(g=>g.Count()).FirstOrDefault();
            var popular=now.GroupBy(x=>x.Model).OrderByDescending(g=>g.Count()).FirstOrDefault();
            var before=then.GroupBy(ProjectOf).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Price??0));
            var growth=now.GroupBy(ProjectOf).Select(g=>new{Name=g.Key,Delta=g.Sum(x=>x.Price??0)-(before.ContainsKey(g.Key)?before[g.Key]:0)}).OrderByDescending(g=>g.Delta).FirstOrDefault();
            if(top!=null)report.Add(new object[]{"最高费用对话",(redact?"已脱敏":TitleOf(top.First()))+"  "+Cost(Estimate(top))});
            if(popular!=null)report.Add(new object[]{"调用最多的模型",popular.Key+"  "+popular.Count()+" 次"});
            if(busiest!=null)report.Add(new object[]{"最活跃时段",busiest.Key+" 时  "+busiest.Count()+" 次"});
            if(growth!=null && growth.Delta>0)report.Add(new object[]{"估值增幅最大项目",(redact?"已脱敏":growth.Name)+"  +"+Money(growth.Delta)});
            if(monthly && Today.Day>=4 && now.Count>0 && now.All(x=>x.Price.HasValue))
            {
                var days=(decimal)(DateTimeOffset.UtcNow.ToOffset(DisplayZone).DateTime-start).TotalDays;
                report.Add(new object[]{"按日均外推全月",Cost(currentFee*DateTime.DaysInMonth(Today.Year,Today.Month)/days)});
            }
            body.Children.Add(Note("本期包含今天截至此刻的请求，对比上期相应日期的整天。金额仅合计已计价部分。",Muted));
            body.Children.Add(Pair(Truncated(scope,13,Ink),ExportButtons(groups,true,scope,report),6));
            v.Children.Add(Block(body));
            var highlights=Section("使用概况");
            foreach(var row in report.Skip(6))
                highlights.Children.Add(Pair(Text((string)row[0],13,Muted),Truncated((string)row[1],13,Ink),5));
            if(now.Count==0)highlights.Children.Add(Note("本期没有可用的请求。",Muted));
            v.Children.Add(Block(highlights));
            Calendar(v,source);
        }
    }
}
