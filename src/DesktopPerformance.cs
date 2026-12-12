using System;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;
using System.Windows.Automation;

namespace CodexUsageMonitor
{
    // Only a newly appearing assistant block that grows on a later observation can carry latency.
    // Runtime IDs and lengths stay in memory. A re-mounted transcript starts from a fresh baseline.
    internal sealed class TailDetector
    {
        private string block;
        private long baseline,first;
        private int length;
        private bool confirmed;
        internal bool NeedsLength(string id){return block!=id || !confirmed;}
        internal VisualSignal Observe(string thread,string id,int size,long tick)
        {
            if(baseline==0){baseline=tick;block=id;length=size;confirmed=true;return null;}
            // A later paragraph cannot be the first text of a request that already had a block.
            // This also covers a one-shot first paragraph whose growth could not be verified.
            if(block!=id && first>baseline)baseline=first;
            if(id==null){block=null;first=0;return null;}
            if(block!=id)
            {
                first=tick;block=id;length=size;confirmed=false;
                return null;
            }
            if(!confirmed && size>length && first>baseline && tick>first)
            {
                confirmed=true;
                return new VisualSignal{Thread=thread,Since=baseline,At=first,Confirmed=tick};
            }
            return null;
        }
    }

    internal sealed class DesktopPerformance : IDisposable
    {
        private readonly object gate=new object();
        private IntPtr target;
        private string thread;
        private int generation;
        private volatile bool stop;
        private volatile bool busy;
        private long lastWake;
        private void OnStructureChanged(object sender,StructureChangedEventArgs args)
        {
            long at=Stopwatch.GetTimestamp();
            long previous=Interlocked.Read(ref lastWake);
            if(!stop && at-previous>Stopwatch.Frequency/15 && Interlocked.CompareExchange(ref lastWake,at,previous)==previous)
                wake.Set();
        }
        private void Unwatch(AutomationElement element)
        {
            if(element==null)return;
            try{Automation.RemoveStructureChangedEventHandler(element,OnStructureChanged);}
            catch(Exception){} // A closed desktop window may already be gone.
        }
        internal void Activity(bool active)
        {
            if(active && !busy)wake.Set();
            busy=active;
        }
        private readonly List<VisualSignal> pending=new List<VisualSignal>();
        private readonly AutoResetEvent wake=new AutoResetEvent(false);
        internal DesktopPerformance()
        {
            var worker=new Thread(Run){Name="Codex visible response timing",IsBackground=true};
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }
        internal void Follow(IntPtr window,string id)
        {
            lock(gate){target=window;thread=id;generation++;pending.Clear();}
            wake.Set();
        }
        internal VisualSignal[] Drain()
        {
            lock(gate){var result=pending.ToArray();pending.Clear();return result;}
        }
        public void Dispose(){stop=true;wake.Set();}
        internal static AutomationElement FindTranscript(IntPtr hwnd)
        {
            if(!WindowAnchor.IsCodexWindow(hwnd))return null;
            var root=AutomationElement.FromHandle(hwnd);
            if(root==null)return null;
            var cache=new CacheRequest();
            cache.Add(AutomationElement.ClassNameProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            AutomationElement match=null;
            using(cache.Activate())
            {
                foreach(AutomationElement item in root.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Group)))
                {
                    if(item.Cached.IsOffscreen || !(item.Cached.ClassName??"").Contains("transcriptContent-"))continue;
                    if(match!=null)return null;
                    match=item;
                }
            }
            return match;
        }
        internal static bool Markdown(string css)
        {
            return (css??"").Split(' ').Any(c=>c.StartsWith("Paragraph-",StringComparison.Ordinal) ||
                c.StartsWith("Heading-",StringComparison.Ordinal) || c.StartsWith("List-",StringComparison.Ordinal));
        }
        internal static AutomationElement CurrentTurn(AutomationElement transcript)
        {
            var walker=TreeWalker.RawViewWalker;
            var group=walker.GetLastChild(transcript);
            if(group==null || !(group.Current.ClassName??"").Contains("transcript-description-color"))return null;
            var turn=walker.GetLastChild(group);
            if(turn==null || !(turn.Current.ClassName??"").Contains("shrink-0"))return null;
            return turn;
        }
        internal static VisualSignal Inspect(AutomationElement transcript,TailDetector detector,string id)
        {
            var walker=TreeWalker.RawViewWalker;
            var turn=CurrentTurn(transcript);
            if(turn==null)return null;
            // Never descend through a user bubble, activity header, command result or composer.
            var child=walker.GetLastChild(turn);
            for(int n=0;child!=null && n<10;n++,child=walker.GetPreviousSibling(child))
            {
                string css=child.Current.ClassName??"";
                if(css.Contains("bg-user-message"))break;
                if(!Markdown(css))continue;
                if(child.Current.IsOffscreen)return null;
                var key=string.Join(".",child.GetRuntimeId());
                if(!detector.NeedsLength(key))return null;
                var text=child.Current.ControlType==ControlType.Text?child:child.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Text));
                if(text==null || text.Current.IsOffscreen || text.Current.BoundingRectangle.IsEmpty)return null;
                // Inspect only the length of the visible assistant fragment, never store raw content.
                int size=(text.Current.Name??"").Trim().Length;
                if(size==0)return null;
                return detector.Observe(id,key,size,Stopwatch.GetTimestamp());
            }
            return detector.Observe(id,null,0,Stopwatch.GetTimestamp());
        }
        private void Run()
        {
            int last=-1;
            AutomationElement transcript=null;
            var detector=new TailDetector();
            DateTime retry=DateTime.MinValue;
            while(!stop)
            {
                int version;string id;IntPtr hwnd;
                lock(gate){version=generation;id=thread;hwnd=target;}
                if(version!=last)
                {
                    Unwatch(transcript);detector=new TailDetector();transcript=null;last=version;retry=DateTime.MinValue;
                }
                if(hwnd==IntPtr.Zero || WindowAnchor.GetForegroundWindow()!=hwnd || DateTime.UtcNow<retry)
                {wake.WaitOne(250);continue;}
                try
                {
                    if(transcript==null)
                    {
                        transcript=FindTranscript(hwnd);
                        if(transcript!=null)
                        {
                            try{Automation.AddStructureChangedEventHandler(transcript,TreeScope.Subtree,OnStructureChanged);}
                            catch(Exception){} // The periodic sample still works without provider notifications.
                        }
                    }
                    if(transcript==null){retry=DateTime.UtcNow.AddSeconds(4);continue;}
                    var sample=Inspect(transcript,detector,id);
                    if(sample!=null && WindowAnchor.GetForegroundWindow()==hwnd)
                        lock(gate){if(version==generation && pending.Count<32)pending.Add(sample);}
                }
                catch(Exception)
                {
                    Unwatch(transcript);transcript=null;detector=new TailDetector();retry=DateTime.UtcNow.AddSeconds(1);
                }
                wake.WaitOne(busy?115:900);
            }
            Unwatch(transcript);
        }
    }
}
