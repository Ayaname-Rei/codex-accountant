using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;
using ShapePath = System.Windows.Shapes.Path;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private static FrameworkElement TabLabel(int index)
        {
            string[] icons = {
                "M2 2H7V7H2Z M11 2H16V7H11Z M2 11H7V16H2Z M11 11H16V16H11Z",
                "M1 9H5L7 3L10 15L12 7L14 9H17",
                "M3 15V10 M9 15V3 M15 15V7",
                "M2 4H3 M7 4H16 M2 9H3 M7 9H16 M2 14H3 M7 14H16",
                "M3 3V8H8 M3 8 A7 7 0 1 1 4 13 M10 5V10L13 12",
                "M2 14 A8 8 0 1 1 16 14 M9 11 L13 6",
                "M2 5H5 M9 5H16 M2 13H10 M14 13H16 M5 3H9V7H5Z M10 11H14V15H10Z",
                "M2 9 A7 7 0 1 0 16 9 A7 7 0 1 0 2 9 M5 9H7L9 5L11 12L13 9"
            };
            var row = Horizontal();
            var glyph = new ShapePath { Data = Geometry.Parse(icons[index]), Width = 18, Height = 18,
                StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0,0,7,0), StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            glyph.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(TabItem), 1) });
            row.Children.Add(glyph);
            row.Children.Add(new TextBlock { Text = PageNames[index], VerticalAlignment = VerticalAlignment.Center });
            return row;
        }

        private static StackPanel Horizontal() { return new StackPanel { Orientation = Orientation.Horizontal }; }

        private static DockPanel Pair(FrameworkElement left, FrameworkElement right, double gap = 0)
        {
            var panel = new DockPanel { Margin = new Thickness(0,gap,0,0) };
            DockPanel.SetDock(right,Dock.Right);
            panel.Children.Add(right);
            panel.Children.Add(left);
            return panel;
        }

        private static long? Sum(IEnumerable<UsageAttempt> rows, Func<UsageAttempt,long?> field)
        {
            var values = rows.Select(field).Where(x => x.HasValue).ToList();
            return values.Count == 0 ? (long?)null : values.Sum();
        }

        private static decimal? Estimate(IEnumerable<UsageAttempt> rows)
        {
            return rows.Any(r => r.Price.HasValue) ? rows.Sum(r => r.Price) : null;
        }

        private static string Duration(UsageAttempt row)
        {
            return row == null || !row.Duration.HasValue ? "—" : row.Duration.Value.ToString("0.0",Format) + " 秒";
        }

        private static StackPanel Metric(string name, string figure, Brush tint, double font)
        {
            var metric = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            metric.Children.Add(Text(name,12,Muted));
            var number = Value(figure,figure.Length > 13 ? font * .78 : font,tint);
            number.Margin = new Thickness(0,5,0,0);
            number.TextWrapping = TextWrapping.NoWrap;
            number.TextTrimming = TextTrimming.CharacterEllipsis;
            number.ToolTip = figure;
            metric.Children.Add(number);
            return metric;
        }

        private static FrameworkElement Segments(string[] choices, int active, Action<int> choose)
        {
            var strip = Horizontal();
            for (int i=0;i<choices.Length;i++)
            {
                int choice = i;
                var item = Action(choices[i],false);
                item.Background = i == active ? Brush("#2A416A") : Brushes.Transparent;
                item.Foreground = i == active ? Ink : Muted;
                item.BorderThickness = new Thickness(0);
                item.FontSize = 12;
                item.MinHeight = 26;
                item.Padding = new Thickness(13,2,13,2);
                item.Click += (sender,e) => choose(choice);
                strip.Children.Add(item);
            }
            return new Border { Background = Surface, CornerRadius = new CornerRadius(9), Padding = new Thickness(3), Child = strip };
        }

        private string EmptyHint()
        {
            if (scopeError) return "采集列表写入失败，请检查监控数据目录的权限和容量。";
            if (conversation.Focus.ThreadId != null) return "已识别对话，等待可计价的请求或同步本地历史。";
            if (current.Reason == "ambiguous") return "请在历史对话按项目和短 ID 选择账单。标题唯一后将恢复自动跟随。";
            if (current.Reason == "title-unavailable") return "打开有标题的本地对话后，此处会自动更新。";
            if (current.State == "对话索引不可用") return "暂时无法读取 Codex 本地索引，正在重试。";
            return "等待 Codex 显示可唯一识别的本地对话。";
        }

        private StackPanel Live(List<UsageAttempt> rows)
        {
            var view = View();
            var complete = rows.Where(r=>r.Post != null).ToList();
            var latest = complete.FirstOrDefault();
            var last = complete.FirstOrDefault(r => r.Total.HasValue);
            bool unavailable = latest != null && latest.Total == null;
            int running = rows.Count(r=>r.Running);
            var book=SelectedBook;
            long? total=browsing==null?current.Tokens:null;
            if(total==null && book!=null && book.Total>0)total=book.Total;
            string status=book==null?current.State:running>0?running+" 个请求中":book.Coverage;
            var top=new StackPanel();
            var numbers=new UniformGrid {Columns=3};
            numbers.Children.Add(Metric("API 估算费用 · "+(cny?"CNY":"USD"),Cost(Estimate(complete)),Mint,30));
            numbers.Children.Add(Metric(total.HasValue?"对话累计 Token":"已采集 Token",Num(total??Sum(complete,r=>r.Total)),Ink,28));
            int turns=rows.Where(r=>r.Turn!=null).Select(r=>r.Turn).Distinct().Count();
            numbers.Children.Add(Metric("请求次数   /   已记录轮次",rows.Count==0?"暂无明细":rows.Count+"  /  "+(turns>0?turns.ToString():"未知"),Accent,27));
            top.Children.Add(numbers);
            var badge=Tag(status,status=="完整"?Mint:Warm,Brush("#23344C"));
            string details=book==null?EmptyHint():book.Fee.HasValue?"已计价 "+Num(book.Priced)+" Token   ·   "+rows.Count(r=>r.Price!=null)+" 次请求":
                (book.Error??(book.Coverage=="缺少单价"?"模型没有公开单价":"缺少输入、缓存或输出拆分"))+"，无法据此计算 API 费用";
            if(book!=null && book.Measured>book.Total && book.Total>0)
                details+="   ·   逐次记录高于索引，按去重明细估价";
            top.Children.Add(Pair(Text(details,12,Muted),badge,12));
            if(book!=null && book.Total>0 && book.Measured<=book.Total)
                top.Children.Add(new ProgressBar {Maximum=book.Total,Value=Math.Min(book.Total,book.Priced),Foreground=Mint,Background=Track,Height=4,Margin=new Thickness(0,8,0,0)});
            var hero=Card(top,new Thickness(18,14,18,14));
            hero.Background=CapsuleBackground(false);
            hero.BorderBrush=Brush("#314562");
            if(book!=null && book.Children.Count>0)
                top.Children.Add(Pair(Text("整个任务 · 含所有层级子代理",12,Violet),Value(Cost(Estimate(book.TaskRows)),16,Violet),8));
            view.Children.Add(hero);
            if(book!=null)
            {
                var sample=WindowSample.Latest(book);
                var live=Flow.Read(rows,DateTimeOffset.UtcNow,5);
                var actions=Horizontal();
                if(current.Reason=="ambiguous" && browsing!=null && current.Title==book.Title && !imported.ContainsKey(book.Id))
                    actions.Children.Add(Link("绑定此对话",()=>Bind(book.Id)));
                if(bound!=null)actions.Children.Add(Link("解除绑定",()=>Bind(null)));
                actions.Children.Add(Link("任务树",()=>Inspect(1)));
                actions.Children.Add(Link("核对",()=>{reviewGlobal=false;Inspect(3);}));
                actions.Children.Add(Link("消耗分析",()=>Inspect(0),true));
                view.Children.Add(Pair(Truncated("近 5 分钟  "+Speed(live)+"     ·     上下文约 "+Percent(sample==null?null:sample.Percent)+
                    (budgets[2]>0?"     ·     日预算 "+Percent((double?)(todayFee*100/budgets[2])):""),13,sample!=null && sample.Level>0?Warm:Accent),actions,8));
            }
            var trace=new StackPanel();
            var points=complete.Take(24).Reverse().ToList();
            trace.Children.Add(Pair(Strong("最近请求",14,Ink),Segments(new[]{"Token","费用"},traceMoney?1:0,i=>{traceMoney=i==1;Refresh();})));
            trace.Children.Add(Trace(points,traceMoney));
            if(points.Count>0)trace.Children.Add(Pair(Text(points.First().Time.ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format),11,Muted),Text(points.Last().Time.ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format),11,Muted),6));
            var summary=Section("费用分布");
            var fees=rows.Where(r=>r.Price.HasValue).ToList();
            var byRound=fees.Where(r=>r.Turn!=null).GroupBy(r=>r.Turn).ToList();
            summary.Children.Add(Pair(Text("单轮平均",12,Muted),Value(Cost(byRound.Count==0?(decimal?)null:byRound.Average(g=>g.Sum(r=>r.Price.Value))),13,Ink),3));
            summary.Children.Add(Pair(Text("单次最高",12,Muted),Value(Cost(fees.Select(r=>r.Price).DefaultIfEmpty(null).Max()),13,Ink),7));
            summary.Children.Add(Pair(Text("缓存净节省",12,Muted),Value(Cost(fees.Count==0?(decimal?)null:fees.Sum(r=>r.NetSaved)),13,Mint),7));
            summary.Children.Add(Pair(Text("全部子代理",12,Muted),Value(book==null || book.Children.Count==0?"暂无关联":Cost(Estimate(book.Children)),13,Violet),7));
            var trend=Split(Card(trace),Card(summary));
            trend.Margin=new Thickness(0,10,0,10);
            view.Children.Add(trend);
            var lower=new StackPanel();
            lower.Children.Add(Pair(Strong("最近有用量的请求",14,Ink),Truncated(last==null?"暂无明细":last.Model+"    /    "+PriceOf(last),13,Accent)));
            if(unavailable)lower.Children.Add(Note("最新请求"+latest.Status+"，未返回 Token。",Warm));
            if(last!=null)
            {
                var grid=new UniformGrid { Columns=4,Margin=new Thickness(0,9,0,0) };
                grid.Children.Add(Metric("输入 Token",Num(last.Input),Ink,18));
                grid.Children.Add(Metric("其中缓存",Num(last.Cached),Mint,18));
                grid.Children.Add(Metric("输出 Token",Num(last.Output),Violet,18));
                grid.Children.Add(Metric("请求耗时",Duration(last),Ink,18));
                lower.Children.Add(grid);
            }
            var lastCard=Card(lower);
            lastCard.Margin=new Thickness(0,0,0,10);
            view.Children.Add(lastCard);
            if(book!=null)
            {
                var source=Pair(Text("创建 "+book.Date(book.Created)+"    ·    更新 "+book.Date(book.Updated),12,Muted),ExportButtons(new[]{book},true));
                source.Margin=new Thickness(0,0,0,9);
                view.Children.Add(source);
            }
            var quota = new StackPanel();
            quota.Children.Add(Pair(Strong("账户额度",14,Ink),QuotaButton()));
            quota.Children.Add(QuotaView(true));
            var stream = new StackPanel();
            var official=Action("查询官方用量",false);
            official.IsEnabled=book!=null && !imported.ContainsKey(book.Id) && !demo && !readingOfficial;
            stream.Children.Add(Pair(Strong("对话核对",14,Ink),official));
            string message;
            stream.Children.Add(Note(book!=null && officialBills.TryGetValue(book.Id,out message)?message:"官方用量单独显示，不叠加到 API 估值。",Muted));
            stream.Children.Add(Note("生成速度、首字延迟和上下文暂无同源数据。",Muted));
            official.Click+=async (sender,e)=>{
                if(readingOfficial || book==null)return;
                readingOfficial=true;
                official.IsEnabled=false;
                official.Content="查询中…";
                try{
                    officialBills[book.Id]=await System.Threading.Tasks.Task.Run(()=>{
                        using(var server=new LocalConversationDirectory(home))return server.OfficialBill(book.Id);
                    });
                }
                catch(Exception){officialBills[book.Id]="暂时无法获取官方用量，请稍后重试。";}
                finally{readingOfficial=false;Refresh();}
            };
            view.Children.Add(Split(Card(quota),Card(stream)));
            if (issue != null || scopeError) view.Children.Add(Note(issue ?? EmptyHint(),Warm));

            return view;
        }

        private FrameworkElement Trace(List<UsageAttempt> points,bool money)
        {
            if (points.Count == 0) return Note("收到请求用量后显示趋势。",Muted);
            var plot = new Grid { Height=60, Margin=new Thickness(0,8,0,0) };
            Func<UsageAttempt,long> measure=r=>money?(long)(r.Price.Value*10000000m):r.Total.Value;
            Func<UsageAttempt,bool> available=r=>money?r.Price.HasValue:r.Total.HasValue;
            var measured=points.Where(available).ToList();
            if(measured.Count==0)return Note("最近请求暂无可用数据。",Muted);
            long min=measured.Min(measure);
            long max=measured.Max(measure);
            plot.ToolTip=money?Money(min/10000000m)+" – "+Money(max/10000000m):"范围 "+Num(min)+" – "+Num(max)+" Token";
            plot.SizeChanged += (sender,e) => {
                plot.Children.Clear();
                double w = Math.Max(1,e.NewSize.Width - 8);
                var line = new Polyline { Stroke=Accent, StrokeThickness=2, StrokeLineJoin=PenLineJoin.Round };
                var fill = new Polygon { Fill=new LinearGradientBrush(Color.FromArgb(85,112,162,255),Color.FromArgb(0,112,162,255),90) };
                for(int j=0;j<3;j++) plot.Children.Add(new Line { X1=0,X2=w+8,Y1=j*25+5,Y2=j*25+5,Stroke=Brush("#2D3A4C"),StrokeDashArray=new DoubleCollection { 3,4 } });
                if(measured.Count==points.Count)plot.Children.Add(fill);
                plot.Children.Add(line);
                fill.Points.Add(new Point(4,59));
                for(int i=0;i<points.Count;i++)
                {
                    double x = 4 + w * (points.Count == 1 ? .5 : i / (double)(points.Count-1));
                    if(!available(points[i]))
                    {
                        var missing=new Ellipse {Width=6,Height=6,Stroke=Warm,StrokeThickness=1.5,VerticalAlignment=VerticalAlignment.Top,
                            HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(x-3,51,0,0),ToolTip=PriceOf(points[i])};
                        plot.Children.Add(missing);
                        line=new Polyline {Stroke=Accent,StrokeThickness=2};
                        plot.Children.Add(line);
                        continue;
                    }
                    double y = max == min ? 30 : 55 - 50d * (measure(points[i])-min) / (max-min);
                    line.Points.Add(new Point(x,y)); fill.Points.Add(new Point(x,y));
                    bool end = i == points.Count-1;
                    var dot = new Ellipse { Width=end ? 8 : 5,Height=end ? 8 : 5,Fill=end ? Mint : Accent,
                        HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,
                        Margin=new Thickness(x-(end ? 4 : 2.5),y-(end ? 4 : 2.5),0,0),
                        ToolTip=points[i].Time.ToOffset(DisplayZone).ToString("HH:mm:ss",Format)+"   "+(money?PriceOf(points[i]):Num(points[i].Total)+" Token") };
                    plot.Children.Add(dot);
                }
                fill.Points.Add(new Point(w+4,59));
            };
            return plot;
        }

        private StackPanel Stats(List<UsageAttempt> rows)
        {
            var view = View();
            var days = new[] { 1,7,30,0 };
            if(taskScope && SelectedBook!=null)rows=SelectedBook.TaskRows.ToList();
            var filter = Segments(new[] { "今天","7 天","30 天","全部" },Array.IndexOf(days,period),i=>{ period=days[i]; Refresh(); });
            view.Children.Add(Pair(Segments(new[]{"主对话","整个任务"},taskScope?1:0,i=>{taskScope=i==1;Refresh();}),filter));
            var today = DateTimeOffset.UtcNow.ToOffset(DisplayZone).Date;
            var selected = rows.Where(r=>!r.Uncertain && r.Post != null && (period==0 || r.Time.ToOffset(DisplayZone).Date>=today.AddDays(1-period))).ToList();
            var cache = selected.Where(r=>r.ValidSplit && !r.Uncertain).ToList();
            long input = cache.Sum(r=>r.Input.Value);
            long cached = cache.Sum(r=>r.Cached.Value);
            var overview = new StackPanel();
            var grid = new UniformGrid { Columns=3 };
            grid.Children.Add(Metric("总 Token",Num(Sum(selected,r=>r.Total)),Ink,25));
            grid.Children.Add(Metric("API 估算费用",Cost(Estimate(selected)),Accent,25));
            grid.Children.Add(Metric("缓存命中率",input==0 ? "—" : (100d*cached/input).ToString("0.0",Format)+"%",Mint,25));
            overview.Children.Add(grid);
            var bar = new Grid { Height=7, Margin=new Thickness(0,16,0,10),Background=Track };
            var legend = new UniformGrid { Columns=4 };
            bool valid = cache.Count>0;
            long?[] parts = { Sum(cache,r=>r.Ordinary), Sum(cache,r=>r.Cached), Sum(cache,r=>r.Written), Sum(cache,r=>r.Output) };
            string[] names = { "普通输入","缓存读取","缓存写入","输出" };
            Brush[] colors = { Accent,Mint,Warm,Violet };
            for (int i=0;i<4;i++)
            {
                if (valid && parts[i]>0)
                {
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(parts[i].Value,GridUnitType.Star) });
                    var piece = new Border { Background=colors[i],ToolTip=names[i]+"   "+Num(parts[i]) };
                    Grid.SetColumn(piece,bar.ColumnDefinitions.Count-1);
                    bar.Children.Add(piece);
                }
                var item = Horizontal();
                item.Children.Add(new Ellipse { Width=7,Height=7,Fill=colors[i],Margin=new Thickness(0,0,6,0) });
                item.Children.Add(Truncated(names[i]+"   "+Num(parts[i]),12,Muted));
                legend.Children.Add(item);
            }
            overview.Children.Add(bar);
            overview.Children.Add(legend);
            var priced=cache.Where(r=>r.Price.HasValue).ToList();
            overview.Children.Add(Pair(Text("读取 "+Cost(priced.Count==0?(decimal?)null:priced.Sum(r=>r.CachedPrice))+"    写入 "+Cost(priced.Count==0?(decimal?)null:priced.Sum(r=>r.WritePrice)),12,Muted),
                Text("净节省 "+Cost(priced.Count==0?(decimal?)null:priced.Sum(r=>r.NetSaved)),12,Mint),9));
            if(cache.Any(r=>Ledger.Number(r.Post,"cacheWrite")==null))overview.Children.Add(Note("部分请求未提供缓存写入量，按 0 估算。",Muted));
            view.Children.Add(Card(overview));
            var trend = Section(period==1 ? "每小时用量" : period==0 ? "每月用量" : "每日用量");
            var measured = selected.Where(r=>r.Total.HasValue).ToList();
            if (measured.Count > 0)
            {
                Func<DateTime,DateTime> bucket = d=>period==1 ? d.Date.AddHours(d.Hour) : period==0 ? new DateTime(d.Year,d.Month,1) : d.Date;
                var sums = measured.GroupBy(r=>bucket(r.Time.ToOffset(DisplayZone).DateTime)).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Total.Value));
                var dates = period==0 ? sums.Keys.OrderBy(d=>d).ToList() : Enumerable.Range(0,period==1 ? 24 : period).Select(i=>period==1 ? today.AddHours(i) : today.AddDays(1-period+i)).ToList();
                long max = Math.Max(1,sums.Values.Max());
                var chart = new UniformGrid { Rows=1,Height=104,Margin=new Thickness(0,7,0,6) };
                foreach (var date in dates)
                {
                    long value;
                    sums.TryGetValue(date,out value);
                    var cell = new Grid { Background=Brushes.Transparent,ToolTip=date.ToString(period==1 ? "HH:00" : period==0 ? "yyyy-MM" : "MM-dd",Format)+"   "+Num(value)+" Token" };
                    cell.Children.Add(new Border { VerticalAlignment=VerticalAlignment.Bottom,Background=value==0 ? Track : date==dates.Last() ? Mint : Accent,
                        Height=Math.Max(2,102d*value/max),MaxWidth=26,CornerRadius=new CornerRadius(3,3,0,0),Margin=new Thickness(1,0,1,0) });
                    chart.Children.Add(cell);
                }
                trend.Children.Add(Pair(Text("峰值",12,Muted),Value(Num(sums.Values.Max())+" Token",12,Ink)));
                trend.Children.Add(chart);
                string format=period==1 ? "HH:00" : period==0 ? "yyyy-MM" : "MM/dd";
                trend.Children.Add(Pair(Text(dates.First().ToString(format,Format),12,Muted),Text(dates.Count==1 ? "" : dates.Last().ToString(format,Format),12,Muted)));
            }
            else trend.Children.Add(Note("所选时段暂无 Token 记录。",Muted));
            var ranking = Section("模型用量");
            foreach(var g in selected.GroupBy(r=>r.Model).OrderByDescending(g=>g.Sum(r=>r.Total)))
            {
                ranking.Children.Add(Pair(Truncated(g.Key,13,Ink),Value(Num(Sum(g,r=>r.Total)),14,Accent),6));
                ranking.Children.Add(Pair(Text(g.Count()+" 次请求",12,Muted),Value(Cost(Estimate(g)),12,Muted),3));
                if (g.Count()==selected.Count)
                {
                    ranking.Children.Add(new Border { Background=Track, Height=1, Margin=new Thickness(0,15,0,3) });
                    ranking.Children.Add(Pair(Text("输入总量",12,Muted),Value(Num(Sum(g,r=>r.Input)),13,Ink),9));
                    ranking.Children.Add(Pair(Text("输出总量",12,Muted),Value(Num(Sum(g,r=>r.Output)),13,Ink),9));
                    ranking.Children.Add(Pair(Text("其中推理",12,Muted),Value(Num(Sum(g,r=>r.Reasoning)),13,Violet),9));
                }
            }
            if (selected.Count==0) ranking.Children.Add(Note(rows.Count==0 ? EmptyHint() : "该时段没有已结束的请求。",Muted));
            var details = Split(Card(trend),Card(ranking));
            details.Margin = new Thickness(0,12,0,5);
            view.Children.Add(details);
            view.Children.Add(Analysis(selected));
            view.Children.Add(TrendPanel(cache,2,period==1?0:period==0?3:1,false));
            view.Children.Add(Note("含完整明细 "+cache.Count+" 次    ·    已定价 "+selected.Count(r=>r.Price.HasValue)+" / "+selected.Count+" 次请求    ·    统计时间 "+Zone,Muted));
            return view;
        }

        private static Grid CallLine(string[] labels, Brush status, bool header)
        {
            var line = new Grid { Margin=new Thickness(10,0,10,0),Height=header ? 32 : 37 };
            double[] widths = { 84,63,144,68,76,76,70,102 };
            for(int i=0;i<labels.Length;i++)
            {
                line.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(widths[i],GridUnitType.Star) });
                var t = Truncated(labels[i],header ? 12 : 13,header ? Muted : i==3 ? status : i==7 ? Accent : Ink);
                if (!header && (i==0 || i>=4)) t.FontFamily=NumberFont;
                if (i>=4) t.TextAlignment=TextAlignment.Right;
                t.Margin=new Thickness(3,0,3,0);
                Grid.SetColumn(t,i);
                line.Children.Add(t);
            }
            return line;
        }

        private static string RequestKey(UsageAttempt row)
        {
            var data = row.Post ?? row.Pre;
            return row.Thread + "/" + Ledger.Text(data,"turn") + "/" + Ledger.Text(data,"request") + "/" + Ledger.Number(data,"attempt");
        }

        private StackPanel Calls(List<UsageAttempt> rows)
        {
            var view=View();
            var agents = new[] { "全部","主代理","子代理" };
            if(drill!=null)
                rows=GlobalRows().Where(drillFilter).ToList();
            else if(SelectedBook!=null)rows=SelectedBook.TaskRows.ToList();
            var filtered = rows.Where(r=>(agent=="全部" || agent==r.Agent) && IsAlert(r,anomaly)).OrderByDescending(r=>r.Time).ToList();
            if(!byTurn)
            {
                if(callOrder==1)filtered=filtered.OrderByDescending(r=>r.Price).ToList();
                if(callOrder==2)filtered=filtered.OrderByDescending(r=>r.Duration).ToList();
                if(callOrder==3)filtered=filtered.OrderByDescending(r=>r.Total).ToList();
            }
            var filter = Segments(agents,Array.IndexOf(agents,agent),i=>{ agent=agents[i]; callsPage=0; selectedCall=null; Refresh(); });
            var filters=Horizontal();
            filters.Children.Add(Segments(new[]{"逐次","按轮次"},byTurn?1:0,i=>{byTurn=i==1;callsPage=0;openTurn=null;Refresh();}));
            filter.Margin=new Thickness(12,0,0,0);
            filters.Children.Add(filter);
            var options=Horizontal();
            options.Children.Add(MenuChoice(Alerts[anomaly],Alerts,s=>{anomaly=Array.IndexOf(Alerts,s);callsPage=0;Refresh();}));
            if(!byTurn)options.Children.Add(MenuChoice(Orders[callOrder],Orders,s=>{callOrder=Array.IndexOf(Orders,s);callsPage=0;Refresh();}));
            if(drill!=null)
            {
                var exit=Action(reviewDrill?"返回核对":"退出全局明细",true);
                exit.Click+=(s,e)=>{drill=null;callsPage=anomaly=0;if(reviewDrill){reviewDrill=false;Inspect(3);}else Refresh();};
                options.Children.Add(exit);
            }
            var head=new StackPanel();
            head.Children.Add(Pair(Truncated(filtered.Count+" 次  ·  "+Cost(Estimate(filtered))+"  ·  "+(drill??"含所有层级子代理"),14,Ink),filters));
            head.Children.Add(Pair(Truncated("高费用 ≥ US$"+highFee.ToString(Format)+"    低缓存 < "+lowCache+"%（输入 ≥ "+Num(minInput)+"）",12,Muted),options,7));
            head.Margin=new Thickness(0,0,0,9);
            view.Children.Add(head);
            if (filtered.Count==0)
            {
                var blank=Section("暂无调用记录");
                blank.Children.Add(Note(rows.Count==0 ? EmptyHint() : "当前筛选条件下没有请求。",Muted));
                view.Children.Add(Card(blank));
                return view;
            }
            if(byTurn)return Rounds(view,filtered);
            const int pageSize = 7;
            int pages=(filtered.Count+pageSize-1)/pageSize;
            callsPage=Math.Min(callsPage,pages-1);
            var batch=filtered.Skip(callsPage*pageSize).Take(pageSize).ToList();
            var table=new StackPanel();
            table.Children.Add(CallLine(new[] { "时间","代理","模型","状态","输入","缓存","输出","费用" },Muted,true));
            var focus=batch.FirstOrDefault(r=>RequestKey(r)==selectedCall) ?? batch.FirstOrDefault(r=>r.Price.HasValue) ?? batch[0];
            foreach(var r in batch)
            {
                var labels=new[] { r.Time.ToOffset(DisplayZone).ToString("HH:mm:ss",Format),r.Agent,r.Model,r.Status,Num(r.Input),Num(r.Cached),Num(r.Output),PriceOf(r) };
                var button=new Button { HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(0),BorderThickness=new Thickness(0),
                    Background=r==focus ? Brush("#22334D") : Brushes.Transparent,
                    Content=CallLine(labels,r.Status=="完成" ? Mint : Warm,false) };
                button.Click += (sender,e)=>{ selectedCall=RequestKey(r); Refresh(); };
                AutomationProperties.SetName(button,string.Join(" ",labels));
                table.Children.Add(button);
            }
            view.Children.Add(Card(table,new Thickness(3)));
            var nav=Horizontal();
            var prev=Action("上一页",false);
            prev.IsEnabled=callsPage>0;
            prev.Click+=(sender,e)=>{ callsPage--; Refresh(); };
            nav.Children.Add(prev);
            nav.Children.Add(Text("   "+(callsPage+1)+" / "+pages+"   ",12,Muted));
            var next=Action("下一页",false);
            next.IsEnabled=callsPage+1<pages;
            next.Click+=(sender,e)=>{ callsPage++; Refresh(); };
            nav.Children.Add(next);
            var info=Text(focus.Time.ToOffset(DisplayZone).ToString("yyyy-MM-dd HH:mm:ss",Format)+"    ·    耗时 "+Duration(focus)+"    ·    推理 "+Num(focus.Reasoning)+"    ·    总计 "+Num(focus.Total),12,Muted);
            view.Children.Add(Pair(info,nav,8));
            view.Children.Add(Breakdown(focus));
            return view;
        }

        private Button QuotaButton()
        {
            var refresh=Action(refreshing ? "刷新中…" : "刷新额度",true);
            refresh.IsEnabled=!refreshing && !demo;
            refresh.Click+=(sender,e)=>{refresh.IsEnabled=false;refresh.Content="刷新中…";RefreshQuota();};
            return refresh;
        }

        private void LoadPreferences()
        {
            try
            {
                var path=Path.Combine(home,"display.txt");
                if (!File.Exists(path)) return;
                var lines=File.ReadAllLines(path);
                showCost=!lines.Contains("cost=off");
                hover=!lines.Contains("hover=off");
                showCount=!lines.Contains("count=off");
                ReadOptions(lines);
            }
            catch (IOException) { preferenceError="无法读取显示偏好。"; }
            catch (UnauthorizedAccessException) { preferenceError="无法读取显示偏好。"; }
        }

        private CheckBox Toggle(string name,bool enabled,Action<bool> change)
        {
            var toggle=new CheckBox { Content=name,IsChecked=enabled,Foreground=Ink,Margin=new Thickness(0,2,0,2) };
            toggle.Click+=(sender,e)=>{
                change(toggle.IsChecked==true);
                SaveOptions();
            };
            return toggle;
        }

        private StackPanel Settings()
        {
            var view=View();
            view.Children.Add(Pair(Strong("设置",15,Ink),Segments(new[]{"显示与采集","预算与提醒","模型价格","备份与恢复"},settingPage,Configure)));
            if(preferenceError!=null || prices.Warning!=null || settingsNotice!=null)view.Children.Add(Note(preferenceError??prices.Warning??settingsNotice,Warm));
            if(settingPage==1){BudgetSettings(view);return view;}
            if(settingPage==2){Pricing(view);return view;}
            if(settingPage==3){Backup(view);return view;}
            var title=Section("标题栏胶囊");
            title.Children.Add(Toggle("显示对话费用",showCost,b=>{showCost=b;if(b)EnsureSlot(2); }));
            title.Children.Add(Toggle("显示模型调用次数",showCount,b=>{showCount=b;if(b)EnsureSlot(3); }));
            title.Children.Add(Toggle("悬停时预览面板",hover,b=>hover=b));
            var demoBar=Horizontal();
            demoBar.Children.Add(Pulse(16,Accent));
            demoBar.Children.Add(Text("   "+CapsuleText(),12,Ink));
            title.Children.Add(new Border { Child=demoBar,CornerRadius=new CornerRadius(15),BorderThickness=new Thickness(1),
                BorderBrush=Brush("#394B68"),Background=CapsuleBackground(false),Padding=new Thickness(11,5,11,5),
                Margin=new Thickness(0,12,0,2),HorizontalAlignment=HorizontalAlignment.Left });
            var follow=Section("自动跟随对话");
            if(bound!=null)follow.Children.Add(Link("解除手动绑定",()=>Bind(null)));
            follow.Children.Add(Text(conversation.Focus.ThreadId==null ? current.State : "已匹配当前对话",14,conversation.Focus.ThreadId==null ? Warm : Mint));
            follow.Children.Add(Note(conversation.Focus.ThreadId==null || scopeError ? EmptyHint() :
                "切换对话后自动更新。重名或标题缺失时暂停显示，避免混入其他对话。",Muted));
            follow.Children.Add(Note("已识别的对话 ID 加入本地采集列表，切走后仍能记录后续请求。",Muted));
            view.Children.Add(Split(Card(title),Card(follow)));
            view.Children.Add(OptionControls());
            var ledgerView=new StackPanel();
            ledgerView.Children.Add(Pair(Strong("本地采集",14,Ink),QuotaButton()));
            ledgerView.Children.Add(Pair(Text("当前对话",13,Muted),Text(Scoped().Count()+" 次请求",13,Ink),10));
            ledgerView.Children.Add(Pair(Text("历史用量",13,Muted),Text(syncLabel,13,Ink),10));
            var update=Action(syncing?"同步中…":"同步历史",false);
            update.IsEnabled=!demo && !syncing;
            update.Click+=(sender,e)=>{update.IsEnabled=false; Synchronize(true);};
            ledgerView.Children.Add(Pair(Text("每 8 秒读取新增计量记录",13,Muted),update,10));
            ledgerView.Children.Add(Pair(Text("价格表",13,Muted),Text(prices.AsOf,13,Ink),10));
            ledgerView.Children.Add(Note("费用按 API 价格估算。未提供档位时按标准档计算，缺少价格的请求不计入金额。",Muted));
            var bottom=Card(ledgerView);
            bottom.Margin=new Thickness(0,12,0,6);
            view.Children.Add(bottom);
            view.Children.Add(Note(preferenceError ?? issue ?? "点击面板外部或按 Esc 收起。钩子权限可在 Codex 设置中管理。",preferenceError!=null || issue!=null ? Warm : Muted));
            LayoutSettings(view);
            return view;
        }
    }
}
