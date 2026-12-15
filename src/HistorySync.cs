using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed class HistorySync
    {
        private readonly string home;
        private readonly Prices prices;
        private Dictionary<string,MeterFile> files;
        private readonly Dictionary<string,Tuple<string,List<UsageAttempt>,List<WindowSample>>> normalized=
            new Dictionary<string,Tuple<string,List<UsageAttempt>,List<WindowSample>>>();
        private Dictionary<string,List<UsageAttempt>> parsed=new Dictionary<string,List<UsageAttempt>>();
        private string root,signature,zstd;
        internal int Changed,Failed;
        internal void Reprice()
        {
            foreach(var row in parsed.Values.SelectMany(x=>x))
                row.Price=prices.Cost(row);
        }
        internal HistorySync(string folder, Prices prices) { home=folder; this.prices=prices; }

        private static string Allowed(string root,HistoryThread item,string path)
        {
            if(string.IsNullOrEmpty(path))return null;
            if(path.StartsWith(@"\\?\"))path=path.Substring(4);
            if(!Path.IsPathRooted(path) || path.StartsWith(@"\\") || !Path.GetFileName(path).StartsWith("rollout-") ||
                !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),@"^rollout-[0-9T:-]+-"+item.Id+@"(?:_[a-f0-9-]{36})?\.jsonl(?:\.zst)?$",System.Text.RegularExpressions.RegexOptions.IgnoreCase))return null;
            path=Path.GetFullPath(path);
            if(!path.StartsWith(Path.Combine(root,"sessions")+"\\",StringComparison.OrdinalIgnoreCase) &&
               !path.StartsWith(Path.Combine(root,"archived_sessions")+"\\",StringComparison.OrdinalIgnoreCase))return null;
            if(!File.Exists(path))return null;
            for(string p=path;p!=null && !p.Equals(root,StringComparison.OrdinalIgnoreCase);p=Path.GetDirectoryName(p))
                if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)return null;
            return path;
        }

        // One conversation can span several date directories. Only consider files
        // with an indexed thread ID and the expected exact rollout filename.
        internal static Dictionary<string,List<string>> Discover(string root,List<HistoryThread> catalog)
        {
            var known=catalog.ToDictionary(t=>t.Id);
            var found=new Dictionary<string,List<string>>();
            var folders=new Stack<string>();
            foreach(string name in new[]{"sessions","archived_sessions"})
            {
                string path=Path.Combine(root,name);
                if(Directory.Exists(path))folders.Push(path);
            }
            while(folders.Count>0)
            {
                string dir=folders.Pop();
                if((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)continue;
                foreach(string sub in Directory.EnumerateDirectories(dir))
                    if(System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(sub),@"^\d{2,4}$"))folders.Push(sub);
                foreach(string path in Directory.EnumerateFiles(dir,"rollout-*.jsonl*"))
                {
                    string file=Path.GetFileName(path);
                    var m=System.Text.RegularExpressions.Regex.Match(file,@"^rollout-[0-9T:-]+-([0-9a-f]{8}-[a-f0-9-]{27})(?:_[a-f0-9-]{36})?\.jsonl(?:\.zst)?$");
                    if(!m.Success)continue;
                    string id=m.Groups[1].Value;
                    HistoryThread item;
                    if(!known.TryGetValue(id,out item))continue;
                    if(path.EndsWith(".zst") && File.Exists(path.Substring(0,path.Length-4)))continue;
                    if(Allowed(root,item,path)==null)continue;
                    if(!found.ContainsKey(id))found[id]=new List<string>();
                    found[id].Add(path);
                }
            }
            return found;
        }

        internal Dictionary<string,HistoryThread> Scan(bool force,string retry=null,string[] batch=null)
        {
            var rebuild=new HashSet<string>(batch??new string[0]);
            if(retry!=null)rebuild.Add(retry);
            if(root==null)
                using(var directory=new LocalConversationDirectory(home))root=Path.GetFullPath(directory.IndexHome()).TrimEnd('\\');
            string decoder=Path.Combine(home,"zstd.path");
            if(zstd==null && File.Exists(decoder))
            {
                string exe=File.ReadAllText(decoder).Trim();
                if(Path.IsPathRooted(exe) && Path.GetFileName(exe).Equals("zstd.exe",StringComparison.OrdinalIgnoreCase) && File.Exists(exe))zstd=exe;
            }
            var catalog=Ledger.Catalog(root);
            var discovered=Discover(root,catalog);
            Changed=Failed=0;
            using(var db=new Ledger(Path.Combine(home,"history-v6.sqlite")))
            {
                if(files==null)files=db.RestoreMeters();
                foreach(var item in catalog)
                {

                    var revisions=new List<string>();
                    try
                    {
                        List<string> parts;
                        if(!discovered.TryGetValue(item.Id,out parts))parts=new List<string>();
                        if(parts.Count==0)item.Error="本机缺少历史明细";
                        foreach(var path in parts)
                        {
                            string key=item.Id+"|"+Path.GetFileName(path);
                            MeterFile file;
                            files.TryGetValue(key,out file);
                            var f=new FileInfo(path);
                            string stamp=f.CreationTimeUtc.Ticks+".v6."+f.LastWriteTimeUtc.Ticks+"."+f.Length;
                            if(rebuild.Contains(item.Id))file=null;
                            if(file==null || stamp!=file.Stamp)
                            {
                                bool reset=path.EndsWith(".zst") || file==null || f.Length<=file.Offset || !file.Stamp.StartsWith(f.CreationTimeUtc.Ticks+".v6.");
                                if(reset)file=new MeterFile();
                                file.Append(path,item,f.Length,zstd);
                                file.Stamp=stamp;
                                db.SaveMeter(key,file);
                                files[key]=file;
                                parsed.Remove(key);
                                Changed++;
                            }
                            if(file.Invalid)item.Error="部分记录无法解析";
                            List<UsageAttempt> list;
                            if(!parsed.TryGetValue(key,out list))
                            {
                                list=new List<UsageAttempt>();
                                foreach(var record in file.Data)
                                {
                                    var row=new UsageAttempt {Post=record};
                                    row.Price=prices.Cost(row);
                                    list.Add(row);
                                }
                                parsed[key]=list;
                            }
                            revisions.Add(key+"@"+file.Stamp);
                            item.Samples.AddRange(file.Samples);
                            item.Rows.AddRange(list);
                            if(item.Child && item.Parent==null)item.Parent=list.Select(r=>ConversationFocus.NormalizeThreadId(r.Session)).FirstOrDefault(x=>x!=null && x!=item.Id);
                        }
                    }
                    catch(NotSupportedException){item.Error="缺少 Zstandard 解码器";Failed++;}
                    catch(Exception) { item.Error="同步失败，将重试";Failed++; }
                    string revision=string.Join(";",revisions);
                    Tuple<string,List<UsageAttempt>,List<WindowSample>> hit;
                    if(!rebuild.Contains(item.Id) && normalized.TryGetValue(item.Id,out hit) && hit.Item1==revision)
                    {
                        item.Rows=hit.Item2;
                        item.Samples=hit.Item3;
                    }
                    else
                    {
                        item.Samples=item.Samples.OrderBy(x=>x.Stamp).GroupBy(x=>new{x.Stamp,x.Used,x.Limit,x.Compact}).Select(g=>g.First()).ToList();
                        item.Rows=Normalize(item.Rows);
                        normalized[item.Id]=Tuple.Create(revision,item.Rows,item.Samples);
                    }
                    item.File=null;
                }
            }
            string next=string.Join("|",catalog.Select(t=>t.Id+":"+t.Total+":"+t.Updated+":"+t.Title+":"+t.Parent+":"+t.Project+":"+t.ProjectKey+":"+t.Child+":"+t.Archived+":"+t.Error+":"+t.Rows.Count));
            if(!force && next==signature && Changed==0)return null;
            signature=next;
            return catalog.ToDictionary(t=>t.Id);
        }

        private static UsageAttempt Pending(UsageAttempt row)
        {
            return new UsageAttempt {Pre=row.Pre,Post=row.Post,Uncertain=true,Reason="疑似重复"};
        }

        // Keep disjoint legacy usage when a rollout changes format mid-file.
        // A missing ID is never enough to merge two requests with different known turns.
        internal static List<UsageAttempt> Normalize(List<UsageAttempt> rows)
        {
            var seen=new HashSet<string>();
            var unique=rows.OrderBy(r=>Ledger.Number(r.Post,"snapshot")==1)
                .Where(r=>r.Response==null || seen.Add(r.Response)).ToList();
            var exact=unique.Where(r=>Ledger.Number(r.Post,"snapshot")!=1).ToList();
            if(exact.Count==0 || exact.Count==unique.Count)return unique;
            var bySize=exact.ToLookup(r=>new {r.Input,r.Output});
            var reserved=new HashSet<UsageAttempt>();
            foreach(var r in unique.Where(r=>Ledger.Number(r.Post,"snapshot")==1))
            {
                var candidates=bySize[new {r.Input,r.Output}].Where(x=>Compatible(r,x)).ToList();
                if(candidates.Count==0)exact.Add(r);
                else if(candidates.Count!=1 || !reserved.Add(candidates[0]))exact.Add(Pending(r));
            }
            return exact;
        }

        private static bool Compatible(UsageAttempt a, UsageAttempt b)
        {
            return (a.Response==null || b.Response==null) && (a.Turn==null || b.Turn==null || a.Turn==b.Turn)
                && (a.Cached==null || b.Cached==null || a.Cached==b.Cached)
                && Math.Abs((a.Time-b.Time).TotalSeconds)<15;
        }

        // Hooks supply precise durations and failures. A historical response with the
        // same identity supplies any missing model, reasoning or cache information.
        internal static Dictionary<string,HistoryThread> Combine(Dictionary<string,HistoryThread> catalog,List<UsageAttempt> hooks,Prices prices)
        {
            var books=new Dictionary<string,HistoryThread>();
            var grouped=hooks.Where(r=>r.Thread!=null).ToLookup(r=>r.Thread);
            foreach(var id in catalog.Keys.Union(grouped.Select(g=>g.Key)))
            {
                HistoryThread src;
                if(!catalog.TryGetValue(id,out src))src=new HistoryThread {Id=id,Project=grouped[id].First().Project,Title="对话 "+id.Substring(0,Math.Min(8,id.Length)),Child=grouped[id].First().Agent=="子代理",Parent=grouped[id].First().Session};
                var book=new HistoryThread {Id=id,Title=src.Title,Total=src.Total,Child=src.Child,Project=src.Project,ProjectKey=src.ProjectKey,Parent=src.Parent,Model=src.Model,
                    Created=src.Created,Updated=src.Updated,Samples=src.Samples,Archived=src.Archived,Error=src.Error};
                books[id]=book;
                if(!grouped.Contains(id))
                {
                    book.Rows=src.Rows.OrderByDescending(r=>r.Time).ToList();
                    book.Summarize();
                    if(book.Error=="本机缺少历史明细" && book.Measured==book.Total && book.Total>0)book.Error=null;
                    continue;
                }
                var available=src.Rows.Where(r=>!r.Uncertain).ToList();
                var saved=available.Where(r=>r.Response!=null).ToDictionary(r=>r.Response);
                var sizes=available.ToLookup(r=>new {r.Input,r.Output});
                var matched=new HashSet<UsageAttempt>();
                var seenHooks=new HashSet<string>();
                // Reserve all stable response IDs before attempting any time-based match.
                foreach(var hook in grouped[id].OrderByDescending(h=>h.Response!=null && saved.ContainsKey(h.Response))
                    .ThenBy(h=>h.Time).ThenBy(h=>Ledger.Text(h.Post??h.Pre,"request"),StringComparer.Ordinal))
                {
                    UsageAttempt hit=null;
                    if(hook.Response!=null)
                    {
                        if(!seenHooks.Add(hook.Response))continue;
                        saved.TryGetValue(hook.Response,out hit);
                    }
                    if(hit==null && hook.Post!=null && hook.Input!=null && hook.Output!=null)
                    {
                        var options=sizes[new {hook.Input,hook.Output}].Where(r=>!matched.Contains(r) && Compatible(r,hook)).Take(2).ToList();
                        if(options.Count>1){book.Rows.Add(Pending(hook));continue;}
                        hit=options.FirstOrDefault();
                    }
                    if(hit==null){book.Rows.Add(hook);continue;}
                    matched.Add(hit);
                    var post=new Record(hit.Post);
                    if(hook.Post!=null)foreach(var field in hook.Post)if(field.Value!=null)post[field.Key]=field.Value;
                    post["origin"]="历史 + 钩子";
                    post["match"]=hit.Response!=null && hook.Response==hit.Response?"响应 ID 一致":"用量与时间匹配";
                    var merged=new UsageAttempt {Pre=hook.Pre,Post=post,Timing=hook.Timing};
                    merged.Price=prices.Cost(merged);
                    book.Rows.Add(merged);
                }
                book.Rows.AddRange(src.Rows.Where(r=>!matched.Contains(r)));
                book.Rows=book.Rows.OrderByDescending(r=>r.Time).ToList();
                book.Summarize();
                if(book.Rows.Count>0 && book.Updated==0)book.Updated=book.Rows[0].Time.ToUnixTimeSeconds();
                if(book.Rows.Count>0 && book.Created==0)book.Created=book.Rows.Last().Time.ToUnixTimeSeconds();
                if(book.Error=="本机缺少历史明细" && book.Measured==book.Total && book.Total>0)book.Error=null;
            }
            foreach(var b in books.Values.Where(b=>b.Child))
            {
                HistoryThread parent;
                var visited=new HashSet<string>{b.Id};
                var node=b;
                while(node.Child && node.Parent!=null && visited.Add(node.Parent) && books.TryGetValue(node.Parent,out parent))
                {
                    parent.Children.AddRange(b.Rows);
                    node=parent;
                }
            }
            return books;
        }
    }
}
