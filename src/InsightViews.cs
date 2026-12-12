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
        private int insight,minutes=5,treePage;
        private string treeRoot;
        private readonly HashSet<string> folded=new HashSet<string>();
        private static Button Link(string title,Action click,bool primary=false)
        {
            var button=Action(title,primary);
            button.Margin=new Thickness(4,0,0,0);
            button.Click+=(s,e)=>click();
            return button;
        }
        private static Border Block(UIElement body)
        {
            var result=Card(body);
            result.Margin=new Thickness(0,10,0,0);
            return result;
        }
        private void Inspect(int page)
        {
            insight=page;
            tabs.SelectedIndex=7;
            ((ScrollViewer)((TabItem)tabs.Items[7]).Content).ScrollToHome();
            Refresh();
        }
        private void Details(int kind)
        {
            agent="全部";drill=null;selectedCall=openTurn=null;byTurn=false;
            callsPage=callOrder=0;anomaly=kind;tabs.SelectedIndex=3;Refresh();
        }
        private StackPanel Insights()
        {
            var v=View();
            var b=SelectedBook;
            v.Children.Add(Pair(Truncated(insight==3 && reviewGlobal?"全局账单核对":b==null?"等待选择对话":b.Title,15,Ink),
                Segments(new[]{"消耗分析","任务树","性能时间线","账单核对"},insight,Inspect)));
            if(insight==3)
            {
                v.Children.Add(Pair(Text("核对范围",13,Muted),Segments(new[]{"当前对话","筛选范围"},reviewGlobal?1:0,i=>{reviewGlobal=i==1;reviewPage=0;Refresh();}),10));
                if(reviewGlobal){RangeAudit(v);return v;}
            }
            if(b==null)
            {
                v.Children.Add(Block(Pair(Note(EmptyHint(),Muted),Link("选择历史对话",()=>tabs.SelectedIndex=4))));
                return v;
            }
            if(insight==1){TaskTree(v,b);return v;}
            if(insight==2){Timeline(v,b);return v;}
            if(insight==3){Audit(v,b);return v;}
            var now=DateTimeOffset.UtcNow;
            var speed=Flow.Read(b.Rows,now,minutes);
            var flow=new StackPanel();
            flow.Children.Add(Pair(Strong("消耗速度   /   当前对话",14,Ink),
                Segments(new[]{"近 5 分钟","近 30 分钟"},minutes==5?0:1,i=>{minutes=i==0?5:30;Refresh();})));
            var grid=new UniformGrid{Columns=4,Margin=new Thickness(0,9,0,4)};
            grid.Children.Add(Metric("Token / 分钟",speed.Tokens.HasValue?speed.Tokens.Value.ToString("N0",Format):"—",Mint,21));
            grid.Children.Add(Metric("API 估值 / 分钟",Cost(speed.Fee),Ink,19));
            grid.Children.Add(Metric("按此速度每小时",speed.Hour.HasValue?Cost(speed.Hour):"样本不足",Accent,19));
            grid.Children.Add(Metric("已计价 / 窗口内请求",speed.Priced+" / "+speed.Count,Violet,21));
            flow.Children.Add(grid);
            flow.Children.Add(Note("以整个窗口为分母。至少 3 次请求、跨度 2 分钟且全部已计价才外推小时费用。",Muted));
            v.Children.Add(Block(flow));
            v.Children.Add(ContextCard(b));
            var notes=Diagnose(b,now);
            var analysis=new StackPanel();
            analysis.Children.Add(Pair(Strong("消耗诊断   /   "+notes.Count+" 项提示",14,Ink),Link("查看异常请求",()=>Details(7))));
            if(notes.Count==0)analysis.Children.Add(Note("当前样本尚未触发诊断规则。",Muted));
            foreach(string note in notes)analysis.Children.Add(Note("•  "+note,Warm));
            v.Children.Add(Block(analysis));
            v.Children.Add(BudgetCard(b));
            return v;
        }
        private FrameworkElement ContextCard(HistoryThread b)
        {
            var body=new StackPanel();
            var sample=WindowSample.Latest(b);
            var compactions=b.Samples.Where(x=>x.Compact).ToList();
            var compact=compactions.LastOrDefault();
            body.Children.Add(Pair(Strong("上下文窗口   /   最近快照估算",14,Ink),Text("压缩记录  "+compactions.Count+" 次",12,Muted)));
            if(sample==null)body.Children.Add(Note("缺少匹配当前请求的上下文快照，等待下一次计量。",Muted));
            else
            {
                var tint=sample.Level>0?Warm:Mint;
                var grid=new UniformGrid{Columns=4,Margin=new Thickness(0,10,0,5)};
                grid.Children.Add(Metric("占用估计",Percent(sample.Percent),tint,21));
                grid.Children.Add(Metric("最近用量 / 上限",Num(sample.Used)+" / "+Num(sample.Limit),Ink,18));
                grid.Children.Add(Metric("剩余 Token",Num(sample.Limit.HasValue?(long?)Math.Max(0,sample.Limit.Value-sample.Used.Value):null),Accent,19));
                var left=WindowSample.Turns(b.Samples);
                grid.Children.Add(Metric("按近期增量可再请求",left.HasValue?"约 "+left+" 次":"样本不足",Violet,18));
                body.Children.Add(grid);
                if(sample.Percent.HasValue)body.Children.Add(new ProgressBar{Maximum=100,Value=Math.Min(100,sample.Percent.Value),Foreground=tint,Background=Track,Height=4});
                body.Children.Add(Note("快照 "+Clock(sample)+"   ·   仅用最近一次用量估算，未报告上限时留空。连续增长 4 个样本后预测。",Muted));
            }
            if(b.Samples.Count>=2)
            {
                var trace=new UniformGrid{Rows=1,Height=40};
                var points=b.Samples.Skip(Math.Max(0,b.Samples.Count-48)).ToList();
                double max=Math.Max(1,points.Max(x=>(double)(x.Used??0)));
                foreach(var x in points)
                    trace.Children.Add(new Border{Background=x.Compact?Warm:Accent,Height=x.Compact?38:Math.Max(2,36*(x.Used??0)/max),
                        Opacity=x.Compact?1:.75,VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(1),
                        ToolTip=Clock(x)+" · "+(x.Compact?"压缩":Num(x.Used)+" Token")});
                body.Children.Add(trace);
            }
            if(compact!=null)
            {
                var prior=b.Samples.LastOrDefault(x=>x.Stamp<compact.Stamp);
                var after=b.Samples.FirstOrDefault(x=>x.Stamp>compact.Stamp);
                body.Children.Add(Note("最近压缩  "+Clock(compact)+"    相邻快照  "+Num(prior==null?null:prior.Used)+" → "+Num(after==null?null:after.Used)+" Token",Warm));
            }
            return Block(body);
        }
        private static string Clock(WindowSample s){return DateTimeOffset.FromUnixTimeMilliseconds(s.Stamp).ToOffset(DisplayZone).ToString("MM-dd HH:mm:ss",Format);}
        private FrameworkElement BudgetCard(HistoryThread b)
        {
            var body=new StackPanel();
            body.Children.Add(Pair(Strong("费用预算   /   API 估值",14,Ink),Link("设置预算",()=>Configure(1))));
            var amounts=Amounts(b);
            for(int i=0;i<budgets.Length;i++)
            {
                var limit=i==5?LimitFor(ProjectId(b)):budgets[i];
                if(limit<=0)continue;
                var tint=Level(amounts[i],limit)>=80?Warm:Mint;
                body.Children.Add(Pair(Text(i==5?"本项目 / 月":BudgetNames[i],13,Ink),Text(Cost(amounts[i])+" / "+Money(limit)+"    "+Percent((double?)(100*amounts[i]/limit)),13,tint),6));
            }
            body.Children.Add(Note("按已计价部分统计。全局日期预算包含所有项目，项目预算按当前项目统计。只提醒，不中断任务。",Muted));
            return Block(body);
        }
        private void TaskTree(StackPanel v,HistoryThread b)
        {
            if(treeRoot!=b.Id){treeRoot=b.Id;treePage=0;folded.Clear();}
            var children=books.Values.Where(t=>t.Child && t.Parent!=null).OrderByDescending(t=>t.Fee).ToLookup(t=>t.Parent);
            var list=new List<Tuple<HistoryThread,int>>();
            var seen=new HashSet<string>();
            var stack=new Stack<Tuple<HistoryThread,int>>();
            stack.Push(Tuple.Create(b,0));
            while(stack.Count>0)
            {
                var node=stack.Pop();
                if(!seen.Add(node.Item1.Id))continue;
                list.Add(node);
                if(!folded.Contains(node.Item1.Id))
                    foreach(var t in children[node.Item1.Id].Reverse())stack.Push(Tuple.Create(t,node.Item2+1));
            }
            int pages=(list.Count+7)/8;
            treePage=Math.Min(pages-1,treePage);
            var tree=new StackPanel();
            tree.Children.Add(Pair(Strong("整个任务   "+Cost(Estimate(b.TaskRows)),16,Mint),Text("自身估值    /    含后代估值",12,Muted)));
            foreach(var node in list.Skip(treePage*8).Take(8))
            {
                var t=node.Item1;
                var group=new StackPanel{Margin=new Thickness(Math.Min(7,node.Item2)*19,6,0,6)};
                var name=Pair(Truncated(t.Title+"   ·   "+(t.Child?"子代理":"主代理"),13,Ink),Value(Cost(t.Fee)+"   /   "+Cost(Estimate(t.TaskRows)),14,Mint));
                group.Children.Add(name);
                var last=t.Rows.FirstOrDefault();
                var durations=t.Rows.Where(r=>r.Duration.HasValue).Select(r=>r.Duration.Value).ToList();
                group.Children.Add(Truncated((last==null?t.Model:last.Model)+"   ·   "+t.Rows.Count+" 次   ·   "+Num(t.Measured)+" Token   ·   缓存 "+Percent(Cache(t.Rows))+
                    "   ·   累计耗时 "+(durations.Count>0?durations.Sum().ToString("0.0",Format)+" 秒":"—")+"   ·   最近请求 "+(last==null?"—":last.Status),12,Muted));
                var row=new DockPanel();
                var toggle=Link(folded.Contains(t.Id)?"＋":"−",()=>{if(!folded.Add(t.Id))folded.Remove(t.Id);Refresh();});
                toggle.IsEnabled=children.Contains(t.Id);toggle.Width=34;toggle.Padding=new Thickness(0);
                toggle.Margin=new Thickness(Math.Min(7,node.Item2)*12,0,6,0);
                row.Children.Add(toggle);
                row.Children.Add(SelectLine(group,false,()=>Browse(t.Id)));
                tree.Children.Add(row);
            }
            if(pages>1)tree.Children.Add(Pager(treePage,pages,i=>{treePage=i;Refresh();}));
            tree.Children.Add(Note("点击节点查看对话。含后代估值已包括各级子任务，请勿叠加。耗时只汇总具备起止记录的请求。",Muted));
            v.Children.Add(Block(tree));
        }
        private void Timeline(StackPanel v,HistoryThread b)
        {
            ResponseSummary(v,b);
            var rows=b.TaskRows.Where(x=>x.Post!=null && !x.Uncertain).OrderByDescending(x=>x.Time).ToList();
            var timed=rows.Where(x=>x.Duration.HasValue).ToList();
            var values=timed.Select(x=>x.Duration.Value).ToList();
            var stats=new UniformGrid{Columns=4};
            stats.Children.Add(Metric("耗时样本 / 请求",timed.Count+" / "+rows.Count,Ink,20));
            stats.Children.Add(Metric("平均耗时",Seconds(values.Count==0?(double?)null:values.Average()),Accent,20));
            stats.Children.Add(Metric("P50",Seconds(Flow.Percentile(values,.5)),Mint,20));
            stats.Children.Add(Metric("P95",Seconds(Flow.Percentile(values,.95)),Violet,20));
            v.Children.Add(Block(stats));
            var body=Section("任务时间线   /   最近 20 次可测请求");
            if(timed.Count==0)body.Children.Add(Note("缺少成对的钩子时间戳，无法推断耗时。",Muted));
            else
            {
                var recent=timed.Take(20).Reverse().ToList();
                var start=recent.Min(x=>x.Time.AddSeconds(-x.Duration.Value));
                double span=Math.Max(.001,(recent.Last().Time-start).TotalSeconds);
                foreach(var r in recent)
                {
                    double duration=r.Duration.Value;
                    var bar=new Canvas{Width=310,Height=14,Background=Track};
                    var mark=new Border{Background=r.Thread==b.Id?Mint:Violet,Width=Math.Max(2,310*duration/span),Height=14,ToolTip=TitleOf(r)+"   "+r.Status};
                    Canvas.SetLeft(mark,Math.Max(0,Math.Min(308,310*((r.Time-start).TotalSeconds-duration)/span)));
                    bar.Children.Add(mark);
                    body.Children.Add(Pair(Truncated(Local(r).ToString("HH:mm:ss",Format)+"  "+r.Agent+"  "+r.Model,12,Ink),Pair(bar,Right(Value("   "+Seconds(duration),13,Muted))),7));
                }
                body.Children.Add(Note("左侧为结束时间。绿色为当前节点，紫色为后代。最长请求 "+Seconds(values.Max()),Muted));
            }
            v.Children.Add(Block(body));
            var models=Section("按模型对比   /   失败和重试按请求计数");
            foreach(var g in rows.GroupBy(x=>x.Model).OrderByDescending(g=>g.Count()).Take(15))
                models.Children.Add(Pair(Truncated(g.Key,13,Ink),Text(g.Count()+" 次     平均 "+Seconds(g.Average(x=>x.Duration))+"     失败 "+Percent(100d*g.Count(x=>IsAlert(x,3))/g.Count())+"     重试 "+Percent(100d*g.Count(x=>IsAlert(x,4))/g.Count()),12,Muted),6));
            v.Children.Add(Block(models));
        }
        private static string Seconds(double? value){return value.HasValue?value.Value.ToString("0.00",Format)+" s":"—";}
        private void Audit(StackPanel v,HistoryThread b)
        {
            var body=Section("主对话核对   /   "+b.Coverage);
            var grid=new UniformGrid{Columns=4};
            grid.Children.Add(Metric("索引 Token",b.Total>0?Num(b.Total):"—",Ink,20));
            grid.Children.Add(Metric("明细 Token",Num(b.Measured),Accent,20));
            grid.Children.Add(Metric("已计价 Token",Num(b.Priced),Mint,20));
            grid.Children.Add(Metric("疑似重复",Num(b.Doubtful),Warm,20));
            body.Children.Add(grid);
            foreach(var g in b.Rows.GroupBy(r=>Ledger.Text(r.Post,"match")??r.Origin))
                body.Children.Add(Pair(Text(g.Key,13,Muted),Text(g.Count()+" 次",13,Ink),8));
            foreach(var g in b.Rows.Where(x=>x.Price==null && x.Post!=null).GroupBy(x=>x.Reason))
                body.Children.Add(Pair(Text(g.Key,13,Warm),Text(g.Count()+" 次",13,Ink),8));
            if(b.Error!=null)body.Children.Add(Note(b.Error,Warm));
            var actions=Horizontal();
            var retry=Link(syncing?"同步中…":"重新解析本对话",()=>Synchronize(true,b.Id));retry.IsEnabled=!syncing&&!demo&&!imported.ContainsKey(b.Id);
            actions.Children.Add(retry);
            actions.Children.Add(Link("查看任务异常",()=>Details(7)));
            if(b.Rows.Any(r=>r.Reason=="缺少单价"))actions.Children.Add(Link("补充价格",()=>FillRate(b.Rows.Where(r=>r.Reason=="缺少单价"),b.Id)));
            body.Children.Add(Pair(Note(syncLabel,Muted),actions,12));
            v.Children.Add(Block(body));
            var errors=Section("全局同步诊断");
            foreach(var g in books.Values.Where(x=>x.Error!=null).GroupBy(x=>x.Error))
                errors.Children.Add(Pair(Text(g.Key+"   ·   "+g.Count()+" 条",13,Warm),Link("查看示例",()=>Browse(g.First().Id)),6));
            if(errors.Children.Count==1)errors.Children.Add(Note("当前目录中没有标记同步错误的对话。",Muted));
            errors.Children.Add(Note("明细页可展开请求核对来源和单价。官方用量在对话总览单独查询。",Muted));
            v.Children.Add(Block(errors));
        }
    }
}
