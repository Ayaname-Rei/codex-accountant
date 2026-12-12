using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using ShapePath = System.Windows.Shapes.Path;

[assembly: System.Reflection.AssemblyVersion("0.8.0.2")]
namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private static readonly Brush Page = Brush("#101318");
        private static readonly Brush Surface = Brush("#181D25");
        private static readonly Brush Track = Brush("#2A313D");
        private static readonly Brush Ink = Brush("#F2F5FC");
        private static readonly Brush Muted = Brush("#A3AEC1");
        private static readonly Brush Accent = Brush("#96B9FF");
        private static readonly Brush Warm = Brush("#FFCA89");
        private static readonly FontFamily UiFont = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        private static readonly FontFamily NumberFont = new FontFamily("Consolas, Microsoft YaHei UI");
        private const double CapsuleWidth = 222;
        private const double CapsuleCostWidth = 326;
        private static readonly CultureInfo Format = CultureInfo.InvariantCulture;
        internal static TimeSpan DisplayZone=TimeSpan.FromHours(8);
        private static string Zone{get{return "UTC"+DisplayZone.TotalHours.ToString("+00.##;-00.##;+00",Format);}}
        private static readonly string[] PageNames = { "全局总览", "对话总览", "用量分析", "调用明细", "历史对话", "额度中心", "控制中心", "成本诊断" };
        private readonly Ledger ledger;
        private readonly Prices prices;
        private readonly string home, spool;
        private readonly bool demo;
        private readonly ContentControl[] content = new ContentControl[PageNames.Length];
        private List<UsageAttempt> attempts = new List<UsageAttempt>();
        private Window capsule, panel;
        private TabControl tabs;
        private TextBlock label;
        private Border capsuleShell;
        private Forms.NotifyIcon tray;
        private DispatcherTimer timer;
        private IntPtr target;
        private DateTime nextImport;
        private string issue;
        private readonly ConversationSelection conversation = new ConversationSelection();
        private ActiveConversationTracker tracking;
        private string visibleThread;
        private TextBlock conversationTag;
        private DispatcherTimer hoverOpen, hoverClose;
        private bool panelPreview, closing;
        private DateTime nextHostCheck, absentSince;
        private const string DemoThread = "00000000-0000-4000-8000-000000000001";
        private string agent = "全部";
        private int period = 0;
        private bool showCost = true, hover = true, refreshing;
        private int callsPage;
        private string selectedCall;
        private ConversationSnapshot current = ConversationSnapshot.Waiting;
        private string preferenceError;
        private bool scopeError;
        private static readonly Brush Mint = Brush("#6DDFCB");
        private static readonly Brush Violet = Brush("#B9A0FF");
        private Dictionary<string,HistoryThread> catalog=new Dictionary<string,HistoryThread>(), books=new Dictionary<string,HistoryThread>();
        private HistorySync sync;
        private DateTime nextSync;
        private readonly Dictionary<string,string> officialBills=new Dictionary<string,string>();
        private bool readingOfficial;
        private bool syncing, showCount=true, byTurn, traceMoney;
        private string browsing, syncLabel="等待同步", openTurn, exportNotice;
        private int dimension;
        private Button back;
        private bool placed;
        private bool needsTrayFallback;

        private Monitor(string home, bool demo)
        {
            this.home = home;
            this.demo = demo;
            spool = Path.Combine(home, "spool");
            Directory.CreateDirectory(spool);
            Directory.CreateDirectory(home);
            prices = new Prices(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "prices.json"),home);
            try{priceBaseline=RuleFileStamp(PricePath);}catch(IOException){}catch(UnauthorizedAccessException){}
            ledger = new Ledger(Path.Combine(home, "usage.sqlite"));
            if(!demo)timings=new TimingStore(home);
            LoadPreferences();
            LoadBudgetHistory();
            InitQuota();
            Load(true);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            WindowAnchor.DpiAware();
            string mode = args.Length > 0 ? args[0] : "";
            if (mode != "" && mode != "--demo" && mode != "--smoke" && mode != "--verify-data" && mode != "--home" && mode != "--quota") return;
            if (mode != "" && (args.Length != 2 || !Path.IsPathRooted(args[1]))) return;
            string path = mode == "" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUsageMonitor", "Data") : Path.GetFullPath(args[1]);
            bool smoke = mode == "--smoke" || mode == "--verify-data";
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            using (var instance = new Mutex(false, "Local\\CodexUsageMonitor" + (smoke ? "Smoke" : mode == "--demo" ? "Demo" : "App")))
            {
                if (!instance.WaitOne(0)) return;
                try
                {
                    var monitor = new Monitor(path, mode == "--smoke" || mode == "--demo");
                    try
                    {
                        if (smoke) monitor.Smoke(mode == "--smoke");
                        else
                        {
                            monitor.Start(app);
                            if(mode=="--quota")
                            {
                                monitor.ShowPanel();
                                monitor.tabs.SelectedIndex=5;
                                monitor.ToggleWindow();
                            }
                            app.Run();
                        }
                    }
                    finally { monitor.ledger.Dispose(); }
                }
                catch (Exception error)
                {
                    if (smoke) File.WriteAllText(Path.Combine(path, "smoke-error.txt"), error.ToString());
                    else MessageBox.Show(error.Message, "Codex 用量监控", MessageBoxButton.OK, MessageBoxImage.Error);
                    Environment.ExitCode = 1;
                }
                finally { instance.ReleaseMutex(); }
            }
        }

        private void Start(Application app)
        {
            if (!demo)
            {
                tracking = new ActiveConversationTracker(home);
                observer=new DesktopPerformance();
                sync = new HistorySync(home,prices);
                conversation.ShowVisible(null, attempts);
            }
            capsule = new Window {
                Opacity=opacity/100d, Width = BarWidth, Height = 30, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true, Background = Brushes.Transparent
            };
            capsule.Resources = ControlTheme();
            capsule.Content = CreateCapsule();
            WindowAnchor.Configure(capsule);
            InitializeInteraction(app);
        }

        private Border CreateCapsule()
        {
            label = Text(CapsuleText(), fontSize, Ink);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.Margin = new Thickness(8, 0, 5, 0);
            var capsuleLayout = new DockPanel { LastChildFill = true };
            var wave = Pulse(14, Accent);
            DockPanel.SetDock(wave, Dock.Left);
            capsuleLayout.Children.Add(wave);
            var disclosure = new System.Windows.Shapes.Path {
                Data = Geometry.Parse("M 1,2 L 4,5 L 7,2"), Stroke = Muted, StrokeThickness = 1.3,
                Width = 9, Height = 7, VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(disclosure, Dock.Right);
            capsuleLayout.Children.Add(disclosure);
            performancePanel=CreatePerformanceField(true);
            DockPanel.SetDock(performancePanel,Dock.Right);
            capsuleLayout.Children.Add(performancePanel);
            capsuleLayout.Children.Add(label);
            DrawPerformance(performancePanel,PrimaryRow(Book(conversation.Focus.ThreadId)),false);
            var trigger = new Button {
                Content = capsuleLayout, Background = Brushes.Transparent, Foreground = Ink, BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 0, 8, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 0
            };
            AutomationProperties.SetName(trigger, "打开 Codex 用量监控");
            trigger.Click += (sender, evt) =>
            {
                hoverOpen.Stop();
                if(performancePanel.IsMouseOver){ShowPerformanceRequest();return;}
                if (panel != null && panel.IsVisible && !panelPreview && !detached) HidePanel();
                else ShowPanel();
            };
            capsuleShell = new Border {
                Background = CapsuleBackground(false), BorderBrush = Brush("#394B68"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(15), Child = trigger, SnapsToDevicePixels = true
            };
            return capsuleShell;
        }

        private void InitializeInteraction(Application app)
        {
            hoverOpen = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            hoverOpen.Tick += (sender, evt) => {
                hoverOpen.Stop();
                if (!detached && hover && placed && capsule.IsMouseOver && !performancePanel.IsMouseOver && (panel == null || !panel.IsVisible)) ShowPanel(true);
            };
            hoverClose = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            hoverClose.Tick += (sender, evt) => {
                hoverClose.Stop();
                if (panel == null || !panel.IsVisible || detached) return;
                bool targetForeground = WindowAnchor.GetForegroundWindow() == target;
                if (PanelVisibility.ShouldDismiss(panelPreview, capsule.IsMouseOver, panel.IsMouseOver,
                    panel.IsActive, false, targetForeground)) HidePanel();
            };
            capsule.MouseEnter += (sender, evt) => { hoverClose.Stop(); hoverOpen.Start(); };
            capsule.MouseLeave += (sender, evt) => { hoverOpen.Stop(); if (panelPreview) QueueDismiss(); };
            tray = new Forms.NotifyIcon {
                Icon = System.Drawing.SystemIcons.Information, Visible = demo, Text = demo ? "Codex 用量监控（示例）" : "Codex 用量监控"
            };
            tray.ContextMenuStrip = new Forms.ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("打开监控").Click += (sender, evt) => ShowPanel();
            tray.ContextMenuStrip.Items.Add("恢复标题栏胶囊").Click+=(sender,evt)=>hiddenUntil=DateTime.MinValue;
            tray.ContextMenuStrip.Items.Add("退出").Click += (sender, evt) => Shutdown();
            tray.DoubleClick += (sender, evt) => ShowPanel();
            app.Exit += (sender, evt) => {
                if (tracking != null) tracking.Dispose();
                if(observer!=null)observer.Dispose();
                tray.Visible = false; tray.Dispose(); timer.Stop(); hoverOpen.Stop(); hoverClose.Stop();
            };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            timer.Tick += (sender, evt) => Tick();
            timer.Start();
            Tick();
            if (demo) ShowPanel();
        }

        private async void Synchronize(bool force,string retry=null,string[] batch=null)
        {
            if(sync==null || syncing)return;
            syncing=true;
            bool changed=force;
            try
            {
                var result=await System.Threading.Tasks.Task.Run(()=>sync.Scan(force,retry,batch));
                if(closing)return;
                historyReady=true;
                if(result!=null)
                {
                    changed=true;
                    catalog=result;
                    Reconcile();
                    syncLabel="已同步 "+books.Values.Count(b=>!b.Child)+" 条主对话  ·  "+books.Values.Count(b=>!b.Child && b.Fee.HasValue)+" 条有估值"+
                        (sync.Failed>0?"  ·  "+sync.Failed+" 条重试中":"");
                }
            }
            catch(Exception){historyReady=false;changed=true;syncLabel="历史同步暂不可用，将自动重试"; }
            finally {syncing=false; nextSync=DateTime.UtcNow.AddSeconds(8);}
            if(changed && panel!=null && panel.IsVisible && !closing && !Searching())Refresh();
        }

        private void Reconcile()
        {
            books=HistorySync.Combine(catalog,attempts,prices);
            if(demo)
            {
                foreach(var demoBook in books.Values)
                {
                    int delay=0;
                    demoBook.Rows=demoBook.Rows.Select(r=>{
                        var copy=new UsageAttempt{Pre=r.Pre,Post=new Dictionary<string,object>(r.Post)};
                        copy.Post["utc"]=DateTime.UtcNow.AddMinutes(-(++delay)).ToString("o");
                        copy.Price=prices.Cost(copy);
                        if(copy.Pre!=null && copy.Duration>0)copy.Timing=new ResponseTiming{FirstMs=820+(delay-1)*35,Observed=true};
                        return copy;
                    }).ToList();
                    demoBook.Summarize();
                    if(demoBook.Rows.Count>0){demoBook.Created=demoBook.Rows.Last().Time.ToUnixTimeSeconds();demoBook.Updated=demoBook.Rows.First().Time.ToUnixTimeSeconds();}
                }
                foreach(var b in books.Values){b.ProjectKey="demo-main";b.Title=b.Id==DemoThread?"示例工作区":"示例对话 B";b.Total=b.Measured;}
                SeedProjects();
                var example=Book(DemoThread);
                if(example!=null)
                {
                    var parent=example;
                    for(int n=1;n<=3;n++)
                    {
                        var node=new HistoryThread{Id="demo-agent-"+n,Title=new[]{"代码审查","单元测试","结果整理"}[n-1],Child=true,Parent=parent.Id,Project=example.Project,ProjectKey=example.ProjectKey};
                        for(int j=0;j<3;j++)
                        {
                            var end=DateTime.UtcNow.AddSeconds(-155+19*j+8*n);
                            var row=new UsageAttempt{Pre=new Dictionary<string,object>{{"frequency",1000},{"tick",0}},
                                Post=new Dictionary<string,object>{{"thread",node.Id},{"turn","demo-turn-"+n},{"request","demo-call-"+j},{"agent","sample"},
                                {"model","gpt-6-sol"},{"status","completed"},{"input",2000*n},{"cached",1200*n},{"output",500},
                                {"utc",end.ToString("o")},{"frequency",1000},{"tick",5000+2000*n+j*1000}}};
                            row.Price=prices.Cost(row);node.Rows.Add(row);
                        }
                        node.Rows.Reverse();node.Summarize();node.Total=node.Measured;
                        node.Created=node.Rows.Last().Time.ToUnixTimeSeconds();node.Updated=node.Rows.First().Time.ToUnixTimeSeconds();
                        books[node.Id]=node;
                        parent.Children.AddRange(node.Rows);
                        if(parent!=example)example.Children.AddRange(node.Rows);
                        parent=n==1?node:example;
                    }
                    for(int i=0;i<6;i++)
                        example.Samples.Add(new WindowSample{Stamp=DateTimeOffset.UtcNow.AddMinutes(i-6).ToUnixTimeMilliseconds(),Used=5500+i*1500,Limit=32000});
                }
                syncLabel="示例数据 · 不访问本机历史";
            }
            foreach(var pair in imported)books[pair.Key]=pair.Value;
            lastRoundRequest=null;
            ResetTotals();
        }

        private HistoryThread Book(string id)
        {
            HistoryThread result;
            return id!=null && books.TryGetValue(id,out result)?result:null;
        }
        private HistoryThread SelectedBook { get { return Book(browsing??conversation.Focus.ThreadId); } }
        private void Browse(string id)
        {
            browsing=id; callsPage=0; selectedCall=openTurn=null; agent="全部"; period=0;
            drill=null; anomaly=0; taskScope=false;
            tabs.SelectedIndex=1; Refresh();
            ((ScrollViewer)((TabItem)tabs.Items[1]).Content).ScrollToHome();
        }

        private string bound;
        private IntPtr boundWindow;
        private void Bind(string id)
        {
            bound=id;boundWindow=target;
            if(id!=null && (ConversationFocus.NormalizeThreadId(id)==null || current.Reason!="ambiguous" || Book(id)==null || Book(id).Title!=current.Title)){bound=null;return;}
            if(id!=null){AuthorizeVisible(id);browsing=null;}
            visibleThread=id;
            conversation.ShowVisible(id,attempts);
            current=new ConversationSnapshot(id,current.Title,null,id==null?"ambiguous":"manual");
            Refresh();
        }
        private void Tick()
        {
            DateTime now = DateTime.UtcNow;
            QuotaTick(now);
            Warn(now);
            if(now>=nextSync && !demo)Synchronize(false);
            if (now >= nextImport)
            {
                nextImport = now.AddMilliseconds(performance || observeFirst?250:2000);
                if (HasSpoolEvent() && Load(false) && panel != null && panel.IsVisible && !Searching()) Refresh();
            }
            if (!demo && now >= nextHostCheck)
            {
                nextHostCheck = now.AddSeconds(1);
                bool knownWindowClosed = target != IntPtr.Zero && !WindowAnchor.IsWindow(target);
                if (knownWindowClosed)
                {
                    target = WindowAnchor.Find();
                    if (target == IntPtr.Zero) { Shutdown(); return; }
                }
                if (WindowAnchor.DesktopProcessExists()) absentSince = DateTime.MinValue;
                else if (absentSince == DateTime.MinValue) absentSince = now;
                else if (now - absentSince >= TimeSpan.FromSeconds(4)) { Shutdown(); return; }
            }
            var foreground = WindowAnchor.GetForegroundWindow();
            if (WindowAnchor.IsCodexWindow(foreground) && foreground != target)
            {
                if(!detached)HidePanel();
                target = foreground;
            }
            bool show = target != IntPtr.Zero &&
                (target == foreground || (panel != null && panel.IsVisible && new WindowInteropHelper(panel).Handle == foreground));
            if (tracking != null)
            {
                tracking.SetTarget(show || detached && panel!=null && panel.IsVisible ? target : IntPtr.Zero);
                var next = tracking.Current;
                if(bound!=null)
                {
                    var pinned=Book(bound);
                    if(target!=boundWindow || next.Reason!="ambiguous" || pinned==null || next.Title!=pinned.Title)bound=null;
                    else next=new ConversationSnapshot(bound,next.Title,pinned.Total>0?(long?)pinned.Total:null,"manual");
                }
                if (current.Id != next.Id || current.Reason != next.Reason || current.Title != next.Title || current.Tokens != next.Tokens)
                {
                    if (next.Id != visibleThread)
                    {
                        if(browsing==null && drill==null){callsPage = 0; selectedCall=openTurn=null;}
                        if(next.Id!=null && Book(next.Id)==null)nextSync=DateTime.MinValue;
                        scopeError = false;
                        if (next.Id != null) AuthorizeVisible(next.Id);
                    }
                    current = next;
                    visibleThread = next.Id;
                    conversation.ShowVisible(visibleThread, attempts);
                    if (panel != null && panel.IsVisible && !Searching()) Refresh();
                }
            }
            ObservePerformance(foreground==target?target:IntPtr.Zero,conversation.Focus.ThreadId);
            if(now>=nextPerformance || lastPerformanceThread!=conversation.Focus.ThreadId)
            {
                nextPerformance=now.AddMilliseconds(250);
                lastPerformanceThread=conversation.Focus.ThreadId;
                DrawPerformance(performancePanel,PrimaryRow(Book(lastPerformanceThread)),compactBar);
            }
            string summary = CapsuleText(compactBar);
            label.Foreground=CapsuleColor();
            if (label.Text != summary)
            {
                label.Text = summary;label.ToolTip=compactBar?CapsuleText():summary;
                var glow=new System.Windows.Media.Animation.DoubleAnimation(.65,1,TimeSpan.FromMilliseconds(350));
                glow.FillBehavior=System.Windows.Media.Animation.FillBehavior.Stop;
                label.BeginAnimation(UIElement.OpacityProperty,glow);
                bool running = Scoped().Any(row => row.Running);
                capsuleShell.Background = CapsuleBackground(running);
                capsuleShell.BorderBrush = running ? Brush("#4BBBA2") : Brush("#394B68");
            }
            bool canPlace = show && now>=hiddenUntil && WindowAnchor.Place(capsule, target, true,extraLeft,FitCapsule);
            if (canPlace && !placed) { capsule.Show(); WindowAnchor.Place(capsule, target, true,extraLeft,FitCapsule); }
            if (!canPlace && placed) capsule.Hide();
            if (!demo && !show && panelPreview) HidePanel();
            placed = canPlace;
            // The notification area is only a fallback when the Codex title bar is too narrow.
            if (show) needsTrayFallback = !canPlace;
            bool needTray = demo || needsTrayFallback || now<alertUntil;
            if (tray.Visible != needTray) tray.Visible = needTray;
        }

        private void QueueDismiss()
        {
            hoverClose.Stop();
            hoverClose.Start();
        }

        private void HidePanel()
        {
            RememberBounds();
            panelPreview = false;
            if (browsing!=null) {browsing=null;callsPage=0;openTurn=selectedCall=null;}
            drill=null;
            if (panel != null && panel.IsVisible) panel.Hide();
        }

        private void Shutdown()
        {
            RememberBounds();
            closing = true;
            Application.Current.Shutdown();
        }

        private bool HasSpoolEvent()
        {
            try{return Directory.EnumerateFiles(spool,"*.evt").Any();}
            catch(IOException){return true;}
            catch(UnauthorizedAccessException){return true;}
        }
        private bool Load(bool force)
        {
            try
            {
                int count = ledger.Import(spool);
                if (count==0 && (!force || tracking!=null)) return false;
                if (demo) Seed();
                attempts = ledger.Attempts(prices);
                if(timings!=null)foreach(var row in attempts)timings.Restore(row);
                Reconcile();
                if (tracking == null) conversation.Update(ledger.RecentConversation(), attempts);
                else conversation.ShowVisible(visibleThread, attempts);
                issue = null;
                return true;
            }
            catch (IOException error) { issue = error.Message; return true; }
            catch (UnauthorizedAccessException error) { issue = error.Message; return true; }
        }

        private Button windowToggle;
        private bool detached;
        private DateTime hiddenUntil;
        private Rect floatingBounds;
        private void RememberBounds()
        {
            if(!detached || panel==null || panel.WindowState!=WindowState.Normal)return;
            floatingBounds=new Rect(panel.Left,panel.Top,panel.ActualWidth,panel.ActualHeight);
            if(floatingBounds.Width<886 || floatingBounds.Height<395)return;
            try
            {
                File.WriteAllText(Path.Combine(home,"window.txt"),floatingBounds.ToString(Format));
            }
            catch(IOException){}
            catch(UnauthorizedAccessException){}
        }
        private void RestoreBounds()
        {
            try
            {
                var path=Path.Combine(home,"window.txt");
                if(File.Exists(path) && new FileInfo(path).Length<=160)
                {
                    var value=Rect.Parse(File.ReadAllText(path));
                    if(value.Width>=886 && value.Height>=395 && value.Width<=10000 && value.Height<=10000 &&
                        value.Left>=SystemParameters.VirtualScreenLeft && value.Top>=SystemParameters.VirtualScreenTop &&
                        value.Left+150<SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth &&
                        value.Top+90<SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight)
                    {panel.Left=value.Left;panel.Top=value.Top;panel.Width=value.Width;panel.Height=value.Height;}
                }
            }
            catch(Exception){ /* Keep the current visible position. */ }
        }
        private void ToggleWindow()
        {
            if(panel==null)return;
            RememberBounds();
            detached=!detached;
            panelPreview=false;
            panel.Topmost=false;
            hoverClose.Stop();
            panel.WindowState=WindowState.Normal;
            panel.WindowStyle=detached?WindowStyle.SingleBorderWindow:WindowStyle.None;
            panel.ResizeMode=detached?ResizeMode.CanResize:ResizeMode.NoResize;
            panel.MinWidth=detached?886:540;
            panel.ShowInTaskbar=detached;
            windowToggle.Content=detached?"收回面板":"独立窗口";
            if(detached)RestoreBounds();
            else
            {
                panel.Width=886;panel.Height=664;
                if(placed)WindowAnchor.PlacePanel(panel,capsule);
            }
            panel.Activate();
        }
        private void ShowPanel(bool preview = false)
        {
            if (panel == null)
            {
                panel = new Window {
                    Title = demo ? "Codex 用量监控 · 示例数据" : "Codex 用量监控",
                    Background = Page, Foreground = Ink, Width = 886, Height = 664,
                    MinWidth = 540, MinHeight = 395, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize
                };
                panel.Content = new Border { BorderThickness = new Thickness(1), BorderBrush = Track, Child = BuildPanel() };
                panel.SourceInitialized += (sender, evt) => UseDarkFrame(new WindowInteropHelper(panel).Handle);
                panel.Closing += (sender, evt) => { if (!closing) { evt.Cancel = true; HidePanel(); } };
                panel.KeyDown += (sender, evt) => { if (evt.Key == Key.Escape) HidePanel(); };
                panel.Deactivated += (sender, evt) => { if (!panelPreview && !detached) QueueDismiss(); };
                panel.PreviewMouseDown += (sender, evt) => {
                    if (panelPreview) { panelPreview = false; panel.Topmost = false; hoverClose.Stop(); panel.Activate(); }
                };
                panel.MouseEnter += (sender, evt) => { if (panelPreview) hoverClose.Stop(); };
                panel.MouseLeave += (sender, evt) => { if (panelPreview) QueueDismiss(); };
            }
            if(detached)preview=false;
            panelPreview = preview;
            panel.ShowActivated = !preview;
            panel.Topmost = preview;
            Load(true);
            if(preview)tabs.SelectedIndex=1;
            Refresh();
            panel.Show();
            if (placed && !detached) WindowAnchor.PlacePanel(panel, capsule);
            if (!preview){if(panel.WindowState==WindowState.Minimized)panel.WindowState=WindowState.Normal;panel.Activate();}
        }

        private FrameworkElement BuildPanel()
        {
            var root = new DockPanel { Background = Page, UseLayoutRounding = true, SnapsToDevicePixels = true, Resources = ControlTheme() };
            TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
            var header = new DockPanel { Margin = new Thickness(24, 17, 24, 12) };
            conversationTag = Text("", 12, Accent);
            conversationTag.TextWrapping = TextWrapping.NoWrap;
            conversationTag.TextTrimming = TextTrimming.CharacterEllipsis;
            var scopeGroup = new Border { MaxWidth = 380,
                Child = conversationTag, Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(6),
                Background = Brush("#1D2D48"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
            };
            DockPanel.SetDock(scopeGroup, Dock.Right);
            header.Children.Add(scopeGroup);
            var identity = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            identity.Children.Add(new Border {
                Width = 35, Height = 35, BorderThickness = new Thickness(1), BorderBrush = Brush("#344D77"),
                CornerRadius = new CornerRadius(10), Background = Brush("#1D2D48"), Margin = new Thickness(0, 0, 10, 0), Child = Pulse(17, Accent)
            });
            var title = Strong("Codex 用量监控", 18, Ink);
            title.TextWrapping = TextWrapping.NoWrap;
            identity.Children.Add(title);
            if (demo)
            {
                var sample = Tag("示例", Muted, Track);
                sample.Margin = new Thickness(8, 0, 0, 0);
                identity.Children.Add(sample);
            }
            back=Action("返回当前对话",true);
            back.Margin=new Thickness(14,0,0,0);
            back.Click+=(sender,e)=>Browse(null);
            identity.Children.Add(back);
            var pop=Link("独立窗口",()=>ToggleWindow());
            windowToggle=pop;
            pop.Margin=new Thickness(12,0,0,0);
            identity.Children.Add(pop);
            header.Children.Add(identity);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);
            tabs = new TabControl { Background = Page, Foreground = Ink };
            for (int i = 0; i < content.Length; i++)
            {
                content[i] = new ContentControl();
                var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content[i] };
                tabs.Items.Add(new TabItem { Header = TabLabel(i), Content = scroll });
            }
            tabs.SelectedIndex=1;
            tabs.SelectionChanged+=(sender,e)=>{if(e.Source==tabs)Refresh();};
            root.Children.Add(tabs);
            Refresh();
            return root;
        }

        private void Refresh()
        {
            if (tabs == null) return;
            var selected=SelectedBook;
            bool pinned=browsing!=null;
            back.Visibility=pinned?Visibility.Visible:Visibility.Collapsed;
            conversationTag.Text=pinned?"历史账单   /   "+(selected==null?"不可用":selected.Title):
                conversation.Focus.ThreadId==null?current.State:"当前对话   /   "+(current.Title??(demo?"示例工作区":conversation.Focus.ThreadId.Substring(0,8)));
            if(bound!=null && !pinned)conversationTag.Text="手动绑定   /   "+current.Title;
            conversationTag.ToolTip=browsing??conversation.Focus.ThreadId;
            conversationTag.Foreground=pinned?Violet:conversation.Focus.ThreadId==null?Warm:Accent;
            var rows=selected!=null?selected.Rows:new List<UsageAttempt>();
            int index=tabs.SelectedIndex;
            if(index<0)return;
            if(index==0)conversationTag.Text="全局账单   /   按请求时间";
            if(index==5)conversationTag.Text="账户额度   /   API 等值估算";
            if(index==7 && insight==3 && reviewGlobal)conversationTag.Text="全局核对   /   按请求时间";
            if(index==3 && drill!=null)conversationTag.Text="全局明细   /   "+drill;
            if(prices.Current)conversationTag.Text=(index==5?"按历史价  /  ":"当前价试算  /  ")+conversationTag.Text;
            switch(index)
            {
                case 0: content[index].Content=Dashboard();break;
                case 1: content[index].Content=Live(rows);break;
                case 2: content[index].Content=Stats(rows);break;
                case 3: content[index].Content=Calls(rows);break;
                case 4: content[index].Content=HistoryPage();break;
                case 5: content[index].Content=QuotaPage();break;
                case 6: content[index].Content=Settings();break;
                case 7: content[index].Content=Insights();break;
            }
        }

        private IEnumerable<UsageAttempt> Scoped()
        {
            var book=Book(conversation.Focus.ThreadId);
            return book==null?attempts.Where(conversation.Includes):book.Rows;
        }

        private void AuthorizeVisible(string id)
        {
            // Preserve the existing approved hook's thread allowlist format.
            var file = Path.Combine(home, "threads.txt");
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length > 65496) { scopeError = true; return; }
                if (!File.Exists(file) || !File.ReadLines(file).Contains(id, StringComparer.OrdinalIgnoreCase))
                    File.AppendAllLines(file, new[] { id });
            }
            catch (IOException) { scopeError = true; }
            catch (UnauthorizedAccessException) { scopeError = true; }
        }

        private void SeedProjects()
        {
            var names=new[]{"文档检索","代码审查","数据分析"};
            var counts=new[]{5,12,8,19,15,26,21};
            for(int projectId=0;projectId<names.Length;projectId++)
            {
                string id=(projectId+1)+"0000000-0000-4000-8000-000000000003";
                var b=new HistoryThread{Id=id,Title=names[projectId]+" · 示例任务",ProjectKey="demo-"+projectId,Project=names[projectId]};
                for(int day=0;day<7;day++)
                for(int n=0;n<counts[day]-projectId*2;n++)
                {
                    var time=Today.AddDays(day-6).AddMinutes(day==6?0:9*60+n*17);
                    if(projectId==2 && day==2 && n==0)time=Today.AddDays(-5).AddHours(18);
                    var row=new UsageAttempt{Post=new Dictionary<string,object>{
                        {"thread",id},{"turn","example-"+day+"-"+n/3},{"request",day+"-"+n},{"status","completed"},
                        {"input",9000+day*1100+n*460},{"cached",7500+n*380},{"cacheWrite",1000},{"output",1100+day*200},
                        {"model",projectId==2 && (day<2 || (day==2 && n==0))?"demo-pro":projectId==0?"gpt-6.3-astra":"gpt-6-sol"},{"utc",new DateTimeOffset(time,DisplayZone).UtcDateTime.ToString("o")}}};
                    row.Price=prices.Cost(row);
                    b.Rows.Add(row);
                }
                b.Rows=b.Rows.OrderByDescending(r=>r.Time).ToList();
                b.Summarize();b.Total=b.Measured;
                b.Created=b.Rows.Last().Time.ToUnixTimeSeconds();b.Updated=b.Rows.First().Time.ToUnixTimeSeconds();
                books[id]=b;
            }
        }

        private void Seed()
        {
            if (ledger.Attempts(prices).Count > 0) return;
            var now = DateTime.UtcNow;
            var rates = new[] { 12000, 18000, 25000 };
            for (int i = 0; i < rates.Length; i++)
            {
                var exact = new Dictionary<string, object> {
                    { "v", 1 }, { "thread", DemoThread }, { "turn", "turn-" + i }, { "request", "req-" + i }, { "project", "示例工作区" },
                    { "attempt", 1 }, { "model", "gpt-6-sol" }, { "tier", "standard" }, { "frequency", 1000L },
                    { "tick", 10000L }, { "event", "PreModelRequest" }, { "utc", now.AddMinutes(-i - 1).AddSeconds(-3).ToString("o") }
                };
                if (i == 1) exact["agent"] = "sub-agent-sample";
                ledger.Put(exact);
                exact["event"] = "PostModelRequest";
                exact["status"] = "completed";
                exact["utc"] = now.AddMinutes(-i - 1).ToString("o");
                exact["tick"] = 13000L;
                exact["input"] = rates[i];
                exact["cached"] = 4000;
                exact["output"] = 1000;
                ledger.Put(exact);
                ledger.Put(exact); // A replay must not inflate the estimate.
                if (i == 2)
                {
                    exact["thread"] = "00000000-0000-4000-8000-000000000002";
                    exact["request"] = "other-thread";
                    ledger.Put(exact);
                }
            }
            ledger.Put(new Dictionary<string, object> {
                { "v", 1 }, { "thread", DemoThread }, { "event", "ConversationBound" }, { "utc", now.ToString("o") }
            });
        }

        private void Render(FrameworkElement element, Size size, string filename)
        {
                var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                image.Render(element);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using (var file = File.Create(Path.Combine(home, filename))) png.Save(file);
        }

        private void Smoke(bool requireFixtures)
        {
            if(requireFixtures)
            {
                var previous=slots;
                foreach(var preset in Presets)
                {
                    slots=preset;
                    string caption=CapsuleText();
                    if(string.IsNullOrEmpty(caption) || (preset.Contains(6) && (!caption.Contains("5h") || !caption.Contains("每周"))))
                        throw new InvalidDataException("Capsule preset is missing metrics");
                }
                slots=previous;
            }
            var preview = CreateCapsule();
            preview.Resources = ControlTheme();
            Size bar = new Size(BarWidth,30);
            preview.Measure(bar);
            preview.Arrange(new Rect(bar));
            preview.UpdateLayout();
            Render(preview,bar,"capsule.png");
            if(requireFixtures)
            {
                var previous=slots;
                slots=new[]{1,2,6,7};
                var extended=CreateCapsule();extended.Resources=ControlTheme();
                foreach(int width in new[]{560,430})
                {
                    var w=FitCapsule(width);
                    if(w<=0 || w>width)throw new InvalidDataException("Capsule does not fit");
                    var shape=new Size(w,30);
                    extended.Measure(shape);extended.Arrange(new Rect(shape));extended.UpdateLayout();
                    Render(extended,shape,"five-"+width+".png");
                }
                slots=previous;compactBar=false;
            }
            var panelRoot = BuildPanel();
            Size size = new Size(884, 662);
            var report = new List<string>();
            var selected = Scoped().ToList();
            if (requireFixtures && (attempts.Count != 4 || selected.Count != 3 || selected.Sum(row => row.Total) != 58000 || selected.Sum(row => row.Price) != 0.1184m))
                throw new InvalidDataException("Conversation or fee check failed: " + selected.Count + " / " + selected.Sum(row => row.Total));
            if (!requireFixtures && (selected.Count == 0 || !selected.Any(row => row.Total.HasValue && row.Price.HasValue)))
                throw new InvalidDataException("没有收到可计价的 Codex 请求记录。");
            for (int i = 0; i < content.Length; i++)
            {
                tabs.SelectedIndex = i;
                panelRoot.Measure(size);
                panelRoot.Arrange(new Rect(size));
                panelRoot.UpdateLayout();
                Render(panelRoot,size,"panel-" + (i + 1) + ".png");
                if (!(content[i].Content is StackPanel) || ((StackPanel)content[i].Content).Children.Count == 0)
                    throw new InvalidDataException("Panel has no renderable controls: " + PageNames[i]);
                report.Add(PageNames[i]);
            }
            if(requireFixtures)
            {
                for(int page=1;page<=10;page++)
                {
                    if(page<=3)Inspect(page);
                    else if(page<=6)Configure(page-3);
                    else if(page==9){overview=0;OpenReview();}
                    else if(page==10)RenderPreviewFixture();
                    else {overview=page-6;tabs.SelectedIndex=0;Refresh();}
                    panelRoot.Measure(size);panelRoot.Arrange(new Rect(size));panelRoot.UpdateLayout();
                    Render(panelRoot,size,"extra-"+page+".png");
                }
            }
            File.WriteAllText(Path.Combine(home, "smoke-result.json"), Ledger.Json.Serialize(new {
                panels = report, indexTokens = current.Tokens, priced = selected.Count(r=>r.Price.HasValue), attempts = selected.Count, allAttempts = attempts.Count, tokens = selected.Sum(row => row.Total), usd = selected.Sum(row => row.Price),
                records = selected.Select(row => new { model = row.Model, input = row.Input, cached = row.Cached, output = row.Output, tokens = row.Total, usd = row.Price }),
                source = requireFixtures ? "synthetic" : "hook"
            }));
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private static void UseDarkFrame(IntPtr handle)
        {
            int enabled = 1;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
        }

        private static Brush CapsuleBackground(bool running)
        {
            var brush = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(running ? "#163633" : "#1A2943"),
                (Color)ColorConverter.ConvertFromString("#151B25"), 12);
            brush.Freeze();
            return brush;
        }

        private static ShapePath Pulse(double width, Brush color)
        {
            return new ShapePath {
                Data = Geometry.Parse("M 0,8 H 4 L 7,2 L 11,14 L 14,6 L 16,8 H 20"),
                Width = width, Height = width * .65, Stretch = Stretch.Uniform,
                Stroke = color, StrokeThickness = width >= 100 ? 2 : 1.6, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
        }

        internal static SolidColorBrush Brush(string hex)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            brush.Freeze();
            return brush;
        }

        internal static TextBlock Text(string value, double size, Brush color)
        {
            return new TextBlock { Text = value, Foreground = color, FontSize = size, FontFamily = UiFont, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        }

        private static TextBlock Strong(string value, double size, Brush color)
        {
            var text = Text(value, size, color);
            text.FontWeight = FontWeights.SemiBold;
            return text;
        }

        private static TextBlock Value(string value, double size, Brush color)
        {
            var text = Strong(value, size, color);
            text.FontFamily = NumberFont;
            return text;
        }

        private static TextBlock Right(TextBlock text)
        {
            text.TextAlignment = TextAlignment.Right;
            return text;
        }

        private static TextBlock Truncated(string value, double size, Brush color)
        {
            var text = Text(value, size, color);
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            text.TextWrapping = TextWrapping.NoWrap;
            text.ToolTip = value;
            return text;
        }

        private static TextBlock Note(string value, Brush color)
        {
            var text = Text(value, 12, color);
            text.Margin = new Thickness(0, 4, 0, 4);
            return text;
        }

        private static StackPanel View() { return new StackPanel { Margin = new Thickness(24, 15, 24, 12) }; }

        private static TextBlock Heading(string value)
        {
            var result = Strong(value, 14, Ink);
            result.Margin = new Thickness(0, 0, 0, 8);
            return result;
        }

        private static StackPanel Section(string title)
        {
            var stack = new StackPanel();
            stack.Children.Add(Heading(title));
            return stack;
        }

        private static Border Tag(string label, Brush foreground, Brush background)
        {
            return new Border {
                Background = background, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center, Child = Strong(label, 11, foreground)
            };
        }

        private static Border Card(UIElement contents) { return Card(contents, new Thickness(16, 14, 16, 14)); }

        private static Border Card(UIElement contents, Thickness padding)
        {
            return new Border {
                Background = Surface, BorderBrush = Track, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Padding = padding, Child = contents
            };
        }

        private static Grid Split(FrameworkElement left, FrameworkElement right)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(left);
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
            return grid;
        }

        private static DockPanel Toolbar(string title, FrameworkElement filter)
        {
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(filter, Dock.Right);
            bar.Children.Add(filter);
            bar.Children.Add(Strong(title, 15, Ink));
            return bar;
        }

        private static Button Action(string title, bool primary)
        {
            var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left };
            if (primary)
            {
                button.Background = Brush("#213557");
                button.BorderBrush = Brush("#345387");
                button.Foreground = Accent;
            }
            return button;
        }

        private static string Num(long? value) { return value.HasValue ? value.Value.ToString("N0", Format) : "—"; }
        private string Money(decimal value) { return (cny?"¥":"US$") + ConvertMoney(value).ToString("0.0000##", Format); }
        private string Cost(decimal? value) { return value.HasValue ? Money(value.Value) : "暂无估值"; }


        private static ResourceDictionary ControlTheme()
        {
            return (ResourceDictionary)XamlReader.Parse(@"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
    <SolidColorBrush x:Key='ControlFill' Color='#212937'/>
    <SolidColorBrush x:Key='ControlBorder' Color='#323D50'/>
    <SolidColorBrush x:Key='ControlText' Color='#F2F5FC'/>
    <SolidColorBrush x:Key='SubtleText' Color='#A3AEC1'/>
    <SolidColorBrush x:Key='Highlight' Color='#96B9FF'/>
    <SolidColorBrush x:Key='Hover' Color='#29354B'/>
    <SolidColorBrush x:Key='Selected' Color='#213557'/>
    <FontFamily x:Key='UiFont'>Segoe UI Variable Text, Microsoft YaHei UI</FontFamily>
    <Style x:Key='ControlType' TargetType='{x:Type Control}'>
        <Setter Property='FontFamily' Value='{StaticResource UiFont}'/>
        <Setter Property='FontSize' Value='13'/>
        <Setter Property='Foreground' Value='{StaticResource ControlText}'/>
    </Style>

    <Style TargetType='{x:Type Button}' BasedOn='{StaticResource ControlType}'>
        <Setter Property='Background' Value='{StaticResource ControlFill}'/>
        <Setter Property='BorderBrush' Value='{StaticResource ControlBorder}'/>
        <Setter Property='BorderThickness' Value='1'/>
        <Setter Property='Padding' Value='12,4'/>
        <Setter Property='MinHeight' Value='30'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='{x:Type Button}'>
                    <Border x:Name='Chrome' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='8' Padding='{TemplateBinding Padding}'>
                        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center' RecognizesAccessKey='True'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Chrome' Property='Background' Value='{StaticResource Hover}'/></Trigger>
                        <Trigger Property='IsPressed' Value='True'><Setter TargetName='Chrome' Property='Background' Value='#2D4670'/></Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Chrome' Property='BorderBrush' Value='{StaticResource Highlight}'/><Setter TargetName='Chrome' Property='BorderThickness' Value='1'/></Trigger>
                        <Trigger Property='IsEnabled' Value='False'><Setter TargetName='Chrome' Property='Opacity' Value='.5'/></Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType='{x:Type TabControl}'>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='{x:Type TabControl}'>
                    <Grid>
                        <Grid.RowDefinitions><RowDefinition Height='Auto'/><RowDefinition Height='*'/></Grid.RowDefinitions>
                        <Border Margin='24,0,24,0' BorderBrush='#2A313D' BorderThickness='0,0,0,1'>
                            <StackPanel IsItemsHost='True' Orientation='Horizontal' KeyboardNavigation.TabIndex='1'/>
                        </Border>
                        <ContentPresenter Grid.Row='1' ContentSource='SelectedContent' KeyboardNavigation.TabIndex='2'/>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType='{x:Type TabItem}' BasedOn='{StaticResource ControlType}'>
        <Setter Property='Padding' Value='6,0'/>
        <Setter Property='MinHeight' Value='36'/>
        <Setter Property='Margin' Value='0,0,9,0'/>
        <Setter Property='Foreground' Value='{StaticResource SubtleText}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='{x:Type TabItem}'>
                    <Border x:Name='Chrome' Background='Transparent' BorderThickness='0,0,0,2' BorderBrush='Transparent' CornerRadius='2' Padding='{TemplateBinding Padding}'>
                        <ContentPresenter ContentSource='Header' RecognizesAccessKey='True' HorizontalAlignment='Center' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Chrome' Property='Background' Value='{StaticResource Hover}'/></Trigger>
                        <Trigger Property='IsSelected' Value='True'>
                            <Setter TargetName='Chrome' Property='Background' Value='Transparent'/>
                            <Setter TargetName='Chrome' Property='BorderBrush' Value='{StaticResource Highlight}'/>
                            <Setter Property='FontWeight' Value='SemiBold'/>
                            <Setter Property='Foreground' Value='{StaticResource Highlight}'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Chrome' Property='BorderBrush' Value='{StaticResource Highlight}'/></Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType='{x:Type CheckBox}' BasedOn='{StaticResource ControlType}'>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='{x:Type CheckBox}'>
                    <StackPanel Orientation='Horizontal' Background='Transparent' VerticalAlignment='Center'>
                        <Border x:Name='Pill' Width='31' Height='17' Background='#303849' BorderBrush='#505E78' BorderThickness='1' CornerRadius='9' VerticalAlignment='Center' Padding='2,0'>
                            <Ellipse x:Name='Knob' Width='9' Height='9' Fill='{StaticResource SubtleText}' HorizontalAlignment='Left' VerticalAlignment='Center'/>
                        </Border>
                        <ContentPresenter Margin='8,5,0,5' VerticalAlignment='Center'/>
                    </StackPanel>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsChecked' Value='True'>
                            <Setter TargetName='Pill' Property='Background' Value='#315FB0'/>
                            <Setter TargetName='Knob' Property='Fill' Value='{StaticResource Highlight}'/>
                            <Setter TargetName='Knob' Property='HorizontalAlignment' Value='Right'/>
                        </Trigger>
                        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Pill' Property='BorderBrush' Value='{StaticResource Highlight}'/></Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Pill' Property='BorderBrush' Value='{StaticResource Highlight}'/></Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType='{x:Type ProgressBar}'>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='{x:Type ProgressBar}'>
                    <Grid>
                        <Border x:Name='PART_Track' Background='{TemplateBinding Background}' CornerRadius='3'/>
                        <Border x:Name='PART_Indicator' Background='{TemplateBinding Foreground}' CornerRadius='3' HorizontalAlignment='Left'/>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='ScrollPage' TargetType='{x:Type RepeatButton}'>
        <Setter Property='Focusable' Value='False'/>
        <Setter Property='IsTabStop' Value='False'/>
        <Setter Property='Template'>
            <Setter.Value><ControlTemplate TargetType='{x:Type RepeatButton}'><Border Background='Transparent'/></ControlTemplate></Setter.Value>
        </Setter>
    </Style>
    <Style TargetType='{x:Type ScrollBar}'>
        <Setter Property='Width' Value='10'/>
        <Setter Property='Background' Value='#151921'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='{x:Type ScrollBar}'>
                    <Border Background='{TemplateBinding Background}'>
                        <Track x:Name='PART_Track' IsDirectionReversed='True'>
                            <Track.DecreaseRepeatButton><RepeatButton x:Name='Back' Style='{StaticResource ScrollPage}' Command='ScrollBar.PageUpCommand'/></Track.DecreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb x:Name='Handle' MinHeight='18'>
                                    <Thumb.Template>
                                        <ControlTemplate TargetType='{x:Type Thumb}'>
                                            <Border x:Name='Chrome' Margin='2' Background='#43516A' CornerRadius='3'/>
                                            <ControlTemplate.Triggers>
                                                <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Chrome' Property='Background' Value='#8497B6'/></Trigger>
                                                <Trigger Property='IsDragging' Value='True'><Setter TargetName='Chrome' Property='Background' Value='{StaticResource Highlight}'/></Trigger>
                                            </ControlTemplate.Triggers>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                            <Track.IncreaseRepeatButton><RepeatButton x:Name='Forward' Style='{StaticResource ScrollPage}' Command='ScrollBar.PageDownCommand'/></Track.IncreaseRepeatButton>
                        </Track>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='Orientation' Value='Horizontal'>
                            <Setter TargetName='PART_Track' Property='IsDirectionReversed' Value='False'/>
                            <Setter TargetName='Handle' Property='MinHeight' Value='0'/>
                            <Setter TargetName='Handle' Property='MinWidth' Value='18'/>
                            <Setter TargetName='Back' Property='Command' Value='ScrollBar.PageLeftCommand'/>
                            <Setter TargetName='Forward' Property='Command' Value='ScrollBar.PageRightCommand'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
        <Style.Triggers>
            <Trigger Property='Orientation' Value='Horizontal'><Setter Property='Width' Value='Auto'/><Setter Property='Height' Value='10'/></Trigger>
        </Style.Triggers>
    </Style>

    <Style TargetType='{x:Type ToolTip}' BasedOn='{StaticResource ControlType}'>
        <Setter Property='Background' Value='{StaticResource ControlFill}'/>
        <Setter Property='BorderBrush' Value='{StaticResource ControlBorder}'/>
    </Style>
</ResourceDictionary>");
        }
    }
}
