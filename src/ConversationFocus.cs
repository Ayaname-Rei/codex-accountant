using System;
using System.Collections.Generic;

namespace CodexUsageMonitor
{
    internal sealed class ConversationFocus
    {
        private const string LinkPrefix = "codex://threads/";
        internal static readonly ConversationFocus Unknown = new ConversationFocus(null, false);

        internal string ThreadId { get; private set; }
        internal bool HasRecordedUsage { get; private set; }

        private ConversationFocus(string threadId, bool hasRecordedUsage)
        {
            ThreadId = threadId;
            HasRecordedUsage = hasRecordedUsage;
        }

        internal static ConversationFocus Resolve(string selectedThreadId, IEnumerable<string> recordedThreadIds)
        {
            // The caller supplies a confirmed selection. Ledger entries only confirm usage for that ID.
            string threadId = NormalizeThreadId(selectedThreadId);
            if (threadId == null) return Unknown;

            if (recordedThreadIds != null)
            {
                foreach (string recordedId in recordedThreadIds)
                    if (SameThread(threadId, recordedId)) return new ConversationFocus(threadId, true);
            }

            return new ConversationFocus(threadId, false);
        }

        internal bool Matches(string recordedThreadId)
        {
            return ThreadId != null && SameThread(ThreadId, recordedThreadId);
        }

        internal static string ThreadIdFromLink(string link)
        {
            if (link == null) return null;
            link = link.Trim();
            if (link.Length != LinkPrefix.Length + 36 ||
                !link.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            return NormalizeThreadId(link.Substring(LinkPrefix.Length));
        }

        internal static string NormalizeThreadId(string value)
        {
            Guid threadId;
            return value != null && value.Length == 36 && Guid.TryParseExact(value, "D", out threadId) && threadId != Guid.Empty
                ? threadId.ToString("D") : null;
        }

        private static bool SameThread(string normalizedId, string other)
        {
            return string.Equals(normalizedId, other, StringComparison.OrdinalIgnoreCase);
        }
    }
}
