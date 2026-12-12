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
        private Dictionary<string,List<UsageAttempt>> parsed=new Dictionary<string,List<UsageAttempt>>();
        private string root,signature,zstd;
        internal int Changed,Failed;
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
        private static Dictionary<string,List<string>> Discover(string root,List<HistoryThread> catalog)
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

        internal Dictionary<string,HistoryThread> Scan(bool force)
        {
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
            using(var db=new Ledger(Path.Combine(home,"history-v4.sqlite")))
            {
                if(files==null)files=db.RestoreMeters();
                foreach(var item in catalog)
                {
                    var responses=new HashSet<string>();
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
                            string stamp=f.CreationTimeUtc.Ticks+".v4."+f.LastWriteTimeUtc.Ticks+"."+f.Length;
                            if(file==null || stamp!=file.Stamp)
                            {
                                bool reset=path.EndsWith(".zst") || file==null || f.Length<=file.Offset || !file.Stamp.StartsWith(f.CreationTimeUtc.Ticks+".v4.");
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
                            item.Rows.AddRange(list.Where(r=>r.Response==null || responses.Add(r.Response)));
                            if(item.Child && item.Parent==null)item.Parent=list.Select(r=>ConversationFocus.NormalizeThreadId(r.Session)).FirstOrDefault(x=>x!=null && x!=item.Id);
                        }
                    }
                    catch(NotSupportedException){item.Error="缺少 Zstandard 解码器";Failed++;}
                    catch(Exception) { item.Error="同步失败，将重试";Failed++; }
                    item.File=null;
                }
            }
            string next=string.Join("|",catalog.Select(t=>t.Id+":"+t.Total+":"+t.Updated+":"+t.Title+":"+t.Archived+":"+t.Error+":"+t.Rows.Count));
            if(!force && next==signature && Changed==0)return null;
            signature=next;
            return catalog.ToDictionary(t=>t.Id);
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
                var book=new HistoryThread {Id=id,Title=src.Title,Total=src.Total,Child=src.Child,Project=src.Project,Parent=src.Parent,Model=src.Model,
                    Created=src.Created,Updated=src.Updated,Archived=src.Archived,Error=src.Error};
                books[id]=book;
                var saved=src.Rows.Where(r=>r.Response!=null).ToDictionary(r=>r.Response);
                var matched=new HashSet<UsageAttempt>();
                var seenHooks=new HashSet<string>();
                foreach(var hook in grouped[id])
                {
                    UsageAttempt hit=null;
                    if(hook.Response!=null)
                    {
                        if(!seenHooks.Add(hook.Response))continue;
                        saved.TryGetValue(hook.Response,out hit);
                    }
                    if(hit==null && hook.Post!=null && hook.Total!=null)
                        hit=src.Rows.Where(r=>!matched.Contains(r) && (r.Response==null || hook.Response==null) &&
                            (r.Turn==null || r.Turn==hook.Turn) && r.Input==hook.Input && r.Output==hook.Output &&
                            Math.Abs((r.Time-hook.Time).TotalSeconds)<15).OrderBy(r=>Math.Abs((r.Time-hook.Time).TotalSeconds)).FirstOrDefault();
                    if(hit==null) { book.Rows.Add(hook); continue; }
                    matched.Add(hit);
                    var post=new Record(hit.Post);
                    if(hook.Post!=null)foreach(var field in hook.Post)if(field.Value!=null)post[field.Key]=field.Value;
                    post["origin"]="历史 + 钩子";
                    var merged=new UsageAttempt {Pre=hook.Pre,Post=post};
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
                if(b.Parent!=null && books.TryGetValue(b.Parent,out parent) && !parent.Child)
                    parent.Children.AddRange(b.Rows);
            }
            return books;
        }
    }
}
