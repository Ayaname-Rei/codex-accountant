using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private static readonly string[] Ranges={"今天","昨天","近 7 天","近 30 天","本周","本月","全部","自定义"};
        private static readonly string[] RankTypes={"项目","模型","对话","子代理"};
        private static readonly string[] Alerts={"全部请求","高费用","低缓存","失败","重试","缺少单价","疑似重复","全部异常","缺少用量"};
        private static readonly string[] Orders={"时间倒序","费用最高","耗时最长","Token 最多"};
        private static DateTime Today {get{return DateTimeOffset.UtcNow.ToOffset(DisplayZone).Date;}}
        private static DateTime Local(UsageAttempt r){return r.Time.ToOffset(DisplayZone).DateTime;}
        private DateTime customStart=Today.AddDays(-6), customEnd=Today;
        private int range=2, bucket=1, chartKind, rankType, rankPage, anomaly, callOrder;
        private bool taskScope;
        private string globalProject="全部项目", rangeError, drill;
        private Func<UsageAttempt,bool> drillFilter;
        private List<UsageAttempt> all=new List<UsageAttempt>();
        private decimal? todayFee;
        private DateTime totalsDate;
        private void ResetTotals()
        {
            // Each thread contributes its own rows once. Never flatten its descendants again here.
            revision++;
            all=books.Values.SelectMany(b=>b.Rows).Where(r=>r.Post!=null).ToList();
            totalsDate=Today;
            ComputeBudgets();
            recentBook=null;
            todayFee=Estimate(all.Where(r=>Local(r).Date==totalsDate).ToList());
        }
        private static DateTime StartOfWeek(DateTime d){return d.Date.AddDays(-((int)d.DayOfWeek+6)%7);}
        private static DateTime Bucket(DateTime d,int grain)
        {
            switch(grain)
            {
                case 0:return d.Date.AddHours(d.Hour);
                case 1:return d.Date;
                case 2:return StartOfWeek(d);
                default:return new DateTime(d.Year,d.Month,1);
            }
        }
        private static DateTime Advance(DateTime d,int grain)
        {
            switch(grain){case 0:return d.AddHours(1);case 1:return d.AddDays(1);case 2:return d.AddDays(7);default:return d.AddMonths(1);}
        }
        private void Bounds(out DateTime start,out DateTime end)
        {
            DateTime today=Today;
            start=new[]{today,today.AddDays(-1),today.AddDays(-6),today.AddDays(-29),StartOfWeek(today),Bucket(today,3),DateTime.MinValue,customStart}[range];
            end=range==1?today:range==7?customEnd.AddDays(1):today.AddDays(1);
        }
        private string ProjectOf(UsageAttempt r){var b=Book(r.Thread);return b==null?r.Project:b.Project;}
        private string TitleOf(UsageAttempt r){var b=Book(r.Thread);return b==null?r.Thread:b.Title;}
        private List<UsageAttempt> GlobalRows()
        {
            DateTime start,end;Bounds(out start,out end);
            return all.Where(r=>(globalProject=="全部项目" || ProjectOf(r)==globalProject) &&
                Local(r)>=start && Local(r)<end).ToList();
        }
        private string RangeLabel()
        {
            DateTime start,end;Bounds(out start,out end);
            return (range==6?"全部历史":start.ToString("yyyy-MM-dd",Format)+" 至 "+end.AddDays(-1).ToString("yyyy-MM-dd",Format))+"  ·  "+Zone;
        }
        private void Drill(string title,Func<UsageAttempt,bool> filter,int alert,bool review=false)
        {
            reviewDrill=review;
            drill=title;drillFilter=filter;callsPage=0;anomaly=alert;agent="全部";callOrder=0;
            selectedCall=openTurn=null;byTurn=false;
            tabs.SelectedIndex=3;
            ((ScrollViewer)((TabItem)tabs.Items[3]).Content).ScrollToHome();
            Refresh();
        }
        private bool IsAlert(UsageAttempt r,int type)
        {
            switch(type)
            {
                case 1:return r.Price>=highFee;
                case 2:return !r.Uncertain && r.Input>=minInput && r.ValidSplit && r.Cached<r.Input*(lowCache/100m);
                case 3:return r.Status=="失败";
                case 4:return Ledger.Number(r.Post??r.Pre,"attempt")>1;
                case 5:return r.Reason=="缺少单价";
                case 6:return r.Uncertain;
                case 8:return r.Post!=null && r.Reason=="缺少用量";
                case 7:return IsAlert(r,8) || Enumerable.Range(1,6).Any(i=>IsAlert(r,i));
                default:return true;
            }
        }
        private StackPanel Dashboard()
        {
            drill=null;
            var view=View();
            var selectors=Horizontal();
            selectors.Children.Add(MenuChoice(globalProject,new[]{"全部项目"}.Concat(books.Values.Select(b=>b.Project).Distinct().OrderBy(p=>p)),
                p=>{globalProject=p;rankPage=0;Refresh();}));
            var reports=Segments(new[]{"概览","周报","月报"},overview,i=>{overview=i;Refresh();});
            if(overview!=0)
            {
                view.Children.Add(Pair(selectors,reports));
                PeriodReport(view,overview==2);
                return view;
            }
            selectors.Children.Add(MenuChoice(Ranges[range],Ranges,r=>{range=Array.IndexOf(Ranges,r);rankPage=0;bucket=range<2?0:range==6?3:1;rangeError=null;Refresh();}));
            selectors.Children.Add(reports);
            view.Children.Add(Pair(Truncated(RangeLabel(),13,Muted),selectors));
            if(range==7)
            {
                var fields=Horizontal();
                var a=Entry(customStart.ToString("yyyy-MM-dd",Format),118);
                var b=Entry(customEnd.ToString("yyyy-MM-dd",Format),118);
                fields.Children.Add(a);fields.Children.Add(Text(" 至  ",13,Muted));fields.Children.Add(b);
                var apply=Action("应用日期",true);
                apply.Click+=(s,e)=>{
                    DateTime l,h;
                    if(!DateTime.TryParseExact(a.Text.Trim(),"yyyy-MM-dd",Format,DateTimeStyles.None,out l) ||
                        !DateTime.TryParseExact(b.Text.Trim(),"yyyy-MM-dd",Format,DateTimeStyles.None,out h) || h<l || l.Year<1970 || h.Year>2100)
                        rangeError="请按 yyyy-MM-dd 填写起止日期，范围 1970–2100。";
                    else{customStart=l;customEnd=h;rangeError=null;rankPage=0;}
                    Refresh();
                };
                fields.Children.Add(apply);
                view.Children.Add(Pair(fields,Text(rangeError??"包含起止日期",12,rangeError==null?Muted:Warm)));
            }
            var rows=GlobalRows();
            var top=new StackPanel();
            var grid=new UniformGrid{Columns=4};
            var known=rows.Where(r=>r.Price.HasValue).ToList();
            var fees=Estimate(known);
            var audit=new CoverageStats(rows);
            foreach(var metric in new[]{Metric(audit.Label+"  ·  "+(cny?"CNY":"USD"),Cost(fees),Mint,24),Metric("累计 Token",Num(Sum(rows,r=>r.Total)),Ink,23),
                Metric("已结束请求",Num(audit.Count),Accent,23),Metric("缓存净节省",Cost(known.Count==0?(decimal?)null:known.Sum(r=>r.NetSaved)),Violet,22)})
                grid.Children.Add(SelectLine(metric,false,()=>Drill(Ranges[range],r=>true,0)));
            top.Children.Add(grid);
            var shortcuts=new UniformGrid{Columns=3,Margin=new Thickness(0,12,0,0)};
            var today=Today;
            foreach(int span in new[]{0,4,5})
            {
                var since=span==0?today:span==4?StartOfWeek(today):Bucket(today,3);
                var subset=all.Where(r=>(globalProject=="全部项目" || ProjectOf(r)==globalProject) &&
                    Local(r)>=since && Local(r)<today.AddDays(1)).ToList();
                string amount=Cost(Estimate(subset));
                var line=Truncated(Ranges[span]+"   "+amount+"   /   "+Num(Sum(subset,r=>r.Total))+" Token",12,span==range?Mint:Muted);
                shortcuts.Children.Add(SelectLine(line,false,()=>{range=span;bucket=span==0?0:1;rankPage=0;Refresh();}));
            }
            top.Children.Add(shortcuts);
            var alerts=Action("异常 "+rows.Count(r=>IsAlert(r,7))+" 次   ›",false);
            alerts.Click+=(s,e)=>Drill("异常请求",r=>true,7);
            var controls=Horizontal();
            controls.Children.Add(alerts);
            controls.Children.Add(Link("账单核对  ›",OpenReview,true));
            top.Children.Add(Pair(Truncated("已计价 "+audit.Priced+" / "+audit.Count+" 次   ·   "+audit.Ratio+
                "     缺价 "+audit.MissingRate+"   缺用量 "+audit.MissingUsage+"   排除 "+audit.Excluded,12,Muted),controls,8));
            var hero=Card(top);hero.Background=CapsuleBackground(false);hero.BorderBrush=Brush("#344D77");view.Children.Add(hero);
            view.Children.Add(TrendPanel(rows,chartKind,bucket,true));
            view.Children.Add(Rankings(rows.Where(r=>!r.Uncertain).ToList()));
            var list=rows.GroupBy(r=>r.Thread).Select(g=>new HistoryThread{Id=g.Key,Title=TitleOf(g.First()),Project=ProjectOf(g.First()),Rows=g.ToList()}).ToList();
            view.Children.Add(Pair(Text("仅含有时间的请求明细，金额按已定价部分合计。",12,Muted),ExportButtons(list,true,RangeLabel()),10));
            view.Children.Add(Note(exportNotice??syncLabel,Muted));
            return view;
        }
        private FrameworkElement Rankings(List<UsageAttempt> rows)
        {
            var body=new StackPanel();
            int by=rankType;
            Func<UsageAttempt,string> key=r=>by==0?ProjectOf(r):by==1?r.Model:r.Thread;
            var groups=rows.Where(r=>rankType!=3||r.Agent=="子代理").GroupBy(key)
                .Select(g=>new {g.Key,Name=rankType<2?g.Key:TitleOf(g.First())+"  ·  "+g.Key.Substring(Math.Max(0,g.Key.Length-8)),
                    Fee=Estimate(g),Count=g.Count(),Tokens=Sum(g,r=>r.Total)}).OrderByDescending(g=>g.Fee).ThenByDescending(g=>g.Tokens).ToList();
            int pages=Math.Max(1,(groups.Count+3)/4);
            rankPage=Math.Min(rankPage,pages-1);
            body.Children.Add(Pair(Strong("费用排行   /   "+groups.Count+" 项",14,Ink),
                Segments(RankTypes,rankType,i=>{rankType=i;rankPage=0;Refresh();})));
            int n=rankPage*4;
            foreach(var g in groups.Skip(n).Take(4))
            {
                var row=new Grid{Height=34};
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(2,GridUnitType.Star)});
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                row.Children.Add(Truncated((++n).ToString("00",Format)+"    "+g.Name,13,Ink));
                var qty=Right(Truncated(g.Count+" 次   ·   "+Num(g.Tokens)+" Token",12,Muted));Grid.SetColumn(qty,1);row.Children.Add(qty);
                var amt=Right(Value(Cost(g.Fee)+"   ›",14,Mint));Grid.SetColumn(amt,2);row.Children.Add(amt);
                body.Children.Add(SelectLine(row,false,()=>Drill(g.Name,r=>key(r)==g.Key && (by!=3||r.Agent=="子代理"),0)));
            }
            if(groups.Count==0)body.Children.Add(Note("所选范围暂无可列出的请求。",Muted));
            if(pages>1)body.Children.Add(Pager(rankPage,pages,i=>{rankPage=i;Refresh();}));
            return Card(body);
        }
        private FrameworkElement TrendPanel(List<UsageAttempt> rows,int kind,int grain,bool interactive)
        {
            var body=new StackPanel();
            if(interactive)
            {
                var bar=Horizontal();
                bar.Children.Add(Segments(new[]{"费用","Token","缓存率"},kind,i=>{chartKind=i;Refresh();}));
                bar.Children.Add(MenuChoice(new[]{"每小时","每日","每周","每月"}[grain],new[]{"每小时","每日","每周","每月"},
                    s=>{bucket=Array.IndexOf(new[]{"每小时","每日","每周","每月"},s);Refresh();}));
                body.Children.Add(Pair(Strong("消耗趋势",14,Ink),bar));
            }
            else body.Children.Add(Heading("缓存命中率趋势"));
            if(rows.Count==0)body.Children.Add(Note("所选范围没有用量明细。",Muted));
            else
            {
                var groups=rows.GroupBy(r=>Bucket(Local(r),grain)).ToDictionary(g=>g.Key,g=>g.ToList());
                DateTime start=groups.Keys.Min(),end=groups.Keys.Max();
                if(interactive && range!=6)
                {
                    DateTime a,b;Bounds(out a,out b);
                    start=Bucket(a,grain);end=Bucket(b.AddTicks(-1),grain);
                }
                // Bound the number of interactive columns, preserving the entire selected interval.
                int count=grain==0?(int)(end-start).TotalHours+1:grain==1?(end-start).Days+1:grain==2?(end-start).Days/7+1:(end.Year-start.Year)*12+end.Month-start.Month+1;
                int stride=Math.Max(1,(count+89)/90);
                var cells=new List<Tuple<DateTime,DateTime,double?,string>>();
                string fmt=grain==0?"MM-dd HH:mm":grain==3?"yyyy-MM":"yyyy-MM-dd";
                for(DateTime d=start;d<=end;)
                {
                    var first=d;
                    var slice=new List<UsageAttempt>();
                    for(int i=0;i<stride && d<=end;i++,d=Advance(d,grain))
                    {
                        List<UsageAttempt> part;
                        if(groups.TryGetValue(d,out part))slice.AddRange(part);
                    }
                    var fee=Estimate(slice);
                    long input=slice.Where(r=>r.ValidSplit && !r.Uncertain).Sum(r=>r.Input??0);
                    var tokens=Sum(slice,r=>r.Total);
                    double? value=kind==0?(double?)fee:kind==1?(double?)tokens:input>0?(double?)(100d*slice.Where(r=>r.ValidSplit && !r.Uncertain).Sum(r=>r.Cached??0)/input):null;
                    string label=kind==0?Cost(fee):kind==1?Num(tokens)+" Token":value.HasValue?value.Value.ToString("0.#",Format)+"%":"—";
                    cells.Add(Tuple.Create(first,d,value,first.ToString(fmt,Format)+"  ·  "+label+"  ·  "+slice.Count+" 次"));
                }
                var chart=new UniformGrid{Rows=1,Height=94,Margin=new Thickness(0,10,0,6)};
                double max=kind==2?100:Math.Max(0.0000001,cells.Max(c=>c.Item3)??0);
                foreach(var cell in cells)
                {
                    var column=new Grid{Height=94,Background=Brushes.Transparent,Margin=new Thickness(cells.Count<20?4:1,0,cells.Count<20?4:1,0)};
                    double height=cell.Item3>0?Math.Max(3,(cells.Count<=8?69:92)*cell.Item3.Value/max):2;
                    if(cells.Count<=8 && cell.Item3.HasValue)
                    {
                        var value=Truncated(kind==0?ShortCost((decimal)cell.Item3.Value):kind==1?Num((long)cell.Item3.Value):cell.Item3.Value.ToString("0.#",Format)+"%",11,Muted);
                        value.VerticalAlignment=VerticalAlignment.Bottom;
                        value.HorizontalAlignment=HorizontalAlignment.Center;
                        value.Margin=new Thickness(0,0,0,height+4);
                        column.Children.Add(value);
                    }
                    column.Children.Add(new Border{CornerRadius=new CornerRadius(3,3,0,0),VerticalAlignment=VerticalAlignment.Bottom,
                        Height=height,MaxWidth=72,Background=!cell.Item3.HasValue?Track:kind==0?Mint:kind==1?Accent:Violet});
                    var hit=SelectLine(column,false,()=>{if(interactive)Drill(cell.Item4,r=>Local(r)>=cell.Item1 && Local(r)<cell.Item2,0);});
                    hit.ToolTip=cell.Item4;hit.Focusable=interactive;
                    chart.Children.Add(hit);
                }
                body.Children.Add(chart);
                body.Children.Add(Pair(Text(start.ToString(fmt,Format)+(stride>1?"   ·   每柱合并 "+stride+" 个周期":""),12,Muted),Text(end.ToString(fmt,Format),12,Muted)));
            }
            var card=Card(body);card.Margin=new Thickness(0,10,0,10);return card;
        }
    }
}
