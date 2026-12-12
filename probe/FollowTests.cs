using System;
using System.IO;
using System.Reflection;

namespace CodexUsageMonitor
{
    internal static class FollowTests
    {
        private const string A="00000000-0000-4000-8000-000000000001";
        private const string B="00000000-0000-4000-8000-000000000002";
        private static void Assert(bool pass,string what) { if(!pass) throw new Exception(what); }
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                string fixture="qa-07/test-index";
                var names=Path.Combine(fixture,"session_index.jsonl");
                var state=Path.Combine(fixture,"state_5.sqlite");
                Directory.CreateDirectory(fixture);
                using (var db=new Ledger(state))
                {
                    typeof(Ledger).GetMethod("Execute",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(db,new object[] {
                        "CREATE TABLE IF NOT EXISTS threads(id TEXT PRIMARY KEY,title TEXT,tokens_used INTEGER); INSERT OR REPLACE INTO threads VALUES('"+A+"','old',1000),('"+B+"','second',2000);",null});
                }
                string first=Ledger.Json.Serialize(new { id=A,thread_name="对话 A" });
                string second=Ledger.Json.Serialize(new { id=B,thread_name="对话 B" });
                File.WriteAllLines(names,new[] { first,second });
                File.WriteAllText(Path.Combine(fixture,"index-root.txt"),Path.GetFullPath(fixture));
                using(var dir=new LocalConversationDirectory(fixture))
                {
                    Assert(dir.Find("对话 A")==A && dir.Tokens==1000,"First");
                    Assert(dir.Find("对话 B")==B && dir.Tokens==2000,"Second");
                    Assert(dir.Find("old")==null && dir.Tokens==null,"Renamed");
                    Assert(dir.Find("对话 A")==A,"Return");
                    File.AppendAllLines(names,new[] { Ledger.Json.Serialize(new { id=B,thread_name="对话 A" }) });
                    Assert(dir.Find("对话 A")==null && dir.Diagnostic=="ambiguous" && dir.Tokens==null,"Duplicate");
                    Assert(dir.Find("对话 A",B)==B && dir.Tokens==2000,"Duplicate with explicit ID");
                    Assert(dir.Find("对话 B",A)==null,"Stale header ID");
                    File.AppendAllText(names,"{");
                    Assert(dir.Find("对话 A")==null,"Malformed");
                    Assert(dir.Find(null)==null,"Blank");
                }
                Assert(PanelVisibility.ShouldDismiss(true,false,false,false,false,true),"Hover dismissal");
                Assert(PanelVisibility.ShouldDismiss(false,false,false,false,false,true),"Focus dismissal");
                Console.WriteLine("PASS title switches, rename, duplicate, malformed, blank, hover and focus");
                return 0;
            }
            catch (Exception e) { Console.WriteLine(e.ToString()); return 1; }
        }
    }
}
