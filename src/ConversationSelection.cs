using System.Collections.Generic;
using System.Linq;

namespace CodexUsageMonitor
{
    internal sealed class ConversationSelection
    {
        internal ConversationFocus Focus { get; private set; }
        internal string Label { get; private set; }

        internal ConversationSelection()
        {
            Focus = ConversationFocus.Unknown;
            Label = "等待对话绑定";
        }

        internal void Update(Dictionary<string, object> last, IEnumerable<UsageAttempt> records)
        {
            string eventName = Ledger.Text(last, "event");
            string chosen = Ledger.Text(last, "thread");
            Focus = ConversationFocus.Resolve(chosen, records.SelectMany(row => new[] { row.Thread, row.Session }));
            if (Focus.ThreadId == null) { Label = "等待对话绑定"; return; }
            if (eventName == "ConversationBound") Label = "已绑定对话";
            else Label = "最近发送的对话";
        }

        internal bool Includes(UsageAttempt row)
        {
            return Focus.Matches(row.Thread) || Focus.Matches(row.Session);
        }

        internal void ShowVisible(string threadId, IEnumerable<UsageAttempt> records)
        {
            Focus = ConversationFocus.Resolve(threadId, records.SelectMany(row => new[] { row.Thread, row.Session }));
            Label = Focus.ThreadId == null ? "识别当前对话中" : "当前对话";
        }
    }
}
