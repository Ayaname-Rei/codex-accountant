using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed partial class Ledger
    {
        internal void EditorFixture(string id,string folder,long when)
        {
            Execute("CREATE TABLE IF NOT EXISTS threads(id TEXT,tokens_used INTEGER,created_at INTEGER,updated_at INTEGER,archived INTEGER,cwd TEXT,model TEXT,source TEXT);"+
                "INSERT INTO threads VALUES("+Sql(id)+",13000,"+when+","+when+",0,"+Sql(folder)+",'gpt-6-sol','vscode');");
        }
    }
    internal static class EditorTests
    {
        static void Assert(bool value,string name){if(!value){Console.Error.WriteLine("FAIL "+name);throw new Exception(name);}}
        static Record Snapshot(EditorBridge reader, DateTimeOffset now,params string[] folders)
        {
            var json=Ledger.Json.Serialize(reader.Read(folders,now));
            Assert(!json.Contains("PRIVATE") && !json.Contains("11111111-") && !json.Contains("resp-id"),"redaction");
            return (Record)Ledger.Json.DeserializeObject(json);
        }
        static Record Part(Record record,string key,int offset=0){return (Record)((object[])record[key])[offset];}
        static string Digest(string value)
        {
            using(var sha=System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value))).Replace("-","").ToLowerInvariant();
        }
        static void Resumed(string root,string file,string id,string meta,string limits,DateTimeOffset now)
        {
            const string turn="22222222-2222-4222-8222-222222222222",parent="33333333-3333-4333-8333-333333333333";
            const string owner="PRIVATE-account",user="PRIVATE-user";
            var proof=Digest(id)+Digest(id+"\n"+turn);
            var other=Digest(parent)+Digest(parent+"\n"+turn);
            var usage=new {input_tokens=12000,cached_input_tokens=4000,output_tokens=1000};
            var foreign=meta.Replace("VS Code","Codex Desktop").Replace("\"originator\"","\"session_id\":\"current\",\"originator\"");
            var exact=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-5).ToString("o"),type="token_usage_record",
                payload=new {thread_id=id,session_id="current",turn_id=turn,response_id="resp-id",service_tier="priority",model="gpt-6.3-astra",usage}});
            var reader=new EditorBridge(null,root,owner,user,"plus");
            var online=new Record{{"at",now.ToUnixTimeMilliseconds()}};
            foreach(var minutes in new[]{300,10080})online[minutes==300?"primary":"secondary"]=new Record{
                {"windowDurationMins",minutes},{"usedPercent",25},{"resetsAt",now.AddHours(4).ToUnixTimeSeconds()}};
            Func<EditorBridge,string[],Record> read=(meter,refs)=>(Record)Ledger.Json.DeserializeObject(
                Ledger.Json.Serialize(meter.Read(new string[0],now,online,refs)));
            var snapshot=Ledger.Json.Serialize(new {timestamp=now.ToString("o"),type="event_msg",payload=new {
                type="token_count",info=new {last_token_usage=usage,total_token_usage=usage}}});
            File.WriteAllLines(file,new[]{foreign,exact,exact,exact.Replace(turn,parent).Replace("resp-id","unrelated"),
                exact.Replace("current","previous").Replace("resp-id","old"),exact.Replace(id,parent).Replace("resp-id","fork"),
                exact.Replace("\"usage\"","\"account_id\":\"other\",\"usage\"").Replace("resp-id","conflict"),snapshot,limits});
            Assert((int)Part(read(reader,new[]{other}),"periods",2)["count"]==0,"wrong thread excluded");
            var report=read(reader,new[]{proof,proof});
            var usage30=Part(report,"periods",2);
            Assert((int)usage30["count"]==1 && (int)usage30["recovered"]==1 && (int)usage30["tokens"]==13000 &&
                Convert.ToDecimal(usage30["usd"])==.2112m,"one verified resumed response");
            Assert((string)Part(report,"matchedTurns")["ref"]==proof && ((object[])report["matchedTurns"]).Length==1,"digest only");
            foreach(int i in new[]{0,1})Assert(Convert.ToDecimal(Part(report,"windows",i)["spent"])==.2112m &&
                Convert.ToDecimal(Part(report,"windows",i)["capacity"])==.8448m,"resumed quotas");
            Assert((int)Part(read(reader,new string[0]),"periods",2)["count"]==0,"proof removed");
            foreach(var wrong in new[]{new EditorBridge(null,root,"other",user),new EditorBridge(null,root,owner,"other")})
                Assert((int)Part(read(wrong,new[]{proof}),"periods",2)["count"]==0,"resumed identity isolation");
            var child=foreign.Replace("\"originator\"","\"parent_thread_id\":\""+parent+"\",\"originator\"");
            var review=exact.Replace("\"usage\"","\"root_turn_id\":\""+turn+"\",\"usage\"").Replace("gpt-6.3-astra","codex-auto-review");
            File.WriteAllLines(file,new[]{child,review,review,exact.Replace("resp-id","unrelated")});
            var childRows=Part(read(new EditorBridge(null,root,owner,user),new[]{other}),"periods",2);
            Assert((int)childRows["count"]==1 && (int)childRows["priced"]==0 && childRows["usd"]==null &&
                (int)childRows["reviews"]==1,"matched child, disclose unpriced review without inventing a charge");
            Console.WriteLine("PASS verified cross-client turns, replay, sessions, users, quota windows and child reviews");
            QuotaAttribution(root,file,foreign,exact,proof,other,now);
        }
        static void QuotaAttribution(string root,string file,string meta,string exact,string proof,string wrong,DateTimeOffset now)
        {
            const string owner="PRIVATE-account",user="PRIVATE-user";
            var changed=meta.Replace(owner,"PRIVATE-old").Replace(user,"PRIVATE-previous");
            var usage=new {input_tokens=12000,cached_input_tokens=4000,output_tokens=1000};
            long shortReset=now.AddHours(3).ToUnixTimeSeconds(),weekReset=now.AddDays(4).ToUnixTimeSeconds();
            var online=new Record{{"at",now.ToUnixTimeMilliseconds()},
                {"primary",new Record{{"windowDurationMins",300},{"usedPercent",20},{"resetsAt",shortReset}}},
                {"secondary",new Record{{"windowDurationMins",10080},{"usedPercent",4},{"resetsAt",weekReset}}}};
            var paired=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-1).ToString("o"),type="event_msg",payload=new {
                type="token_count",info=new {last_token_usage=usage},rate_limits=new {limit_id="codex",plan_type="plus",
                primary=new {used_percent=19,window_minutes=300,resets_at=shortReset},
                secondary=new {used_percent=3,window_minutes=10080,resets_at=weekReset}}}});
            Func<EditorBridge,string,Record> read=(meter,key)=>(Record)Ledger.Json.DeserializeObject(
                Ledger.Json.Serialize(meter.Read(new[]{@"D:\other"},now,online,new[]{key})));
            Func<EditorBridge> meterFor=()=>new EditorBridge(null,root,owner,user,"plus");
            File.WriteAllLines(file,new[]{changed,exact});
            var reader=meterFor();
            Assert(Part(read(reader,proof),"windows")["spent"]==null,"no inference without usage");
            File.AppendAllLines(file,new[]{paired,exact,paired});
            var report=read(reader,proof);
            var shared=new EditorBridge(null,root,owner,user,"plus",true);
            var combined=(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(
                shared.Read(new string[0],now,online,new[]{proof})));
            Assert((int)Part(combined,"periods",2)["count"]==1 && (int)Part(combined,"periods",2)["recovered"]==1 &&
                Convert.ToDecimal(Part(combined,"periods",2)["usd"])==.2112m && combined["apiPeriods"]==null &&
                (int)Part(combined,"windows")["inferred"]==1 && (int)Part(combined,"windows",1)["priced"]==1,
                "aggregate resumed response counted once even when both quota windows infer it");
            var disconnected=(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(
                new EditorBridge(null,root,aggregate:true).Read(new string[0],now,null,new[]{proof})));
            Assert((int)Part(disconnected,"periods",2)["count"]==1 && ((object[])disconnected["windows"]).Length==0,
                "resumed editor usage without login or online quota");
            Assert((int)Part(report,"periods",2)["count"]==0 && ((object[])report["daily"]).Length==0 &&
                ((object[])report["prior"]).Length==0 && ((object[])report["matchedTurns"]).Length==1,"no inferred ledger rows");
            Assert(!Ledger.Json.Serialize(report).Contains("PRIVATE") && !Ledger.Json.Serialize(report).Contains("resp-id"),"private quota evidence");
            foreach(int i in new[]{0,1})
            {
                var slot=Part(report,"windows",i);
                Assert((int)slot["priced"]==1 && (int)slot["inferred"]==1 && Convert.ToDecimal(slot["inferredUsd"])==.2112m &&
                    Convert.ToDecimal(slot["capacity"])==(i==0?1.056m:5.28m),"online pair, both estimates, response dedup");
            }
            Assert(Part(read(reader,wrong),"windows")["spent"]==null,"requires exact editor turn every refresh");
            Assert(((object[])Snapshot(reader,now)["windows"]).Length==0,"no online evidence, no other owner snapshot");
            foreach(var bad in new[]{paired.Replace("12000","12001"),paired.Replace("plus","other"),
                paired.Replace("codex","other"),paired.Replace("10080","10081"),
                paired.Replace(shortReset.ToString(),(shortReset+32).ToString()),
                paired.Replace(weekReset.ToString(),(weekReset+1).ToString()),
                paired.Replace("\"used_percent\":19","\"used_percent\":21"),
                paired.Replace("\"info\"","\"user_id\":\"different\",\"info\""),
                paired.Replace("\"info\"","\"turn_id\":\"another\",\"info\"")})
            {
                File.WriteAllLines(file,new[]{changed,exact,bad});
                var invalid=read(meterFor(),proof);
                Assert(Part(invalid,"windows")["spent"]==null && Part(invalid,"windows",1)["spent"]==null,"reject partial or conflicting evidence");
            }
            foreach(var bad in new[]{exact.Replace("current","previous"),exact.Replace("\"usage\"","\"account_id\":\"other\",\"usage\""),
                exact.Replace("\"response_id\"","\"invalid\""),exact.Replace("gpt-6.3-astra","codex-auto-review")})
            {
                File.WriteAllLines(file,new[]{changed,bad,paired});
                Assert(Part(read(meterFor(),proof),"windows")["spent"]==null,"requires non-conflicting priced response");
            }
            File.WriteAllLines(file,new[]{meta,exact,paired});
            var otherClient=read(meterFor(),wrong);
            Assert((int)Part(otherClient,"windows")["inferred"]==0 && (int)Part(otherClient,"windows")["priced"]==1 &&
                ((object[])otherClient["daily"]).Length==0,"same-account local costs affect quota only");
            File.WriteAllLines(file,new[]{changed,exact,paired});
            var current=online["primary"];
            online.Remove("primary");
            Assert(Part(read(meterFor(),proof),"windows")["spent"]==null,"both online slots required");
            online["primary"]=current;
            online["at"]=now.AddMinutes(-6).ToUnixTimeMilliseconds();
            Assert(Part(read(meterFor(),proof),"windows")["spent"]==null,"stale online sample");
            online["at"]=now.ToUnixTimeMilliseconds();
            var adjacent=paired.Replace(shortReset.ToString(),(shortReset+1).ToString());
            var middle=exact.Replace("resp-id","middle").Replace(now.AddSeconds(-5).ToString("o"),now.AddSeconds(-3).ToString("o"));
            var right=exact.Replace("resp-id","right").Replace(now.AddSeconds(-5).ToString("o"),now.AddSeconds(-1).ToString("o"));
            Func<string,int,string> at=(line,seconds)=>line.Replace(now.AddSeconds(-1).ToString("o"),now.AddSeconds(seconds).ToString("o"));
            var before=at(paired,-4);
            var weekly=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-1).ToString("o"),type="event_msg",payload=new {
                type="token_count",info=new {last_token_usage=usage},rate_limits=new {limit_id="codex",plan_type="plus",
                primary=new {used_percent=3,window_minutes=10080,resets_at=weekReset}}}});
            var single=new Record{{"at",now.ToUnixTimeMilliseconds()},{"primary",online["secondary"]}};
            Func<Record,string,Record> weeklyRead=(sample,key)=>(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(
                new EditorBridge(null,root,owner,user,"plus",true).Read(new string[0],now,sample,new[]{key})));
            var offset=weekly.Replace(weekReset.ToString(),(weekReset+1).ToString());
            File.WriteAllLines(file,new[]{changed,exact,at(weekly,-4),middle,at(offset,-2),right,weekly,right,weekly});
            var singleReport=weeklyRead(single,proof);
            var card=Part(singleReport,"windows");
            Assert(((object[])singleReport["windows"]).Length==1 && (bool)card["weeklyOnly"] && !(bool)card["paired"] &&
                (int)card["priced"]==3 && (int)card["inferred"]==3 && (int)card["drift"]==1 &&
                Convert.ToDecimal(card["spent"])==.6336m && (int)Part(singleReport,"periods",2)["count"]==3,
                "weekly-only exact, adjacent drift, response dedup and aggregate isolation");
            Assert((int)Part(weeklyRead(online,proof),"windows",1)["priced"]==0 &&
                (int)Part(weeklyRead(single,wrong),"windows")["priced"]==0,"weekly-only requires matching shape and editor proof");
            single["secondary"]=new Record{{"windowDurationMins",300},{"usedPercent",123}};
            Assert((int)Part(weeklyRead(single,proof),"windows")["priced"]==0,"invalid second slot is not weekly-only");
            single.Remove("secondary");
            single["at"]=now.AddMinutes(-6).ToUnixTimeMilliseconds();
            Assert((int)Part(weeklyRead(single,proof),"windows")["priced"]==0,"weekly-only rejects stale samples");
            single["at"]=now.ToUnixTimeMilliseconds();
            foreach(var bad in new[]{paired,offset,weekly.Replace("plus","other"),weekly.Replace("12000","12001"),
                weekly.Replace("\"used_percent\":3","\"used_percent\":5"),weekly.Replace("\"used_percent\":3","\"used_percent\":0"),
                weekly.Replace("\"primary\"","\"secondary\":{},\"primary\""),
                weekly.Replace("\"info\"","\"account_id\":\"wrong\",\"info\"")})
            {
                File.WriteAllLines(file,new[]{changed,exact,bad});
                Assert((int)Part(weeklyRead(single,proof),"windows")["priced"]==0,"weekly-only rejects incomplete or conflicting evidence");
            }
            Console.WriteLine("PASS Windows weekly-only: shape, verified editor turns, drift, duplicate, owner, stale and conflict rejection");
            var drift=at(adjacent.Replace(weekReset.ToString(),(weekReset+1).ToString()),-2);
            var after=at(paired,0);
            File.WriteAllLines(file,new[]{changed,exact,before,middle,after});
            online["at"]=now.AddSeconds(-1).ToUnixTimeMilliseconds();
            var cutoffReader=meterFor();
            var waiting=read(cutoffReader,proof);
            online["at"]=now.ToUnixTimeMilliseconds();
            var caughtUp=read(cutoffReader,proof);
            foreach(int i in new[]{0,1})
                Assert((int)Part(waiting,"windows",i)["pending"]==1 && (int)Part(waiting,"windows",i)["priced"]==1 &&
                    (int)Part(caughtUp,"windows",i)["pending"]==0 && (int)Part(caughtUp,"windows",i)["priced"]==2,
                    "late snapshot is pending until the next online sample");
            Func<string[],Record> bracket=events=>{
                File.WriteAllLines(file,new[]{changed,exact,before}.Concat(events).Concat(new[]{right,after}));
                return read(meterFor(),proof);
            };
            var bounded=bracket(new[]{middle,drift});
            foreach(int i in new[]{0,1}){
                var win=Part(bounded,"windows",i);
                Assert((int)win["priced"]==3 && (int)win["inferred"]==3 && (int)win["drift"]==1 &&
                    Convert.ToDecimal(win["driftUsd"])==.2112m && Convert.ToDecimal(win["spent"])==.6336m,
                    "one-second drift between two exact anchors");
            }
            Assert(((object[])bounded["daily"]).Length==0 && (int)Part(bounded,"periods",2)["count"]==0 &&
                Part(bounded,"apiPeriods")==null,"drift outside selected project never enters today's amount or ledger");
            var twice=bracket(new[]{middle,drift,middle.Replace("middle","middle2").Replace(now.AddSeconds(-3).ToString("o"),now.AddSeconds(-2).ToString("o")),drift});
            Assert((int)Part(twice,"windows")["drift"]==2 && (int)Part(twice,"windows",1)["priced"]==4,"consecutive drift");
            foreach(var bad in new[]{drift.Replace("12000","12001"),drift.Replace("plus","other"),
                drift.Replace((shortReset+1).ToString(),(shortReset+2).ToString()),
                drift.Replace((weekReset+1).ToString(),(weekReset+2).ToString()),
                drift.Replace("\"used_percent\":19","\"used_percent\":18"),drift.Replace("\"used_percent\":3","\"used_percent\":4"),
                drift.Replace("\"info\"","\"account_id\":\"other\",\"info\""),at(adjacent,0)}){
                var denied=bracket(new[]{middle,bad});
                Assert((int)Part(denied,"windows")["priced"]==2 && (int)Part(denied,"windows",1)["priced"]==2,
                    "unpaired, conflicting, non-monotone or out-of-order drift rejected");
            }
            foreach(var gap in new[]{middle.Replace("middle","gap").Replace("current","previous"),
                middle.Replace("middle","gap").Replace("22222222-2222-4222-8222-222222222222","another-turn"),
                Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-2).ToString("o"),type="event_msg",payload=new {type="task_complete"}}),
                Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-2).ToString("o"),type="compacted",payload=new {}})})
                Assert((int)Part(bracket(new[]{middle,drift,gap}),"windows")["priced"]==2,"no bridging over rejected records or compaction");
            File.WriteAllLines(file,new[]{changed,exact,before,middle,drift,right,after.Replace(shortReset.ToString(),(shortReset-1).ToString())});
            online["previous"]=new object[]{new Record{{"short",shortReset-1},{"week",weekReset}}};
            Assert((int)Part(read(meterFor(),proof),"windows")["drift"]==0,"different exact pairs cannot bracket drift");
            online.Remove("previous");
            Console.WriteLine("PASS contiguous, monotone, two-sided reset drift with exact online anchors");
            File.WriteAllLines(file,new[]{changed,exact,paired,exact.Replace("resp-id","another"),adjacent});
            Assert((int)Part(read(meterFor(),proof),"windows")["priced"]==1,"unobserved one-second difference is not proof");
            online["previous"]=new object[]{new Record{{"short",shortReset+1},{"week",weekReset}}};
            var driftReader=meterFor();
            var both=read(driftReader,proof);
            Assert((int)Part(both,"windows")["unverified"]==0,"all priced turn responses were matched");
            foreach(int i in new[]{0,1})
                Assert((int)Part(both,"windows",i)["inferred"]==2 && Convert.ToDecimal(Part(both,"windows",i)["spent"])==.4224m,
                    "two online reset variants counted once each");
            ((Record)online["primary"])["resetsAt"]=shortReset+1;
            online["previous"]=new object[]{new Record{{"short",shortReset},{"week",weekReset}}};
            Assert((int)Part(read(driftReader,proof),"windows")["priced"]==2,"reversed online reset oscillation");
            ((Record)online["primary"])["resetsAt"]=shortReset;
            online["previous"]=new object[]{new Record{{"short",shortReset+1},{"week",weekReset+1}},
                new Record{{"short",shortReset+32},{"week",weekReset}}};
            Assert((int)Part(read(driftReader,proof),"windows")["priced"]==1,"never splice two observed pairs");
            File.WriteAllLines(file,new[]{changed,exact,paired.Replace(shortReset.ToString(),(shortReset+32).ToString())});
            Assert(Part(read(meterFor(),proof),"windows")["spent"]==null,"nearby independent reset excluded even if known");
            File.WriteAllLines(file,new[]{changed,exact,adjacent.Replace(weekReset.ToString(),(weekReset+1).ToString())});
            Assert((int)Part(read(meterFor(),proof),"windows",1)["priced"]==1,"joint oscillation requires observed pair");
            online.Remove("previous");
            var slow=exact.Replace(now.AddSeconds(-5).ToString("o"),now.AddMinutes(-30).ToString("o"));
            File.WriteAllLines(file,new[]{changed,slow,paired});
            Assert((int)Part(read(meterFor(),proof),"windows",1)["inferred"]==1,"adjacent delayed token_count with exact usage");
            var nextTurn=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-2).ToString("o"),type="turn_context",payload=new {turn_id="next"}});
            File.WriteAllLines(file,new[]{changed,slow,nextTurn,paired});
            Assert(Part(read(meterFor(),proof),"windows")["spent"]==null,"never pair across turn boundary");
            var ending=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-2).ToString("o"),type="event_msg",payload=new {type="turn_aborted"}});
            File.WriteAllLines(file,new[]{changed,slow,ending,paired});
            Assert(Part(read(meterFor(),proof),"windows")["spent"]==null,"never pair after turn abort");
            var pastShort=shortReset-5*3600;
            File.WriteAllLines(file,new[]{changed,exact.Replace(now.AddSeconds(-5).ToString("o"),now.AddHours(-3).AddSeconds(-5).ToString("o")),
                paired.Replace(now.AddSeconds(-1).ToString("o"),now.AddHours(-3).AddSeconds(-1).ToString("o")).Replace(shortReset.ToString(),pastShort.ToString())});
            Assert(Part(read(meterFor(),proof),"windows",1)["spent"]==null,"no previously authenticated pair");
            online["previous"]=new object[]{new Record{{"short",pastShort},{"week",weekReset}}};
            var later=read(meterFor(),proof);
            Assert(Part(later,"windows")["spent"]==null && (int)Part(later,"windows",1)["inferred"]==1,"earlier online pair only in week");
            Assert((int)Part(Part(later,"windows",1),"closed")["inferred"]==1,"report recomputed portion of closed period");
            online["previous"]=Enumerable.Range(0,75).Select(i=>(object)new Record{{"short",shortReset-i-60},{"week",weekReset}})
                .Concat(new object[]{new Record{{"short",pastShort},{"week",weekReset}}}).ToArray();
            Assert((int)Part(read(meterFor(),proof),"windows",1)["inferred"]==1,"do not truncate pair 76");
            var active=online["primary"];
            online["primary"]=new Record{{"windowDurationMins",300},{"usedPercent",0},{"resetsAt",0}};
            var idle=read(meterFor(),proof);
            Assert(Part(idle,"windows")["spent"]==null && (int)Part(idle,"windows",1)["inferred"]==1,
                "unstarted 5h window retains previous verified periods");
            online["primary"]=active;
            online.Remove("previous");
            var cutoff=now.AddHours(-2).AddMinutes(-5).ToUnixTimeMilliseconds();
            var ended=new Record{{"reset",pastShort*1000},{"at",cutoff}};
            online["ended"]=new object[]{ended};
            var oldCall=exact.Replace("resp-id","past-id")
                .Replace(now.AddSeconds(-5).ToString("o"),now.AddHours(-3).AddSeconds(-5).ToString("o"));
            var oldPair=paired.Replace(now.AddSeconds(-1).ToString("o"),now.AddHours(-3).AddSeconds(-1).ToString("o"))
                .Replace(shortReset.ToString(),pastShort.ToString());
            var lateCall=oldCall.Replace(now.AddHours(-3).AddSeconds(-5).ToString("o"),DateTimeOffset.FromUnixTimeSeconds(pastShort-6).ToString("o"));
            var latePair=oldPair.Replace(now.AddHours(-3).AddSeconds(-1).ToString("o"),DateTimeOffset.FromUnixTimeSeconds(pastShort+204).ToString("o"));
            online["previous"]=new object[]{new Record{{"short",pastShort},{"week",weekReset}}};
            File.WriteAllLines(file,new[]{changed,lateCall,latePair,exact,paired});
            var delayed=read(meterFor(),proof);
            Assert((int)Part(delayed,"windows")["priced"]==1 && (int)Part(delayed,"windows",1)["priced"]==2,
                "response before reset with delayed evidence belongs to week only");
            File.WriteAllLines(file,new[]{changed,lateCall.Replace(DateTimeOffset.FromUnixTimeSeconds(pastShort-6).ToString("o"),
                DateTimeOffset.FromUnixTimeSeconds(pastShort).ToString("o")),latePair,exact,paired});
            Assert((int)Part(read(meterFor(),proof),"windows",1)["priced"]==1,"end of interval excluded");
            online.Remove("previous");
            File.WriteAllLines(file,new[]{changed,oldCall,oldPair,oldCall,oldPair,exact,paired,
                exact.Replace("resp-id","different"),paired.Replace("12000","12001")});
            var checkedResult=read(meterFor(),proof);
            var closed=Part(Part(checkedResult,"windows",1),"closed");
            Assert((int)closed["checked"]==1 && Convert.ToDecimal(closed["checkedUsd"])==.2112m &&
                (int)closed["inferred"]==0 && (int)Part(checkedResult,"windows",1)["priced"]==1,
                "only the old aggregate may be recovered, deduplicate corroborating evidence");
            Assert((int)Part(checkedResult,"windows")["unverified"]==1 &&
                (int)Part(checkedResult,"windows")["priced"]==1,"unverified same-turn response is only a diagnostic");
            Assert((int)Part(checkedResult,"windows",1)["unverified"]==2,"weekly unverified before aggregate reconciliation");
            Assert(((object[])checkedResult["daily"]).Length==0 && (int)Part(checkedResult,"periods",2)["count"]==0,
                "aggregate recovery never writes detail or daily rows");
            Assert((int)Part(Part(read(meterFor(),wrong),"windows",1),"closed")["checked"]==0,"no turn proof");
            ended["at"]=now.AddHours(-4).ToUnixTimeMilliseconds();
            Assert((int)Part(Part(read(meterFor(),proof),"windows",1),"closed")["checked"]==0,"no evidence after cutoff");
            ended["at"]=cutoff;
            foreach(var bad in new[]{oldPair.Replace("12000","12001"),oldPair.Replace("plus","other"),
                oldPair.Replace(pastShort.ToString(),(pastShort+32).ToString()),
                oldPair.Replace(weekReset.ToString(),(weekReset+1).ToString()),
                oldPair.Replace("\"info\"","\"account_id\":\"other\",\"info\"")})
            {
                File.WriteAllLines(file,new[]{changed,oldCall,bad});
                Assert((int)Part(Part(read(meterFor(),proof),"windows",1),"closed")["checked"]==0,
                    "corroboration rejects usage, plan, reset and owner conflicts");
            }
            online["previous"]=new object[]{new Record{{"short",pastShort},{"week",weekReset}}};
            File.WriteAllLines(file,new[]{meta,exact.Replace(now.AddSeconds(-5).ToString("o"),now.AddHours(-3).AddSeconds(-5).ToString("o")),
                paired.Replace(now.AddSeconds(-1).ToString("o"),now.AddHours(-3).AddSeconds(-1).ToString("o")).Replace(shortReset.ToString(),pastShort.ToString())});
            Assert(((object[])Part(read(meterFor(),proof),"windows",1)["closed"]).Length==0,"no restoration over live creator records");
            File.WriteAllLines(file,new[]{meta,exact.Replace("gpt-6.3-astra","codex-auto-review"),paired});
            var unpricedReview=Part(read(meterFor(),proof),"windows");
            Assert((int)unpricedReview["reviews"]==1 && (int)unpricedReview["missing"]==1 && unpricedReview["spent"]==null,
                "unpriced reviews are visible without fabricated prices");
            Console.WriteLine("PASS idle weeks, retained pairs, corroboration, deduplication, diagnostics and recovery isolation");
            Console.WriteLine("PASS authenticated 1s drift, 32s isolation, delayed snapshots, turn boundaries and closed segments");
            Console.WriteLine("PASS exact reset pairs, incremental reads, identity conflicts and weekly continuity");
            TodayApi(root,file,changed,exact,paired,proof,now,shortReset,weekReset);
        }
        static void TodayApi(string root,string file,string changed,string exact,string paired,string proof,
            DateTimeOffset clock,long shortReset,long weekReset)
        {
            const string project=@"D:\PRIVATE",other=@"D:\other";
            var day=new DateTimeOffset(clock.UtcDateTime.Date.AddDays(-2).AddHours(16),TimeSpan.Zero);
            var now=day.AddHours(6);
            long first=day.AddHours(2).ToUnixTimeSeconds(),last=now.AddHours(2).ToUnixTimeSeconds();
            long week=first+7*86400;
            Func<DateTimeOffset,string,string> call=(at,id)=>exact.Replace(clock.AddSeconds(-5).ToString("o"),at.ToString("o")).Replace("resp-id",id);
            Func<DateTimeOffset,long,long,string> usage=(at,s,w)=>paired.Replace(clock.AddSeconds(-1).ToString("o"),at.ToString("o"))
                .Replace(shortReset.ToString(),s.ToString()).Replace(weekReset.ToString(),w.ToString());
            Func<DateTimeOffset,long,long,Record> sample=(at,s,w)=>new Record{{"at",at.ToUnixTimeMilliseconds()},
                {"primary",new Record{{"windowDurationMins",300},{"usedPercent",20},{"resetsAt",s}}},
                {"secondary",new Record{{"windowDurationMins",10080},{"usedPercent",4},{"resetsAt",w}}}};
            var earlier=sample(day.AddHours(1),first,first);
            var prior=new Record{{"short",first},{"week",first}};
            earlier["previous"]=new object[]{prior};
            var online=sample(now,last,week);
            online["apiChecks"]=new object[]{earlier,earlier};
            var meter=new EditorBridge(null,root,"PRIVATE-account","PRIVATE-user","plus");
            Func<Record,string[],Record> read=(q,folders)=>(Record)Ledger.Json.DeserializeObject(
                Ledger.Json.Serialize(meter.Read(folders,now,q,new[]{proof})));
            var all=new string[0];
            File.WriteAllLines(file,new[]{changed,
                call(day.AddSeconds(-1),"yesterday"),usage(day,first,first),
                call(day,"midnight"),usage(day.AddSeconds(1),first,first),
                call(day.AddHours(1),"late-snapshot"),usage(day.AddHours(1).AddSeconds(1),first,first),
                call(now.AddSeconds(-6),"left"),usage(now.AddSeconds(-5),last,week),
                call(now.AddSeconds(-4),"middle"),usage(now.AddSeconds(-3),last,week+1),
                call(now.AddSeconds(-2),"right"),usage(now.AddSeconds(-1),last,week),
                call(now.AddSeconds(-2),"right"),usage(now.AddSeconds(-1),last,week)});
            foreach(var folders in new[]{all,new[]{project},all}){
                var r=read(online,folders);
                var api=Part(r,"apiPeriods");
                Assert((int)api["inferred"]==4 && Convert.ToDecimal(api["inferredUsd"])==.8448m &&
                    Convert.ToDecimal(api["usd"])==.8448m && !(bool)api["cached"],"today only, two weeks, drift and duplicates");
                foreach(int i in new[]{1,2})Assert((int)Part(r,"apiPeriods",i)["inferred"]==5 &&
                    Convert.ToDecimal(Part(r,"apiPeriods",i)["usd"])==1.056m,"long ranges include yesterday exactly once");
                Assert(((object[])r["daily"]).Length==0 && Part(r,"periods")["usd"]==null &&
                    (int)Part(r,"periods",2)["count"]==0 && (int)Part(r,"windows",1)["priced"]==3,"today isolated from ledger and live quota");
            }
            Assert(Part(read(online,new[]{other}),"apiPeriods",2)==null,"project isolation");
            var offline=read(new Record{{"apiChecks",online["apiChecks"]}},all);
            Assert((bool)Part(offline,"apiPeriods")["cached"] && (int)Part(offline,"apiPeriods")["inferred"]==1 &&
                ((object[])offline["windows"]).Length==0 && ((object[])offline["matchedTurns"]).Length==0,"cached check cannot seed quota or turns");
            earlier["previous"]=new object[0];
            Assert((int)Part(read(online,all),"apiPeriods")["inferred"]==3,"no pair, no historical inference");
            earlier["previous"]=new object[]{prior};
            const string native="44444444-4444-4444-8444-444444444444";
            using(var db=new Ledger(Path.Combine(root,"state_5.sqlite")))db.EditorFixture(native,other,now.ToUnixTimeSeconds());
            var header=Ledger.Json.Serialize(new {type="session_meta",payload=new {id=native,originator="VS Code",
                creator_account_id="PRIVATE-account",creator_user_id="PRIVATE-user"}});
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(file),"rollout-2026-12-15T00-00-02-"+native+".jsonl"),
                new[]{header,call(now,"direct").Replace("11111111-1111-4111-8111-111111111111",native)});
            var mixed=read(online,all);
            Assert(Convert.ToDecimal(Part(mixed,"apiPeriods")["usd"])==1.056m &&
                Convert.ToDecimal(Part(mixed,"apiPeriods",1)["usd"])==1.2672m &&
                Convert.ToDecimal(Part(mixed,"periods")["usd"])==.2112m &&
                Convert.ToDecimal(Part(mixed,"daily")["usd"])==.2112m,"direct plus inferred, original daily summary unchanged");
            Assert(Convert.ToDecimal(Part(read(online,new[]{project}),"apiPeriods")["usd"])==.8448m,"project excludes other direct amounts");
            Console.WriteLine("PASS today API: UTC+08 midnight, two verified weeks, cutoff, duplicate, drift, workspace, offline and ledger isolation");
            var lines=new List<string>{changed};
            var checks=new List<object>();
            foreach(var offset in new[]{-29,-6}){
                var edge=day.AddDays(offset);
                long end=edge.AddHours(1).ToUnixTimeSeconds();
                var check=sample(edge.AddHours(2),end,end+86400);
                check.Remove("primary");
                check["previous"]=new object[]{new Record{{"short",end},{"week",end+86400}}};
                checks.Add(check);
                foreach(var delta in new[]{-1,0}){
                    var at=edge.AddMilliseconds(delta);
                    lines.Add(call(at,"edge"+offset+"-"+delta));
                    lines.Add(usage(at,end,end+86400));
                }
            }
            File.WriteAllLines(file,lines);
            var calendar=new Record{{"apiChecks",checks.ToArray()}};
            var ranges=read(calendar,all);
            Assert(Part(ranges,"apiPeriods")==null && (int)Part(ranges,"apiPeriods",1)["inferred"]==1 &&
                (int)Part(ranges,"apiPeriods",2)["inferred"]==3 &&
                Convert.ToDecimal(Part(ranges,"apiPeriods",2)["usd"])==.8448m,"closed period, 7 and 30 days inclusive at midnight only");
            Assert(((object[])ranges["matchedTurns"]).Length==0 && ((object[])ranges["windows"]).Length==0,"closed check is display only");
            Assert(((object[])Part(ranges,"apiPeriods",1)["coveredDays"]).Length==1 &&
                ((object[])Part(ranges,"apiPeriods",2)["coveredDays"]).Length==3,"calendar days covered by verified charges");
            var second=(Record)checks[1];
            second["at"]=day.AddDays(-6).AddMinutes(30).ToUnixTimeMilliseconds();
            Assert(Part(read(calendar,all),"apiPeriods",1)==null,"weekly observation cannot confirm a still open unmatched 5h period");
            Console.WriteLine("PASS API periods: inclusive 7/30 day boundaries, late weekly cutoff, live vs expired and ledger isolation");

            var reset=day.AddDays(-1).AddHours(2);
            long finish=reset.ToUnixTimeSeconds();
            var carry=sample(day.AddDays(-1).AddHours(4),finish,finish+86400);
            carry.Remove("primary");
            var block=new Record{{"at",reset.AddMinutes(-1).ToUnixTimeMilliseconds()},{"reset",finish*1000},
                {"inferred",1},{"inferredUsd",.20m}};
            carry["parts"]=new object[]{block,block};
            var stored=new Record{{"apiChecks",new object[]{carry,carry}}};
            var before=reset.AddHours(-3);
            File.WriteAllLines(file,new[]{changed,call(before,"carry"),usage(before,finish,finish+86400),
                call(before,"carry"),usage(before,finish,finish+86400)});
            var restored=read(stored,all);
            Assert(Part(restored,"apiPeriods")==null && Part(read(stored,new[]{project}),"apiPeriods",2)==null,"no daily or project allocation");
            Assert(((object[])Part(restored,"apiPeriods",1)["coveredDays"]).Length==2,"historical block covers both calendar dates");
            foreach(int i in new[]{1,2}){
                var api=Part(restored,"apiPeriods",i);
                Assert((int)api["carried"]==1 && (int)api["inferred"]==0 && Convert.ToDecimal(api["usd"])==.4112m &&
                    Convert.ToDecimal(api["carriedUsd"])==.20m,"bounded whole segment, deduplicated, independent of direct charges");
            }
            var directFile=Path.Combine(Path.GetDirectoryName(file),"rollout-2026-12-15T00-00-02-"+native+".jsonl");
            var original=File.ReadAllLines(directFile);
            Func<string,decimal> readWithDirect=id=>{
                var direct=id==null?usage(before,finish,finish+86400):
                    call(before,id).Replace("11111111-1111-4111-8111-111111111111",native);
                File.WriteAllLines(directFile,new[]{header,direct});
                var fresh=new EditorBridge(null,root,"PRIVATE-account","PRIVATE-user","plus");
                var result=(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(fresh.Read(all,now,stored,new[]{proof})));
                Assert((int)Part(result,"periods",1)["priced"]==1,"direct usage must remain separately priced");
                var api=Part(result,"apiPeriods",1);
                if(api==null)return 0m;
                Assert(Convert.ToDecimal(api["usd"])==.4112m && (int)api["carried"]==1 &&
                    Convert.ToDecimal(Part(result,"apiPeriods",2)["usd"])==.4112m,"independent costs added once in both ranges");
                return Convert.ToDecimal(api["carriedUsd"]);
            };
            Assert(readWithDirect("independent1")==.20m,"distinct direct response at the same time");
            Assert(readWithDirect("independent2")==.20m,"different direct response with identical token counts");
            Assert(readWithDirect("carry")==0m,"direct and historical response ID overlap");
            Assert(readWithDirect(null)==0m,"unidentified snapshot prevents recovery");
            File.WriteAllLines(directFile,original);
            Console.WriteLine("PASS historical API segment and concurrent direct responses: unique IDs, duplicate and uncertain snapshot");
            block["inferred"]=2;
            Assert(Part(read(stored,all),"apiPeriods",2)==null,"duplicate cannot cover missing count");
            block["inferred"]=1;block["inferredUsd"]=.22m;
            Assert(Part(read(stored,all),"apiPeriods",2)==null,"insufficient local fee");
            block["inferredUsd"]=.20m;
            block["at"]=before.AddSeconds(-1).ToUnixTimeMilliseconds();
            Assert(Part(read(stored,all),"apiPeriods",2)==null,"later response cannot corroborate old cost");
            block["at"]=reset.AddMinutes(-1).ToUnixTimeMilliseconds();
            carry["previous"]=new object[]{new Record{{"short",finish},{"week",finish+86400}}};
            var exactWins=Part(read(stored,all),"apiPeriods",2);
            Assert((int)exactWins["inferred"]==1 && (int)exactWins["carried"]==0,"exact response takes precedence");
            var boundary=day.AddDays(-6);
            long ends=boundary.AddHours(2).ToUnixTimeSeconds();
            var crossing=sample(boundary.AddHours(3),ends,ends+86400);
            crossing.Remove("primary");
            block["reset"]=ends*1000;
            block["at"]=boundary.AddHours(1).ToUnixTimeMilliseconds();
            crossing["parts"]=new object[]{block};
            File.WriteAllLines(file,new[]{changed,call(boundary,"crossing"),usage(boundary,ends,ends+86400)});
            var partial=read(new Record{{"apiChecks",new object[]{crossing}}},all);
            Assert(Part(partial,"apiPeriods",1)==null && (int)Part(partial,"apiPeriods",2)["carried"]==1,
                "no partial block at 7 day cutoff");
            Console.WriteLine("PASS API history: capped count and cost, no partial days, late usage, duplicate rows, overlap or workspace allocation");
        }
        static void Accounts(string root,string data,string file,string id,string project,string call,string limits,DateTimeOffset now)
        {
            const string account="PRIVATE-account",user="PRIVATE-user";
            var meta=Ledger.Json.Serialize(new {type="session_meta",payload=new {id,originator="VS Code",
                source="vscode",creator_account_id=account,creator_user_id=user}});
            File.WriteAllLines(file,new[]{meta,call,limits});
            var reader=new EditorBridge(null,root,account,user,"plus");
            var report=Snapshot(reader,now,project);
            Assert((string)report["source"]=="vscode" && (int)Part(report,"periods",2)["tokens"]==13000,"editor account");
            Assert((int)Part(report,"windows")["remaining"]==75,"editor quota");
            Assert(Convert.ToDecimal(Part(report,"prior")["spent"])==.0268m,"quota backfill without desktop");
            Assert((int)Part(report,"daily")["tokens"]==13000,"daily ledger without desktop");
            Assert(((object[])Snapshot(new EditorBridge(data,root,account,user,"pro"),now)["prior"]).Length==0,"plan isolation");
            var online=new Record{{"at",now.AddSeconds(3).ToUnixTimeMilliseconds()},
                {"primary",new Record{{"windowDurationMins",300},{"usedPercent",50},{"resetsAt",now.AddHours(4).ToUnixTimeSeconds()}}},
                {"secondary",new Record{{"windowDurationMins",10080},{"usedPercent",0},{"resetsAt",0}}}};
            var refreshed=(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(reader.Read(new[]{@"D:\other"},now.AddSeconds(3),online)));
            Assert((int)Part(refreshed,"periods",2)["count"]==0 && (bool)Part(refreshed,"windows")["online"]
                && Convert.ToDecimal(Part(refreshed,"windows")["left"])==.0268m && (bool)Part(refreshed,"windows",1)["fresh"],"online / project");
            online.Remove("secondary");
            var partial=(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(reader.Read(new string[0],now.AddSeconds(3),online)));
            Assert((int)Part(partial,"windows",1)["remaining"]==90 && !(bool)Part(partial,"windows",1)["online"],"retain missing window");
            Assert(((object[])Snapshot(reader,now)["prior"]).Length==2,"repeat reads do not multiply samples");
            foreach(var other in new[]{new EditorBridge(data,root,account,"other"),new EditorBridge(data,root,"other",user)})
            {
                var empty=Snapshot(other,now);
                Assert((int)Part(empty,"periods",2)["count"]==0 && ((object[])empty["windows"]).Length==0,"identity isolation");
            }
            foreach(var rejected in new[]{meta.Replace("VS Code","Codex Desktop"),meta.Replace("VS Code","codex_cli_rs"),
                meta.Replace("creator_user_id","unverified"),call,"{invalid"})
            {
                File.WriteAllLines(file,new[]{rejected,call,limits});
                var empty=Snapshot(new EditorBridge(data,root,account,user),now);
                Assert((int)Part(empty,"periods",2)["count"]==0 && ((object[])empty["windows"]).Length==0,"source isolation");
            }
            var noIndex=new EditorBridge(data,Path.Combine(root,"missing"),account,user);
            var first=(Record)Ledger.Json.DeserializeObject(Ledger.Json.Serialize(noIndex.Read(new string[0],now.AddSeconds(3),online)));
            Assert((bool)first["available"] && (bool)Part(first,"windows")["online"] && (int)Part(first,"periods")["count"]==0,"first run");
            Console.WriteLine("PASS Windows VS Code owner, user, origin, quota, workspace and missing index");
            const string turn="turn-regression";
            var usage=new {input_tokens=12000,cached_input_tokens=4000,output_tokens=1000};
            var rateLimits=new {limit_id="codex",plan_type="plus",
                primary=new {used_percent=25,window_minutes=300,resets_at=now.AddHours(4).ToUnixTimeSeconds()},
                secondary=new {used_percent=10,window_minutes=10080,resets_at=now.AddDays(3).ToUnixTimeSeconds()}};
            var prioritySettings=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-70).ToString("o"),type="event_msg",
                payload=new {type="thread_settings_applied",model="gpt-6.3-astra",
                    thread_settings=new {model="gpt-6.3-astra",service_tier="priority"}}});
            var priorityRecord=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-65).ToString("o"),type="token_usage_record",
                payload=new {thread_id=id,turn_id=turn,response_id="resp-fast-a",model="gpt-6.3-astra",usage}});
            var prioritySnapshot=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-14).ToString("o"),type="event_msg",
                payload=new {type="token_count",thread_id=id,turn_id=turn,
                    info=new {thread_id=id,turn_id=turn,last_token_usage=usage},rate_limits=rateLimits}});
            File.WriteAllLines(file,new[]{meta,prioritySettings,priorityRecord,prioritySnapshot});
            var priorityReport=Snapshot(new EditorBridge(null,root,account,user,"plus"),now,project);
            var priority=Part(priorityReport,"periods",2);
            Assert(Convert.ToDecimal(Part(priorityReport,"windows",1)["spent"])==.2112m,"weekly cost after 51s delay");
            Assert((int)priority["tokens"]==13000 && (int)priority["count"]==1
                && Convert.ToDecimal(priority["usd"])==.2112m,"priority snapshot dedup");
            var secondPriority=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-60).ToString("o"),type="token_usage_record",
                payload=new {thread_id=id,turn_id=turn,response_id="resp-fast-b",model="gpt-6.3-astra",usage}});
            var secondSnapshot=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-9).ToString("o"),type="event_msg",
                payload=new {type="token_count",thread_id=id,turn_id=turn,
                    info=new {thread_id=id,turn_id=turn,last_token_usage=usage},rate_limits=rateLimits}});
            File.WriteAllLines(file,new[]{meta,prioritySettings,priorityRecord,secondPriority,secondSnapshot});
            var doubled=Part(Snapshot(new EditorBridge(null,root,account,user,"plus"),now,project),"periods",2);
            Assert((int)doubled["tokens"]==26000 && (int)doubled["count"]==2
                && Convert.ToDecimal(doubled["usd"])==.4224m,"different response ids");
            var fork=meta.Replace("\"originator\":","\"forked_from_id\":\"parent\",\"originator\":");
            File.WriteAllLines(file,new[]{fork,prioritySettings,priorityRecord.Replace(id,"parent"),prioritySnapshot});
            var child=new EditorBridge(null,root,account,user,"plus");
            var inherited=Snapshot(child,now);
            Assert((int)Part(inherited,"periods",2)["count"]==0 && ((object[])inherited["windows"]).Length==0,"no fork replay");
            File.AppendAllLines(file,new[]{priorityRecord,prioritySnapshot});
            var owned=Snapshot(child,now);
            Assert((int)Part(owned,"periods",2)["count"]==1 && ((object[])owned["windows"]).Length==2,"incremental fork");
            var legacySnapshot=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-5).ToString("o"),type="event_msg",
                payload=new {type="token_count",info=new {last_token_usage=usage},rate_limits=rateLimits}});
            File.WriteAllLines(file,new[]{meta,legacySnapshot});
            var legacyOnly=Part(Snapshot(new EditorBridge(null,root,account,user,"plus"),now,project),"periods",2);
            Assert((int)legacyOnly["tokens"]==13000 && (int)legacyOnly["count"]==1
                && Convert.ToDecimal(legacyOnly["usd"])==.0268m,"snapshot only legacy");
            foreach(var rejected in new[]{
                new[]{meta,legacySnapshot.Replace("\"info\"","\"account_id\":\"other\",\"info\"")},
                new[]{meta,legacySnapshot.Replace("\"info\"","\"thread_id\":\"other\",\"info\"")},
                new[]{meta,priorityRecord.Replace("\"usage\"","\"user_id\":\"other\",\"usage\""),prioritySnapshot},
                new[]{meta,legacySnapshot.Replace("\"last_token_usage\"","\"user_id\":\"other\",\"last_token_usage\"")}})
            {
                File.WriteAllLines(file,rejected);
                var isolated=Snapshot(new EditorBridge(null,root,account,user,"plus"),now,project);
                Assert((int)Part(isolated,"periods",2)["count"]==0 && ((object[])isolated["windows"]).Length==0,
                    "conflicting identity cannot be replayed as a native usage or quota snapshot");
            }
            File.WriteAllLines(file,new[]{meta,priorityRecord});
            var busyReader=new EditorBridge(null,root,account,user,"plus");
            using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None))
                Assert((int)Part(Snapshot(busyReader,now),"periods",2)["count"]==0,"locked file is not trusted");
            Assert((int)Part(Snapshot(busyReader,now),"periods",2)["count"]==1,"unlocked unchanged file is retried");
            File.WriteAllLines(file,new[]{meta,prioritySettings,priorityRecord,prioritySnapshot.Replace(turn,"other-turn")});
            var mixed=Part(Snapshot(new EditorBridge(null,root,account,user,"plus"),now),"periods",2);
            Assert((int)mixed["count"]==2,"legacy and explicit turns");
            var legacySettings=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-55).ToString("o"),type="event_msg",
                payload=new {type="thread_settings_applied",model="gpt-6.3-astra",
                    settings=new {model="gpt-6.3-astra",service_tier="standard"}}});
            var legacyRecord=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-50).ToString("o"),type="token_usage_record",
                payload=new {thread_id=id,turn_id="turn-standard",response_id="resp-std-a",model="gpt-6.3-astra",usage}});
            File.WriteAllLines(file,new[]{meta,prioritySettings,legacySettings,legacyRecord,limits});
            var legacy=Part(Snapshot(new EditorBridge(null,root,account,user,"plus"),now,project),"periods",2);
            var legacyUsd=Convert.ToDecimal(legacy["usd"]);
            Assert((int)legacy["tokens"]==13000 && (int)legacy["count"]==1
                && legacyUsd==.1056m,"legacy settings standard");
            Console.WriteLine("PASS priority pricing, snapshot dedup, legacy snapshot and settings tier");
            Resumed(root,file,id,meta,limits,now);
        }
        static void Aggregate(string root,DateTimeOffset now,string limits)
        {
            var dir=Path.Combine(root,"sessions");
            Directory.CreateDirectory(dir);
            var ids=Enumerable.Range(0,5).Select(i=>Guid.NewGuid().ToString()).ToList();
            var origins=new[]{"VS Code","codex_vscode","codex_vscode_copilot","Codex Desktop","codex_cli_rs"};
            Func<int,string> file=i=>Path.Combine(dir,"rollout-2026-12-15T00-00-01-"+ids[i]+".jsonl");
            Func<int,string,string> response=(i,name)=>Ledger.Json.Serialize(new {
                timestamp=now.AddSeconds(-10).ToString("o"),type="token_usage_record",
                payload=new {thread_id=ids[i],turn_id="turn",response_id=name,usage=new {
                    input_tokens=12000,cached_input_tokens=4000,output_tokens=1000}}});
            using(var db=new Ledger(Path.Combine(root,"state_5.sqlite")))
            for(int i=0;i<ids.Count;i++)
            {
                db.EditorFixture(ids[i],i==0?@"D:\PRIVATE":@"D:\other",now.ToUnixTimeSeconds());
                var meta=Ledger.Json.Serialize(new {type="session_meta",payload=new {id=ids[i],originator=origins[i],
                    creator_account_id=i==2?null:"PRIVATE-"+i,creator_user_id=i==2?null:"user"}});
                File.WriteAllLines(file(i),new[]{meta,response(i,"resp-id-"+i),limits});
            }
            File.AppendAllLines(file(2),new[]{response(2,"resp-id-1")});
            File.AppendAllLines(file(0),new[]{response(0,"mixed").Replace("\"usage\"","\"account_id\":\"other\",\"usage\""),limits});
            foreach(int login in new[]{0,1,-1,3,0}){
                var reader=login<0?new EditorBridge(null,root,aggregate:true):
                    new EditorBridge(null,root,"PRIVATE-"+login,"user","plus",true);
                var report=Snapshot(reader,now);
                var totals=Part(report,"periods",2);
                Assert((bool)report["aggregate"] && (string)report["source"]=="vscode" &&
                    (int)totals["count"]==4 && (int)totals["tokens"]==52000 && Convert.ToDecimal(totals["usd"])==.1072m &&
                    (int)Part(report,"daily")["count"]==4 && report["apiPeriods"]==null,
                    "all editor accounts and mixed login, excluding standalone desktop/CLI and duplicate");
                if(login==0 || login==1)
                    Assert(((object[])report["windows"]).Length==2 && (int)Part(report,"windows")["priced"]==1 &&
                        (int)Part(report,"windows",1)["priced"]==1,"only active owner in both quota windows");
                else Assert(((object[])report["windows"]).Length==0,"no foreign quotas on logout or other client");
                var filtered=Snapshot(reader,now,@"D:\PRIVATE");
                Assert((int)Part(filtered,"periods",2)["count"]==2 && (int)Part(filtered,"daily")["count"]==4,
                    "project scopes display but never source ledger");
            }
            Console.WriteLine("PASS Windows aggregate: switches, logout, editor-only, anonymous, conflict, quota and duplicate IDs");
        }
        static void Main()
        {
            var tmp=Path.GetFullPath(Path.Combine("qa-vscode","fixtures",Guid.NewGuid().ToString("N")));
            var data=Path.Combine(tmp,"data");
            var root=Path.Combine(tmp,"index");
            var dir=Path.Combine(root,"sessions","2026","12","15");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(data);
            const string id="11111111-1111-4111-8111-111111111111";
            const string project=@"D:\PRIVATE";
            var now=DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds());
            using(var db=new Ledger(Path.Combine(root,"state_5.sqlite")))db.EditorFixture(id,project,now.ToUnixTimeSeconds());
            var file=Path.Combine(dir,"rollout-2026-12-15T00-00-01-"+id+".jsonl");
            var usage=new {input_tokens=12000,cached_input_tokens=4000,output_tokens=1000};
            var call=Ledger.Json.Serialize(new {timestamp=now.AddSeconds(-10).ToString("o"),type="token_usage_record",
                payload=new {thread_id=id,response_id="resp-id",usage}});
            var limits=Ledger.Json.Serialize(new {timestamp=now.ToString("o"),type="event_msg",payload=new {type="token_count",rate_limits=new {
                limit_id="codex",plan_type="plus",primary=new {used_percent=25,window_minutes=300,resets_at=now.AddHours(4).ToUnixTimeSeconds()},
                secondary=new {used_percent=10,window_minutes=10080,resets_at=now.AddDays(3).ToUnixTimeSeconds()}}}});
            File.WriteAllLines(file,new[]{call,call,"{\"type\":\"message\",\"text\":\"PRIVATE\"}",limits});
            var reader=new EditorBridge(data,root);
            var r=Snapshot(reader,now,project);
            var today=Part(r,"periods",2);
            Assert((bool)r["workspace"] && (int)today["tokens"]==13000 && Convert.ToDecimal(today["usd"])==.0268m,"workspace / duplicate");
            Assert(Convert.ToDecimal(Part(r,"windows")["left"])==.0804m && Convert.ToDecimal(Part(r,"windows",1)["capacity"])==.268m,"quota");
            var other=Snapshot(reader,now,@"D:\other");
            Assert((int)Part(other,"periods",2)["count"]==0 && Convert.ToDecimal(Part(other,"windows")["left"])==.0804m,"quota independent of workspace");
            File.AppendAllText(file,call.Replace("resp-id","resp-second")+"\n");
            var after=Snapshot(reader,now.AddMinutes(6));
            Assert((int)Part(after,"periods",2)["count"]==2 && Part(after,"windows")["left"]==null,"increment / stale");
            Assert(!Directory.EnumerateFileSystemEntries(data).Any(),"read-only prices and history");
            var row=new Record{{"thread",id},{"utc",now.UtcDateTime.ToString("o")},{"response","resp-id"},
                {"input",12000},{"cached",4000},{"output",1000},{"model","gpt-6-sol"},{"status","completed"}};
            using(var db=new Ledger(Path.Combine(data,"history-v6.sqlite")))
            {
                var meter=new MeterFile{Stamp="old"};meter.Data.Add(row);
                db.InitHistory();db.SaveMeter(id,meter);
            }
            using(var db=new Ledger(Path.Combine(data,"usage.sqlite")))
            {
                row["v"]=1;row["event"]="PostModelRequest";row["turn"]="turn";row["request"]="req";row["attempt"]=1;
                db.Put(row);
            }
            var desktop=new EditorBridge(data,null);
            for(int i=0;i<2;i++)
            {
                var d=Snapshot(desktop,now,project);
                Assert((int)Part(d,"periods",2)["tokens"]==13000 && !(bool)d["workspace"],"cache + hooks dedup");
            }
            Console.WriteLine("PASS VS Code bridge: incremental, privacy, read-only, workspace, quota, expiration and cache dedup");
            Accounts(root,data,file,id,project,call,limits,now);
            Aggregate(Path.Combine(tmp,"aggregate"),now,limits);
        }
    }
}
