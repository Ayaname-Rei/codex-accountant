using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        // A synthetic local index and rollouts. Never use a real Codex home in tests.
        private static void Fixture(string root, string a, string b)
        {
            string folder = Path.Combine(root, "sessions", "2026", "01");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(root, "index-root.txt"), root);
            File.WriteAllLines(Path.Combine(root, "session_index.jsonl"), new[] {
                Ledger.Json.Serialize(new { id = a, thread_name = "示例工作区" }),
                Ledger.Json.Serialize(new { id = b, thread_name = "示例对话 B" })
            });
            using (var db = new Ledger(Path.Combine(root, "state_5.sqlite")))
            {
                typeof(Ledger).GetMethod("Execute", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(db, new object[] {
                        "CREATE TABLE threads(id TEXT PRIMARY KEY, tokens_used INTEGER, created_at INTEGER," +
                        " updated_at INTEGER, archived INTEGER, cwd TEXT, model TEXT, source TEXT);" +
                        "INSERT INTO threads VALUES('" + a + "',13000,1767225600,1767225601,0,'demo','gpt-6-sol','desktop')," +
                        "('" + b + "',13000,1767225600,1767225601,1,'demo','gpt-6-sol','desktop');", null });
            }
            foreach (var id in new[] { a, b })
            {
                var row = new {
                    timestamp = "2026-01-01T00:00:01Z", type = "token_usage_record",
                    payload = new { thread_id = id, response_id = "resp-test", turn_id = "turn-test",
                        usage = new { input_tokens = 12000, cached_input_tokens = 4000, output_tokens = 1000 } }
                };
                var line = Ledger.Json.Serialize(row);
                File.WriteAllLines(Path.Combine(folder, "rollout-2026-01-01T00-00-01-" + id + ".jsonl"),
                    new[] { line, line });
            }
        }

        internal static void TestBills()
        {
            var root = Path.GetFullPath(Path.Combine("qa-04", "bills", Guid.NewGuid().ToString("N")));
            const string a = DemoThread, b = "00000000-0000-4000-8000-000000000002";
            Fixture(root, a, b);
            var m = new Monitor(root, false);
            using (m.ledger)
            {
                var scan = new HistorySync(root, m.prices);
                m.catalog = scan.Scan(true);
                if (scan.Failed != 0 || scan.Changed != 2) throw new Exception("First import");
                m.attempts.Add(new UsageAttempt { Post = m.catalog[a].Rows.Single().Post });
                m.Reconcile();
                var bill = m.books[a];
                if (m.books.Count != 2 || bill.Measured != 13000 || bill.Fee != 0.0268m ||
                    bill.Rows.Single().Origin != "历史 + 钩子" || m.books[b].Fee != bill.Fee ||
                    bill.Coverage != "完整") throw new Exception("Pricing or response deduplication");
                if (scan.Scan(false) != null || scan.Changed != 0) throw new Exception("Unchanged scan");
                var again = new HistorySync(root, m.prices).Scan(true);
                if (again[a].Rows.Single().Price != bill.Fee) throw new Exception("Restored cache");

                m.current = new ConversationSnapshot(a, bill.Title, bill.Total, "desktop");
                m.visibleThread = a;
                m.conversation.ShowVisible(a, m.attempts);
                m.Smoke(false);
                string capsule = m.CapsuleText();
                m.Browse(b);
                if (m.SelectedBook.Id != b || m.CapsuleText() != capsule) throw new Exception("Pinned bill");
                m.Browse(null);
                m.searchBox.Text = a;
                if (m.FilterBooks().Count != 1) throw new Exception("Search");
                m.byTurn = true;
                m.Refresh();
                var view = (StackPanel)m.content[2].Content;
                var table = (StackPanel)((Border)view.Children[1]).Child;
                ((Button)table.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (m.openTurn == null) throw new Exception("Turn expansion");
                foreach (string format in new[] { "CSV", "Excel", "HTML" })
                {
                    foreach (bool detail in new[] { true, false })
                        if (new FileInfo(m.Export(new[] { bill }, detail, format)).Length == 0)
                            throw new Exception("Empty " + format);
                }
                Console.WriteLine("PASS cache, pricing, deduplication, browsing, search, turns and exports");
            }
        }
    }

    internal static class BillTests
    {
        [STAThread]
        public static int Main()
        {
            try { new Application(); Monitor.TestBills(); return 0; }
            catch (Exception error) { Console.WriteLine(error); return 1; }
        }
    }
}
