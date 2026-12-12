using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private readonly Dictionary<string,decimal> overrides=new Dictionary<string,decimal>();
        private Dictionary<string,string> projectNames=new Dictionary<string,string>();
        private readonly HashSet<string> conflicts=new HashSet<string>();
        private string editedProject;
        private static string ProjectId(HistoryThread b)
        {
            return b==null?"":b.ProjectKey??("unknown-"+b.Project);
        }
        private void IndexProjects()
        {
            var groups=books.Values.GroupBy(ProjectId).ToList();
            conflicts.Clear();
            projectNames=new Dictionary<string,string>();
            foreach(var g in groups)
            {
                var name=g.First().Project??"未分组";
                if(g.Key.StartsWith("unknown-") || g.Select(x=>x.Project).Distinct(StringComparer.OrdinalIgnoreCase).Count()>1)
                    conflicts.Add(g.Key);
                projectNames[g.Key]=name;
            }
            foreach(var group in projectNames.ToList().GroupBy(p=>p.Value).Where(g=>g.Count()>1))
                foreach(var pair in group)
                    projectNames[pair.Key]+=" · "+(conflicts.Contains(pair.Key)?"未识别":pair.Key.Substring(Math.Max(0,pair.Key.Length-8)));
        }
        private decimal LimitFor(string id)
        {
            decimal amount;
            return !conflicts.Contains(id) && overrides.TryGetValue(id,out amount)?amount:budgets[5];
        }
        private static string BudgetMonth(DateTime today)
        {
            return today.ToString("yyyyMM",Format);
        }
        private void ReadProjectLimits(string[] lines)
        {
            overrides.Clear();
            foreach(string line in lines.Where(x=>x.StartsWith("projectLimit=")))
            {
                var fields=line.Substring(13).Split(',');
                decimal amount;
                if(fields.Length==2 && Regex.IsMatch(fields[0],@"^(codex-[A-F0-9]{64}|external-(antigravity|zcode|dsh)|demo-(main|[0-9]+))$")
                    && Amount(fields[1],out amount))overrides[fields[0]]=amount;
            }
        }
        private void ProjectSettings(StackPanel view)
        {
            if(projectNames.Count==0){view.Children.Add(Note("同步项目后可单独设置月预算。",Muted));return;}
            var panel=Section("项目月预算   /   USD");
            var id=editedProject;
            if(id==null || !projectNames.ContainsKey(id))
            {
                id=ProjectId(SelectedBook);
                if(!projectNames.ContainsKey(id))id=projectNames.Keys.OrderBy(x=>projectNames[x]).First();
            }
            var lookup=projectNames.OrderBy(p=>p.Value).ToList();
            var picker=MenuChoice("切换项目",lookup.Select(p=>p.Value),s=>{editedProject=lookup.First(p=>p.Value==s).Key;Refresh();});
            var limit=LimitFor(id);
            decimal? used;
            projectFees.TryGetValue(id,out used);
            var label=(!overrides.ContainsKey(id)||conflicts.Contains(id)?"继承默认":"自定")+
                (limit==0?" · 已关闭":" · "+Money(limit)+"   "+Percent((double?)(used*100/limit)));
            panel.Children.Add(Pair(Truncated(projectNames[id]+"   ·   本月已知 "+Cost(used)+"   /   "+label,13,Ink),picker,5));
            if(conflicts.Contains(id))panel.Children.Add(Note("项目标识缺失或冲突，仅使用默认预算。",Warm));
            else
            {
                var amount=Entry(limit.ToString(Format),112);
                var status=Note("仅修改所选项目。其他项目继续沿用各自设置。",Muted);
                var bar=Horizontal();
                bar.Children.Add(amount);
                bar.Children.Add(Link("设为月预算",()=>{
                    decimal value;
                    if(!Amount(amount.Text,out value)||value<=0){status.Text="请输入大于 0 的美元金额。";status.Foreground=Warm;return;}
                    overrides[id]=value;SaveOptions();
                },true));
                bar.Children.Add(Link("继承默认",()=>{overrides.Remove(id);SaveOptions();}));
                bar.Children.Add(Link("关闭本项目预算",()=>{overrides[id]=0;SaveOptions();}));
                panel.Children.Add(bar);
                panel.Children.Add(status);
            }
            view.Children.Add(Block(panel));
        }

        // Persist only digests and threshold levels. Never write titles or request identifiers.
        private readonly Dictionary<string,int> receipts=new Dictionary<string,int>();
        private string receiptMonth;
        private bool receiptsDirty;
        private string ReceiptPath {get{return Path.Combine(home,"budget-alerts.txt");}}
        private void LoadBudgetHistory()
        {
            try
            {
                if(!File.Exists(ReceiptPath))return;
                foreach(string line in File.ReadLines(ReceiptPath))
                {
                    string[] pair=line.Split('=');
                    if(pair.Length==2 && Regex.IsMatch(pair[0],@"^[0-9]{6}-[A-F0-9]{64}$") &&
                        (pair[1]=="50" || pair[1]=="80" || pair[1]=="100"))receipts[pair[0]]=int.Parse(pair[1],Format);
                }
            }
            catch(IOException){preferenceError="暂时无法读取预算提醒记录。";}
            catch(UnauthorizedAccessException){preferenceError="无权读取预算提醒记录。";}
        }
        private bool BudgetCrossed(string key,decimal limit,int level,DateTime? asOf=null)
        {
            if(level==0)return false;
            var date=asOf??Today;
            string month=BudgetMonth(date);
            if(receiptMonth!=month)
            {
                var prior=BudgetMonth(date.AddMonths(-1));
                foreach(var old in receipts.Keys.Where(k=>!k.StartsWith(month)&&!k.StartsWith(prior)).ToList())receipts.Remove(old);
                receiptMonth=month;
            }
            string hash;
            using(var sha=System.Security.Cryptography.SHA256.Create())
                hash=BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key+"|"+limit.ToString("0.######",Format)))).Replace("-","");
            // Weekly budgets can span a month boundary.
            var id=month+"-"+hash;
            int last;
            if(receipts.TryGetValue(id,out last) && last>=level)return false;
            if(key.StartsWith("3|") && receipts.TryGetValue(BudgetMonth(date.AddMonths(-1))+"-"+hash,out last) && last>=level)return false;
            receipts[id]=level;
            receiptsDirty=true;
            return true;
        }
        private void SaveBudgetHistory()
        {
            if(!receiptsDirty || demo)return;
            try
            {
                var path=ReceiptPath;
                File.WriteAllLines(path+".pending",receipts.Select(p=>p.Key+"="+p.Value));
                if(File.Exists(path))File.Replace(path+".pending",path,null);else File.Move(path+".pending",path);
                receiptsDirty=false;
            }
            catch(Exception){preferenceError="预算提醒记录未保存，重启后可能再次提醒。";}
        }
        private List<string> BudgetEvents(HistoryThread b)
        {
            var alerts=new List<string>();
            var amounts=Amounts(b);
            var last=b==null?null:b.Rows.FirstOrDefault(r=>r.Post!=null && !r.Uncertain);
            string id=b==null?"":b.Id,month=BudgetMonth(Today);
            var keys=new[]{last==null?"":id+RequestKey(last),id,Today.Ticks.ToString(),StartOfWeek(Today).Ticks.ToString(),month,"",id};
            for(int i=0;i<budgets.Length;i++)
            {
                if(i==5)continue;
                int level=Level(amounts[i],budgets[i]);
                if(BudgetCrossed(i+"|"+keys[i],budgets[i],level))alerts.Add(BudgetNames[i]+"估值达到预算 "+level+"%");
            }
            foreach(var pair in projectFees)
            {
                var limit=LimitFor(pair.Key);
                int level=Level(pair.Value,limit);
                if(BudgetCrossed("5|"+month+"|"+pair.Key,limit,level))
                    alerts.Add(projectNames[pair.Key]+" 月预算达到 "+level+"%");
            }
            SaveBudgetHistory();
            return alerts;
        }
        private string QuietBudgets()
        {
            if(!notifyBudget || prices.Current)return "";
            var alerts=BudgetEvents(Book(conversation.Focus.ThreadId));
            return alerts.Count==0?"":"  预算变动 "+alerts.Count+" 项 · "+string.Join("，",alerts.Take(3))+"（未推送）";
        }
    }
}
