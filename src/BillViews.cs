using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Media;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private int historyPage,order,archiveMode,historyDays;
        private string search="",project="全部项目";
        private TextBox searchBox;
        private StackPanel results;
        private bool Searching() { return System.Windows.Input.Keyboard.FocusedElement is TextBox; }

        private static FrameworkElement MenuChoice(string title,IEnumerable<string> items,Action<string> pick)
        {
            var button=Action(title+"  ▾",false);
            button.MaxWidth=146;
            button.ToolTip=title;
            var menu=new ContextMenu { Background=Surface,Foreground=Ink,BorderBrush=Track,MaxHeight=330,PlacementTarget=button,Placement=PlacementMode.Bottom };
            foreach(var item in items)
            {
                var entry=new MenuItem { Header=Truncated(item,13,Ink),Background=Surface,Foreground=Ink,MaxWidth=300 };
                entry.Click+=(s,e)=>pick(item);
                menu.Items.Add(entry);
            }
            button.Click+=(s,e)=>menu.IsOpen=true;
            button.Margin=new Thickness(4,0,0,0);
            return button;
        }

        private StackPanel HistoryPage()
        {
            var view=View();
            var bar=Horizontal();
            var projects=new[]{"全部项目"}.Concat(books.Values.Select(b=>b.Project).Distinct().OrderBy(p=>p));
            bar.Children.Add(MenuChoice(project,projects,s=>{project=s;historyPage=0;Refresh();}));
            string[] dates={"全部时间","7 天内活跃","30 天内活跃","90 天内活跃"};
            bar.Children.Add(MenuChoice(dates[historyDays],dates,s=>{historyDays=Array.IndexOf(dates,s);historyPage=0;Refresh();}));
            string[] states={"全部对话","未归档","已归档","子代理"};
            bar.Children.Add(MenuChoice(states[archiveMode],states,s=>{archiveMode=Array.IndexOf(states,s);historyPage=0;Refresh();}));
            string[] sorts={"最近使用","费用最高","Token 最多","调用最多"};
            bar.Children.Add(MenuChoice(sorts[order],sorts,s=>{order=Array.IndexOf(sorts,s);historyPage=0;Refresh();}));
            var box=new DockPanel { VerticalAlignment=VerticalAlignment.Center };
            box.Children.Add(Text("搜索  ",13,Muted));
            searchBox=new TextBox {Background=Surface,Foreground=Ink,CaretBrush=Ink,SelectionBrush=Accent,FontFamily=UiFont,
                BorderBrush=Track,BorderThickness=new Thickness(1),FontSize=13,Text=search,Height=31,Padding=new Thickness(8,4,8,4),Margin=new Thickness(0,0,8,0),MaxLength=240};
            AutomationProperties.SetName(searchBox,"搜索对话名称或 ID");
            searchBox.TextChanged+=(sender,e)=>{search=((TextBox)sender).Text;historyPage=0;RenderResults();};
            box.Children.Add(searchBox);
            view.Children.Add(Pair(box,bar));
            if(current.Reason=="ambiguous" && search.Length==0)
                view.Children.Add(Note("同名对话优先显示，请按项目与短 ID 选择账单。仅浏览，不改变前台采集归属。",Warm));
            results=new StackPanel();view.Children.Add(results);
            RenderResults();
            return view;
        }
        private List<HistoryThread> FilterBooks()
        {
            long after=historyDays==0?0:DateTimeOffset.UtcNow.AddDays(-new[]{0,7,30,90}[historyDays]).ToUnixTimeSeconds();
            string term=search.Trim();
            var src=books.Values.Where(b=>b.Child==(archiveMode==3) && (archiveMode!=1 || !b.Archived) && (archiveMode!=2 || b.Archived) &&
                (project=="全部项目" || project==b.Project) && b.Updated>=after &&
                (b.Id.IndexOf(term,StringComparison.OrdinalIgnoreCase)>=0 || b.Title.IndexOf(term,StringComparison.OrdinalIgnoreCase)>=0));
            return src.OrderByDescending(b=>current.Reason=="ambiguous" && b.Title==current.Title).ThenByDescending(b=>order==1?b.Fee??-1:order==2?Math.Max(b.Total,b.Measured):order==3?b.Rows.Count:b.Updated).ThenBy(b=>b.Id).ToList();
        }

        private static Grid BillLine(string[] values,bool header,bool active)
        {
            var row=new Grid {Height=header?30:42,Margin=new Thickness(10,0,10,0)};
            int[] weights={252,109,120,64,132,109};
            for(int i=0;i<values.Length;i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(weights[i],GridUnitType.Star)});
                var color=header?Muted:i==4?Mint:i==5?(values[i]=="完整"?Mint:Warm):i==0&&active?Accent:Ink;
                var label=Truncated(values[i],header?12:13,color);
                label.Margin=new Thickness(4,0,4,0);
                if(i>=2)label.TextAlignment=TextAlignment.Right;
                if(!header && i>=2 && i<5)label.FontFamily=NumberFont;
                Grid.SetColumn(label,i);row.Children.Add(label);
            }
            return row;
        }
        private static Button SelectLine(FrameworkElement content,bool active,Action onClick)
        {
            var b=new Button {HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(0),BorderThickness=new Thickness(0),
                Background=active?Brush("#22334D"):Brushes.Transparent,Content=content};
            b.Click+=(s,e)=>onClick();return b;
        }
        private static StackPanel Pager(int index,int pages,Action<int> select)
        {
            var nav=Horizontal();
            var prev=Action("上一页",false);prev.IsEnabled=index>0;prev.Click+=(s,e)=>select(index-1);nav.Children.Add(prev);
            nav.Children.Add(Text("   "+(index+1)+" / "+pages+"   ",12,Muted));
            var next=Action("下一页",false);next.IsEnabled=index+1<pages;next.Click+=(s,e)=>select(index+1);nav.Children.Add(next);
            return nav;
        }
        private void RenderResults()
        {
            results.Children.Clear();
            var filtered=FilterBooks();
            int priced=filtered.Count(b=>b.Fee.HasValue);
            var summary=Horizontal();
            summary.Children.Add(Strong(filtered.Count+" 条对话",14,Ink));
            summary.Children.Add(Text("     "+priced+" 条可计价    /    API 估值合计  ",12,Muted));
            summary.Children.Add(Value(priced==0?"暂无估值":Money(filtered.Sum(b=>b.Fee??0)),17,Mint));
            var status=Pair(summary,ExportButtons(filtered,false),12);
            status.Margin=new Thickness(0,10,0,9);
            results.Children.Add(status);
            var table=new StackPanel();
            table.Children.Add(BillLine(new[]{"对话名称","项目","累计 Token","请求","API 估值","覆盖情况"},true,false));
            const int n=8;
            int pages=Math.Max(1,(filtered.Count+n-1)/n);
            historyPage=Math.Min(historyPage,pages-1);
            foreach(var b in filtered.Skip(historyPage*n).Take(n))
            {
                bool active=b.Id==conversation.Focus.ThreadId;
                string amount=b.Fee.HasValue?Money(b.Fee.Value):b.Coverage=="缺少单价"?"缺少单价":"暂无估值";
                var display=BillLine(new[]{(active?"●  ":"")+(b.Archived?"[已归档] ":"")+b.Title+(current.Reason=="ambiguous"?" · "+b.Id.Substring(Math.Max(0,b.Id.Length-8)):""),b.Project,Num(b.Total>0?b.Total:Sum(b.Rows,r=>r.Total)),
                    b.Rows.Count>0?b.Rows.Count.ToString():"未知",amount,b.Coverage},false,active);
                var line=SelectLine(display,active,()=>Browse(b.Id));
                line.ToolTip=b.Title+"\n"+b.Project+"   ·   "+b.Date(b.Updated)+"\n"+b.Id;
                AutomationProperties.SetName(line,b.Title+" "+amount);
                table.Children.Add(line);
            }
            if(filtered.Count==0)table.Children.Add(Note(syncing?"正在同步本机用量…":"没有匹配的对话。",Muted));
            results.Children.Add(Card(table,new Thickness(4)));
            results.Children.Add(Pair(Text("按最近使用时间筛选，金额为整条对话估值。点击行查看账单。",12,Muted),
                Pager(historyPage,pages,i=>{historyPage=i;RenderResults();}),10));
            results.Children.Add(Note(exportNotice??syncLabel,Muted));
        }

        private FrameworkElement Breakdown(UsageAttempt r)
        {
            var info=new StackPanel();
            info.Children.Add(Pair(Strong("API 估值  ·  "+PriceOf(r),14,Mint),Text(r.Origin+"    /    "+r.Band+"    /    推理强度 "+r.Effort,12,Muted)));
            info.Children.Add(Note((r.Basis??"无价格依据")+"     "+(Ledger.Text(r.Post,"match")??""),Muted));
            var words=PerformanceText(r,false);
            info.Children.Add(Pair(Text("响应   "+string.Join("     ",words)+"     总耗时 "+Seconds(r.Duration),13,Mint),
                Text("首字来源  "+ResponseTiming.Source(r),12,Muted),6));
            string missing=ResponseTiming.Missing(r);
            if(missing.Length>0)info.Children.Add(Note(missing,Muted));
            if(r.Price.HasValue)
            {
                var amounts=new UniformGrid {Columns=4,Margin=new Thickness(0,8,0,0)};
                amounts.Children.Add(Metric("未缓存输入",Money(r.InputPrice),Ink,15));
                amounts.Children.Add(Metric("缓存读取",Money(r.CachedPrice),Mint,15));
                amounts.Children.Add(Metric("缓存写入",Money(r.WritePrice),Accent,15));
                amounts.Children.Add(Metric("输出",Money(r.OutputPrice),Violet,15));
                info.Children.Add(amounts);
            }
            else if(!r.Uncertain)info.Children.Add(Note(r.Post==null?"请求尚无结束记录。":r.Reason+"   ·   "+r.Issue,Warm));
            info.Children.Add(Truncated("轮次 "+(r.Turn??"未知")+"     ·     尝试 "+(Ledger.Number(r.Post??r.Pre,"attempt").HasValue?Num(Ledger.Number(r.Post??r.Pre,"attempt")):"未知")+"     ·     "+r.Model,11,Muted));
            if(drill!=null)
            {
                var open=Action("查看该对话",true);
                open.Click+=(s,e)=>Browse(r.Thread);
                info.Children.Add(Pair(Truncated(ProjectOf(r)+" / "+TitleOf(r),12,Muted),open,7));
            }
            if(r.Uncertain)info.Children.Add(Note("候选记录不唯一，暂不计入费用。",Warm));
            var card=Card(info);
            card.Margin=new Thickness(0,8,0,0);
            return card;
        }

        private StackPanel Rounds(StackPanel view,List<UsageAttempt> list)
        {
            var groups=list.GroupBy(r=>Ledger.Text(r.Post??r.Pre,"root")??r.Turn??("未知/"+RequestKey(r))).OrderByDescending(g=>g.Max(r=>r.Time)).ToList();
            const int size=6;
            int pages=Math.Max(1,(groups.Count+size-1)/size);
            callsPage=Math.Min(callsPage,pages-1);
            var table=new StackPanel();
            int i=groups.Count-callsPage*size;
            foreach(var g in groups.Skip(callsPage*size).Take(size))
            {
                bool expanded=openTurn==g.Key;
                var caption=(expanded?"▾   ":"▸   ")+(g.Key.StartsWith("未知/")?"未关联轮次":"第 "+i+" 轮")+"       "+g.Min(r=>r.Time).ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format)+"       "+g.Count()+" 次请求";
                var row=Pair(Text(caption,13,Ink),Value(Cost(Estimate(g)),14,Mint));
                row.Margin=new Thickness(12,11,12,11);
                table.Children.Add(SelectLine(row,expanded,()=>{openTurn=expanded?null:g.Key;Refresh();}));
                if(expanded)
                {
                    foreach(var r in g)
                    {
                        var detail=Pair(Truncated(r.Time.ToOffset(DisplayZone).ToString("HH:mm:ss",Format)+"    "+r.Agent+"    "+r.Model+"    "+r.Status+"    "+Num(r.Total)+" Token",12,Muted),Value(PriceOf(r),13,Accent));
                        detail.Margin=new Thickness(31,5,14,5);
                        table.Children.Add(SelectLine(detail,RequestKey(r)==selectedCall,()=>{selectedCall=RequestKey(r)==selectedCall?null:RequestKey(r);Refresh();}));
                        if(selectedCall==RequestKey(r))table.Children.Add(Breakdown(r));
                    }
                }
                i--;
            }
            view.Children.Add(Card(table,new Thickness(4)));
            view.Children.Add(Pair(Text("按已记录的轮次 ID 聚合，点击展开请求与计价明细。",12,Muted),Pager(callsPage,pages,n=>{callsPage=n;openTurn=null;Refresh();}),10));
            return view;
        }

        private FrameworkElement Analysis(List<UsageAttempt> rows)
        {
            var stack=new StackPanel();
            var choices=new[]{"模型","代理","推理强度","每小时","每日","每周"};
            stack.Children.Add(Pair(Strong("费用拆分",14,Ink),Segments(choices,dimension,i=>{dimension=i;Refresh();})));
            var selected=rows;
            var groups=selected.GroupBy(r=>{
                var d=r.Time.ToOffset(DisplayZone).DateTime;
                switch(dimension)
                {
                    case 0:return r.Model;
                    case 1:return r.Agent;
                    case 2:return r.Effort;
                    case 3:return d.ToString("yyyy-MM-dd HH:00",Format);
                    case 4:return d.ToString("yyyy-MM-dd",Format);
                    default:return d.Date.AddDays(-((int)d.DayOfWeek+6)%7).ToString("yyyy-MM-dd",Format)+" 起";
                }
            });
            foreach(var g in groups)
                stack.Children.Add(Pair(Truncated(g.Key+"     ·     "+g.Count()+" 次     ·     "+Num(Sum(g,r=>r.Total))+" Token",12,Ink),Value(Cost(Estimate(g)),13,Mint),7));

            return Card(stack);
        }
    }
}
