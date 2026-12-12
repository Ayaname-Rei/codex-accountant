using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Interop;

namespace CodexUsageMonitor
{
    // Optional interactive-desktop test. UIA is tested against this process only.
    internal static class DesktopTimingTests
    {
        private sealed class Block : StackPanel
        {
            public string Marker;
            internal Block(string marker){Marker=marker;}
            protected override AutomationPeer OnCreateAutomationPeer(){return new BlockPeer(this);}
        }
        private sealed class BlockPeer : FrameworkElementAutomationPeer
        {
            public BlockPeer(Block owner):base(owner){}
            protected override string GetClassNameCore(){return ((Block)Owner).Marker;}
            protected override AutomationControlType GetAutomationControlTypeCore(){return AutomationControlType.Group;}
        }

        [STAThread]
        public static int Main()
        {
            var app=new Application();
            int result=1;
            var window=new Window{WindowStyle=WindowStyle.None,ShowActivated=false,ShowInTaskbar=false,
                Width=180,Height=100,AllowsTransparency=true,Opacity=0,IsHitTestVisible=false,Left=12,Top=12};
            var group=new Block("electron:transcript-description-color");
            var turn=new Block("relative shrink-0");
            group.Children.Add(turn);
            var user=new Block("bg-user-message");
            user.Children.Add(new TextBlock{Text="Synthetic prompt"});
            turn.Children.Add(user);
            window.Content=group;
            var paragraph=new Block("Paragraph-Test");
            var output=new TextBlock{Text="A"};
            paragraph.Children.Add(output);
            window.ContentRendered+=(sender,args)=>{
                var hwnd=new WindowInteropHelper(window).Handle;
                var worker=new Thread(()=>{
                    try
                    {
                        var root=AutomationElement.FromHandle(hwnd);
                        var detector=new TailDetector();
                        if(DesktopPerformance.CurrentTurn(root)==null)throw new Exception("Test turn missing");
                        if(DesktopPerformance.Inspect(root,detector,"sample")!=null)throw new Exception("User content counted");
                        window.Dispatcher.Invoke(new Action(()=>{turn.Children.Add(paragraph);window.UpdateLayout();}));
                        Thread.Sleep(120);
                        if(DesktopPerformance.Inspect(root,detector,"sample")!=null)throw new Exception("Premature reading");
                        window.Dispatcher.Invoke(new Action(()=>{output.Text="A longer response";window.UpdateLayout();}));
                        Thread.Sleep(120);
                        var signal=DesktopPerformance.Inspect(root,detector,"sample");
                        if(signal==null || signal.Confirmed<=signal.At)throw new Exception("Streaming block not observed");
                        if(DesktopPerformance.Inspect(root,detector,"sample")!=null)throw new Exception("Duplicate reading");
                        Console.WriteLine("PASS UI Automation: user bubble ignored, assistant growth confirmed, first timestamp stable");
                        result=0;
                    }
                    catch(Exception e){Console.WriteLine(e.ToString());}
                    finally{window.Dispatcher.BeginInvoke(new Action(()=>app.Shutdown()));}
                }){IsBackground=true};
                worker.SetApartmentState(ApartmentState.MTA);
                worker.Start();
            };
            var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(12)};
            timer.Tick+=(sender,args)=>app.Shutdown();
            timer.Start();
            app.Run(window);
            return result;
        }
    }
}
