using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using Record=System.Collections.Generic.Dictionary<string,object>;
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

        private static void Expect(bool ok,string label)
        {
            if(!ok)throw new Exception("Regression: "+label);
        }
        private UsageAttempt Sample(string thread,string id,int delay)
        {
            var r=new UsageAttempt{Post=new Record{
                {"utc",Today.AddHours(2).AddSeconds(delay).Subtract(DisplayZone).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'")},
                {"thread",thread},{"response",id},{"turn","t1"},{"model","gpt-6.3-astra"},
                {"input",12000},{"cached",4000},{"cacheWrite",1000},{"output",1000},{"status","completed"}}};
            r.Price=prices.Cost(r);return r;
        }
        private void CheckAccounting()
        {
            var root=new HistoryThread{Id="root",Total=26000,Project="P",Title="T"};
            var cat=new Dictionary<string,HistoryThread>{{"root",root}};
            var a=Sample("root","R",0);
            Expect(a.Ordinary==7000 && a.Price==0.1076m && a.NetSaved==0.0284m,"cache split and net savings");
            root.Rows.Add(a);root.Rows.Add(Sample("root","S",10));
            var exact=Sample("root","R",0);
            var unknown=Sample("root",null,4);
            var hooks=new List<UsageAttempt>{unknown,exact};
            for(int i=0;i<2;i++)
            {
                var bill=HistorySync.Combine(cat,hooks,prices)["root"];
                Expect(bill.Rows.Count==2 && bill.Fee==0.2152m && bill.Coverage=="完整","match order");
                hooks.Reverse();
            }
            hooks.Remove(exact);
            var pending=HistorySync.Combine(cat,hooks,prices)["root"];
            Expect(pending.Doubtful==1 && pending.Fee==0.2152m && pending.Coverage=="待核对","ambiguous match");
            root.Rows.RemoveAt(1);root.Total=13000;
            string parent="root";
            foreach(string thread in new[]{"child","nested"})
            {
                var row=Sample(thread,"X",0);
                row.Post["agent"]="child";
                cat[thread]=new HistoryThread{Id=thread,Title=thread,Child=true,Parent=parent,Project="P",Total=13000,Rows=new List<UsageAttempt>{row}};
                parent=thread;
            }
            books=HistorySync.Combine(cat,new List<UsageAttempt>(),prices);
            ResetTotals();
            Expect(books["root"].Children.Count==2 && Estimate(books["root"].TaskRows)==0.3228m && Estimate(all)==0.3228m,"recursive total");
            cat["child"].Parent="nested";
            var cycle=HistorySync.Combine(cat,new List<UsageAttempt>(),prices);
            Expect(cycle["child"].Children.Count==1 && cycle["root"].Children.Count==0,"cycle");
            var meter=new MeterFile();
            var counter=new {timestamp="2026-01-01T01:00:00Z",type="event_msg",payload=new {type="token_count",info=new {last_token_usage=new {input_tokens=200,output_tokens=10}}}};
            var turn=new {timestamp="2026-01-01T01:09:00Z",type="token_usage_record",payload=new {thread_id="root",response_id="Y",usage=new {input_tokens=400,output_tokens=20}}};
            string path=Path.Combine(home,"mixed.jsonl");
            File.WriteAllLines(path,new[]{Ledger.Json.Serialize(counter),Ledger.Json.Serialize(turn)});
            meter.Append(path,root,new FileInfo(path).Length,null);
            var mixed=meter.Data.Select(x=>new UsageAttempt{Post=x}).ToList();
            Expect(HistorySync.Normalize(mixed).Count==2,"disjoint snapshot");
            mixed[1].Post["input"]=200;mixed[1].Post["output"]=10;
            var duplicate=new UsageAttempt{Post=new Record(mixed[0].Post)};
            duplicate.Post["utc"]=mixed[1].Post["utc"];
            mixed.Add(duplicate);
            Expect(HistorySync.Normalize(mixed).Count==2,"overlap snapshot");
            all.Add(Sample("root","yesterday",-7201));
            range=0;Expect(GlobalRows().Count==3,"today +08");
            range=1;Expect(GlobalRows().Count==1,"yesterday +08");
            range=7;customStart=Today;customEnd=Today;
            Expect(GlobalRows().Count==3,"inclusive custom range");
            range=2;
            for(int i=0;i<4;i++)
            {
                rankType=i;bucket=i;chartKind=i%3;
                tabs.SelectedIndex=0;Refresh();
                Expect(content[0].Content is StackPanel,"dashboard");
                Drill("P",r=>ProjectOf(r)=="P",0);
                Expect(tabs.SelectedIndex==3 && GlobalRows().Where(drillFilter).Count()==4,"drill down");
            }
            var fail=Sample("root","F",0);
            fail.Post["status"]="failed";fail.Post["attempt"]=2;
            Expect(IsAlert(fail,3)&&IsAlert(fail,4)&&IsAlert(fail,7),"failure and retry");
            ReadOptions(new[]{"fx=7.25","currency=CNY","limits=30,10,3","slots=1,2,6,7","redact=on"});
            Expect(Money(1m).StartsWith("¥7.25")&&limits[2]==3&&slots[2]==6&&redact,"preferences");
            SaveOptions();
            cny=redact=false;LoadPreferences();Expect(cny&&redact,"settings reload");
            Console.WriteLine("PASS mixed formats, ambiguous matches, cache split, nested agents, dates, drilldown and settings");
        }
        private void CheckScale()
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var lookup=new Dictionary<string,HistoryThread>();
            for(int i=0;i<100;i++)
            {
                string id="group-"+i;
                var b=new HistoryThread{Id=id,Project="P"+(i%10),Title="T"+i,Total=1300000};
                for(int j=0;j<100;j++)b.Rows.Add(Sample(id,"r"+j,-(j%30)*86400+j));
                lookup[id]=b;
            }
            books=HistorySync.Combine(lookup,new List<UsageAttempt>(),prices);
            ResetTotals();
            range=6;bucket=0;chartKind=0;rankType=0;
            Expect(GlobalRows().Count==10000 && Estimate(all)==1076m,"10k totals");
            globalProject="P3";Expect(GlobalRows().Count==1000,"project filter");
            globalProject="全部项目";range=2;
            Expect(GlobalRows().Count==2800,"7 days of requests");
            var view=Dashboard();
            view.Measure(new Size(884,Double.PositiveInfinity));
            view.Arrange(new Rect(0,0,884,view.DesiredSize.Height));view.UpdateLayout();
            Console.WriteLine("PASS 10000 requests / 100 threads / 10 projects, fixture to dashboard "+watch.ElapsedMilliseconds+" ms");
            var pre=new Record{{"v",1},{"event","PreModelRequest"},{"thread","incremental"},{"request","req"},{"turn","t"},{"attempt",1},
                {"utc",DateTime.UtcNow.AddSeconds(-5).ToString("o")},{"tick",100L},{"frequency",100L}};
            ledger.Put(pre);
            Expect(ledger.Attempts(prices).Single().Post==null,"pre only");
            var post=new Record(pre);
            post["event"]="PostModelRequest";post["tick"]=600L;post["utc"]=DateTime.UtcNow.ToString("o");
            post["model"]="gpt-6-sol";post["input"]=12000;post["cached"]=4000;post["output"]=1000;
            ledger.Put(post);ledger.Put(post);
            var inserted=ledger.Attempts(prices).Single();
            Expect(inserted.Duration==5 && inserted.Price==0.0268m && ledger.Attempts(prices).Single().Time==inserted.Time,"late post and replay");
            Console.WriteLine("PASS incremental ledger, late post, replay");
        }
        private void CheckQuota()
        {
            var now=DateTimeOffset.UtcNow;
            long reset=now.AddHours(3).ToUnixTimeSeconds();
            var trend=new QuotaTrend();
            QuotaSample sample=null;
            for(int i=2;i>=0;i--)
            {
                var response=new {rateLimits=new {primary=new {usedPercent=88}},rateLimitsByLimitId=new {
                    codex=new {primary=new {usedPercent=80-i,windowDurationMins=300,resetsAt=reset}},
                    other=new {secondary=new {usedPercent=10,windowDurationMins=10080,resetsAt=reset}}}};
                sample=QuotaReader.Parse((Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(response)),now.AddMinutes(-5*i));
                sample.Owner="synthetic-owner";trend.Add(sample);
            }
            var win=sample.Windows.First();
            Expect(sample.Windows.Count==2 && win.Label=="5h" && win.Left==20,"multiple pools");
            Expect(trend.Speed(win,now)==12 && trend.Speed(win,now.AddMinutes(6))==null,"rate and stale");
            int[] levels={30,15,5};
            Expect(trend.Alert(win,levels)==30 && trend.Alert(win,levels)==0,"suppress repeat");
            win.Used=96;Expect(trend.Alert(win,levels)==5,"escalating alert");
            sample.Save(home);
            Expect(QuotaSample.Load(home).Windows.Count==2&&!File.ReadAllText(Path.Combine(home,"quota.json")).Contains(sample.Owner),"private snapshot");
            var other=QuotaReader.Parse(new Record{{"rateLimits",new Record{{"primary",new Record{{"usedPercent",20}}}}}},now.AddSeconds(1));
            other.Owner="different";trend.Add(other);
            Expect(other.Windows.Count==1 && trend.Speed(win,now.AddSeconds(1))==null,"single-pool fallback and account switch");
            Console.WriteLine("PASS quota windows, rates, notifications, stale and account isolation");
        }

        private void CheckRedaction(HistoryThread bill)
        {
            redact=true;
            foreach(var kind in new[]{"CSV","Excel","HTML","MD"})
            foreach(bool detail in new[]{true,false})
            {
                string path=Export(new[]{bill},detail,kind);
                string text="";
                if(kind=="Excel")
                {
                    using(var zip=ZipFile.OpenRead(path))
                    {
                        Expect(zip.Entries.Count(e=>e.FullName.StartsWith("xl/worksheets/"))==5,"workbook tabs");
                        foreach(var entry in zip.Entries)
                        using(var sr=new StreamReader(entry.Open()))
                        {
                            var xml=sr.ReadToEnd();
                            new System.Xml.XmlDocument().LoadXml(xml);
                            text+=xml;
                        }
                    }
                }
                else text=File.ReadAllText(path);
                Expect(!text.Contains(bill.Title)&&!text.Contains(bill.Id)&&!text.Contains("resp-test")&&!text.Contains("turn-test")&&!text.Contains("demo"),"privacy "+kind);
                if(kind=="MD")Expect(text.Contains("\n| 统计口径") && text.Contains("0.0268"),"markdown");
            }
            Console.WriteLine("PASS redacted CSV/HTML/MD and five-sheet XLSX/XML");
        }

        internal static void TestBills()
        {
            var root = Path.GetFullPath(Path.Combine("qa-05", "bills", Guid.NewGuid().ToString("N")));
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
                m.tabs.SelectedIndex=4;
                m.searchBox.Text = a;
                if (m.FilterBooks().Count != 1) throw new Exception("Search");
                m.tabs.SelectedIndex=3;
                m.byTurn = true;
                m.Refresh();
                var view = (StackPanel)m.content[3].Content;
                var table = (StackPanel)((Border)view.Children[1]).Child;
                ((Button)table.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (m.openTurn == null) throw new Exception("Turn expansion");
                foreach (string format in new[] { "CSV", "Excel", "HTML" })
                {
                    foreach (bool detail in new[] { true, false })
                        if (new FileInfo(m.Export(new[] { bill }, detail, format)).Length == 0)
                            throw new Exception("Empty " + format);
                }
                m.CheckRedaction(bill);
                m.CheckAccounting();
                m.CheckQuota();
                m.CheckScale();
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
