using System;
using System.Threading;

namespace CodexUsageMonitor
{
    internal sealed class ConversationSnapshot
    {
        internal static readonly ConversationSnapshot Waiting = new ConversationSnapshot(null, null, null, "waiting");
        internal readonly string Id, Title, Reason;
        internal readonly long? Tokens;
        internal ConversationSnapshot(string id, string title, long? tokens, string reason)
        {
            Id = id; Title = title; Tokens = tokens; Reason = reason;
        }
        internal string State
        {
            get
            {
                if (Id != null) return "正在跟随";
                switch (Reason)
                {
                    case "waiting": return "正在识别对话";
                    case "title-unavailable": return "等待对话标题";
                    case "ambiguous": return "存在同名对话";
                    case "no-match": case "missing-id": return "等待索引更新";
                    default: return "对话索引不可用";
                }
            }
        }
    }

    internal sealed class ActiveConversationTracker : IDisposable
    {
        private readonly object gate = new object();
        private readonly string directory;
        private IntPtr target;
        private int generation;
        private ConversationSnapshot selected = ConversationSnapshot.Waiting;
        private long observedAt;
        private volatile bool stopping;

        internal ActiveConversationTracker(string directory)
        {
            this.directory = directory;
            var worker = new Thread(Run) { IsBackground = true, Name = "Codex usage conversation metadata" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        internal void SetTarget(IntPtr window)
        {
            lock (gate)
            {
                if (target == window) return;
                target = window;
                generation++;
                selected = ConversationSnapshot.Waiting;
                observedAt = 0;
            }
        }

        internal ConversationSnapshot Current
        {
            get
            {
                lock (gate) return DateTime.UtcNow.Ticks - observedAt < TimeSpan.FromSeconds(3).Ticks
                    ? selected : ConversationSnapshot.Waiting;
            }
        }

        private void Publish(int version, ConversationSnapshot snapshot)
        {
            lock (gate)
            {
                if (version != generation) return;
                selected = snapshot;
                observedAt = DateTime.UtcNow.Ticks;
            }
        }

        private static string Read(IntPtr window,out string hint)
        {
            try { return DesktopConversationTitle.Read(window,out hint); }
            catch (Exception) {hint=null;return null; }
        }

        private void Run()
        {
            using (var catalog = new LocalConversationDirectory(directory))
            {
                var last = ConversationSnapshot.Waiting;
                int previous = -1;
                string previousHint=null;
                DateTime expires = DateTime.MinValue;
                while (!stopping)
                {
                    IntPtr window;
                    int version;
                    lock (gate) { window = target; version = generation; }
                    if (window != IntPtr.Zero)
                    {
                        string hint,check;
                        string title = Read(window,out hint);
                        bool changed = previous != version || title != last.Title || previousHint!=hint;
                        previousHint=hint;
                        if (changed || DateTime.UtcNow >= expires)
                        {
                            if (changed) Publish(version, ConversationSnapshot.Waiting);
                            string id = catalog.Find(title,hint);
                            last = new ConversationSnapshot(id, title, catalog.Tokens, catalog.Diagnostic);
                            if (title != null && (title != Read(window,out check) || hint!=check)) last = ConversationSnapshot.Waiting;
                            expires = DateTime.UtcNow.AddSeconds(2);
                        }
                        Publish(version, last);
                    }
                    previous = version;
                    Thread.Sleep(300);
                }
            }
        }

        public void Dispose() { stopping = true; SetTarget(IntPtr.Zero); }
    }
}
