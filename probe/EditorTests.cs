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
            Execute("CREATE TABLE threads(id TEXT,tokens_used INTEGER,created_at INTEGER,updated_at INTEGER,archived INTEGER,cwd TEXT,model TEXT,source TEXT);"+
                "INSERT INTO threads VALUES("+Sql(id)+",13000,"+when+","+when+",0,"+Sql(folder)+",'gpt-6-sol','vscode');");
        }
    }
    internal static class EditorTests
    {
        static void Assert(bool value,string name){if(!value)throw new Exception(name);}
        static Record Snapshot(EditorBridge reader, DateTimeOffset now,params string[] folders)
        {
            var json=Ledger.Json.Serialize(reader.Read(folders,now));
            Assert(!json.Contains("PRIVATE") && !json.Contains("11111111-") && !json.Contains("resp-id"),"redaction");
            return (Record)Ledger.Json.DeserializeObject(json);
        }
        static Record Part(Record record,string key,int offset=0){return (Record)((object[])record[key])[offset];}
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
            var now=DateTimeOffset.UtcNow.AddMinutes(-1);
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
        }
    }
}
