using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Security;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private FrameworkElement ExportButtons(IEnumerable<HistoryThread> source,bool detail,string periodLabel=null,List<object[]> comparison=null)
        {
            var bar=Horizontal();
            var notice=Truncated("",11,Mint);
            notice.MaxWidth=124;
            bar.Children.Add(notice);
            foreach(string kind in new[]{"CSV","Excel","HTML","MD"})
            {
                var b=Action(kind,false);
                b.Padding=new Thickness(8,3,8,3);
                b.Margin=new Thickness(5,0,0,0);
                b.ToolTip=(redact?"脱敏导出":"导出")+(periodLabel??(detail?"当前任务明细":"筛选的对话汇总"))+"到本机 Data / Exports"+(kind=="MD"?" 并复制 Markdown 摘要":"");
                b.IsEnabled=source.Any();
                b.Click+=(s,e)=>{
                    try
                    {
                        string saved=Export(source,detail,kind,periodLabel,comparison);
                        notice.Text="已保存 · 打开目录";
                        if(kind=="MD")
                        {
                            try{Clipboard.SetText(File.ReadAllText(saved));notice.Text="已复制 · 打开目录";}
                            catch(System.Runtime.InteropServices.ExternalException){notice.Text="已保存 · 未复制";}
                        }
                        notice.ToolTip=saved;
                        notice.Cursor=System.Windows.Input.Cursors.Hand;
                        notice.Tag=Path.GetDirectoryName(saved);
                        exportNotice="已保存到 "+saved;
                    }
                    catch(Exception){notice.Text="保存失败";notice.Foreground=Warm;}
                };
                bar.Children.Add(b);
            }
            notice.MouseLeftButtonUp+=(s,e)=>{
                if(notice.Tag==null)return;
                try {System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo((string)notice.Tag){UseShellExecute=true});}
                catch(Exception){notice.Text="无法打开目录";}
            };
            return bar;
        }
        private IEnumerable<object[]> RawReport(IEnumerable<HistoryThread> source,bool detail)
        {
            if(detail)yield return new object[]{"对话","对话 ID","时间 "+Zone,"轮次","模型","代理","状态","输入","缓存读取","缓存写入","输出","推理","Token","API 估值 USD","未缓存输入 USD","缓存读取 USD","缓存写入 USD","输出 USD","档位","强度","耗时(秒)","来源","响应 ID","备注","项目","核对状态","缓存净节省 USD","计价依据","匹配方式","核对原因","平均输出 Token/s","首字延迟 ms","首字来源","计时备注"};
            else yield return new object[]{"对话","对话 ID","项目","创建 "+Zone,"更新 "+Zone,"已归档","累计 Token","有明细 Token","已计价 Token","请求数","API 估值 USD","覆盖情况","关联子代理 USD（单列）"};
            foreach(var b in source)
            {
                if(!detail)
                {
                    yield return new object[]{b.Title,b.Id,b.Project,b.Date(b.Created),b.Date(b.Updated),b.Archived?"是":"否",b.Total>0?(long?)b.Total:null,
                        Sum(b.Rows,r=>r.Total),b.Priced,b.Rows.Count==0?(int?)null:new CoverageStats(b.Rows).Count,b.Fee,b.Coverage,Estimate(b.Children)};
                    continue;
                }
                foreach(var r in b.Rows.Concat(b.Children).OrderByDescending(x=>x.Time))
                {
                    bool paid=r.Price.HasValue;
                    yield return new object[]{TitleOf(r),r.Thread,r.Time.ToOffset(DisplayZone).ToString("yyyy-MM-dd HH:mm:ss",Format),r.Turn,r.Model,r.Agent,r.Status,
                        r.Input,r.Cached,Ledger.Number(r.Post,"cacheWrite"),r.Output,r.Reasoning,r.Total,r.Price,
                        paid?(decimal?)r.InputPrice:null,paid?(decimal?)r.CachedPrice:null,paid?(decimal?)r.WritePrice:null,paid?(decimal?)r.OutputPrice:null,
                        r.Band,r.Effort,r.Duration,r.Origin,r.Response,r.Thread!=b.Id?"关联子代理，单列":"",ProjectOf(r),r.Reason,paid?(decimal?)r.NetSaved:null,r.Basis,Ledger.Text(r.Post,"match"),r.Issue,ResponseTiming.Throughput(r),ResponseTiming.First(r),ResponseTiming.Source(r),ResponseTiming.Missing(r)};
                }
            }
        }
        private IEnumerable<object[]> Report(IEnumerable<HistoryThread> source,bool detail)
        {
            bool header=true;
            foreach(var row in RawReport(source,detail))
            {
                if(!cny)yield return row;
                else
                {
                    var amount=row[detail?13:10];
                    yield return row.Concat(new object[]{header?(object)"API 估值 CNY":amount==null?null:(object)((decimal)amount*fx),header?(object)"USD/CNY":fx}).ToArray();
                }
                header=false;
            }
        }
        private static string Esc(string s) {return SecurityElement.Escape(new string(s.Where(c=>c>=32 || c=='\n').ToArray()));}
        private static string Csv(object v)
        {
            var s=Convert.ToString(v,Format);
            if(v is string && s.TrimStart().Length>0 && "=+-@".Contains(s.TrimStart()[0]))s="'"+s;
            return "\""+s.Replace("\"","\"\"")+"\"";
        }
        private static void Part(ZipArchive zip,string name,string xml)
        {
            using(var w=new StreamWriter(zip.CreateEntry(name).Open(),new UTF8Encoding(false)))w.Write(xml);
        }
        private static void Workbook(Stream file,Dictionary<string,IEnumerable<object[]>> sheets)
        {
            const string ns="http://schemas.openxmlformats.org/";
            const string rel=ns+"officeDocument/2006/relationships";
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
            {
                string schema=ns+"spreadsheetml/2006/main";
                string worksheet="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml";
                var types=new StringBuilder("<Types xmlns='"+ns+"package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/>");
                string header="<Relationships xmlns='"+ns+"package/2006/relationships'>";
                Part(zip,"_rels/.rels",header+"<Relationship Id='rId1' Type='"+rel+"/officeDocument' Target='xl/workbook.xml'/></Relationships>");
                var links=new StringBuilder(header);
                var book=new StringBuilder("<workbook xmlns='"+schema+"' xmlns:r='"+rel+"'><sheets>");
                int index=0;
                foreach(var sheet in sheets)
                {
                    index++;
                    string path="worksheets/sheet"+index+".xml";
                    types.Append("<Override PartName='/xl/"+path+"' ContentType='"+worksheet+"'/>");
                    links.Append("<Relationship Id='rId"+index+"' Type='"+rel+"/worksheet' Target='"+path+"'/>");
                    book.Append("<sheet name='"+Esc(sheet.Key)+"' sheetId='"+index+"' r:id='rId"+index+"'/>");
                    WriteSheet(zip,path,schema,sheet.Value);
                }
                Part(zip,"[Content_Types].xml",types+"</Types>");
                Part(zip,"xl/_rels/workbook.xml.rels",links+"</Relationships>");
                Part(zip,"xl/workbook.xml",book+"</sheets></workbook>");
            }
        }
        private static void WriteSheet(ZipArchive zip,string path,string schema,IEnumerable<object[]> rows)
        {
                using(var output=new StreamWriter(zip.CreateEntry("xl/"+path).Open(),new UTF8Encoding(false)))
                {
                    output.Write("<worksheet xmlns='"+schema+"'><sheetViews><sheetView workbookViewId='0'><pane ySplit='1' topLeftCell='A2' activePane='bottomLeft' state='frozen'/></sheetView></sheetViews><cols><col min='1' max='2' width='40' customWidth='1'/><col min='3' max='27' width='22' customWidth='1'/></cols><sheetData>");
                    foreach(var row in rows)
                    {
                        output.Write("<row>");
                        foreach(var value in row)output.Write(value==null?"<c/>":value is string?"<c t='inlineStr'><is><t>"+Esc((string)value)+"</t></is></c>":"<c><v>"+Convert.ToString(value,Format)+"</v></c>");
                        output.Write("</row>");
                    }
                    output.Write("</sheetData></worksheet>");
                }
        }

        private sealed class Aliases
        {
            internal bool Redact;
            private readonly Dictionary<string,string> names=new Dictionary<string,string>();
            internal string Name(string type,string key)
            {
                if(!Redact)return key;
                string id=type+"/"+key;
                if(!names.ContainsKey(id))names[id]=type+" "+(names.Count+1);
                return names[id];
            }
            internal IEnumerable<object[]> Apply(IEnumerable<object[]> rows,bool detail)
            {
                bool first=true;
                foreach(var row in rows)
                {
                    if(!first && Redact)
                    {
                        row[0]=Name("对话",row[1] as string);row[1]=null;
                        int project=detail?24:2;
                        row[project]=Name("项目",row[project] as string);
                        if(detail){row[3]=null;row[22]=null;}
                    }
                    first=false;yield return row;
                }
            }
        }
        private IEnumerable<object[]> Groups(IEnumerable<UsageAttempt> usage,bool projects,Aliases aliases)
        {
            yield return new object[]{projects?"项目":"模型","请求","已计价","Token","API 估值 USD","缓存净节省 USD"};
            foreach(var g in usage.Where(r=>r.Post!=null && !r.Uncertain).GroupBy(r=>projects?ProjectOf(r):r.Model).OrderByDescending(g=>Estimate(g)))
            {
                var fee=Estimate(g);
                yield return new object[]{projects?aliases.Name("项目",g.Key):g.Key,g.Count(),g.Count(r=>r.Price.HasValue),
                    Sum(g,r=>r.Total),fee,fee.HasValue?(decimal?)g.Sum(r=>r.NetSaved):null};
            }
        }
        private string Export(IEnumerable<HistoryThread> source,bool detail,string kind,string periodLabel=null,List<object[]> comparison=null)
        {
            string directory=Path.Combine(home,"Exports");
            Directory.CreateDirectory(directory);
            string path=Path.Combine(directory,(periodLabel!=null?"usage-":detail?"requests-":"history-")+DateTimeOffset.UtcNow.ToOffset(DisplayZone).ToString("yyyyMMdd-HHmmss-fff",Format)+"-"+Guid.NewGuid().ToString("N").Substring(0,6)+"."+(kind=="Excel"?"xlsx":kind.ToLowerInvariant()));
            var list=source.ToList();
            var aliases=new Aliases{Redact=redact};
            var rows=aliases.Apply(Report(list,detail),detail);
            var usage=list.SelectMany(b=>detail?b.TaskRows:b.Rows).ToList();
            string scope=periodLabel??(detail?"所选对话与全部关联子代理":"筛选的对话累计值，关联子代理单列");
            var audit=new CoverageStats(usage);
            var summary=new List<object[]>{
                new object[]{"统计口径","数值"},new object[]{"范围",scope},new object[]{"价格快照",prices.Label},
                new object[]{"已结束请求（排除疑似重复）",audit.Count},new object[]{"已计价",audit.Priced},
                new object[]{"请求计价率",audit.Ratio},new object[]{"缺少单价",audit.MissingRate},
                new object[]{"缺少用量",audit.MissingUsage},new object[]{"估值范围",audit.Label},
                new object[]{"Token（明细）",Sum(usage,r=>r.Total)},new object[]{"API 估值 USD",Estimate(usage)},
                new object[]{"疑似重复（未计价）",audit.Excluded},new object[]{"脱敏",redact?"是":"否"}};
            if(cny){summary.Add(new object[]{"USD/CNY",fx});summary.Add(new object[]{"API 估值 CNY",Estimate(usage)*fx});}
            if(comparison!=null)summary.AddRange(comparison);
            using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write))
            {
                if(kind=="Excel")
                {
                    var sheets=new Dictionary<string,IEnumerable<object[]>>();
                    sheets["汇总"]=summary;
                    sheets[detail?"调用明细":"历史对话"]=rows;
                    sheets["项目排行"]=Groups(usage,true,aliases);
                    sheets["模型排行"]=Groups(usage,false,aliases);
                    sheets["未计价与异常"]=aliases.Apply(Report(list.Select(b=>new HistoryThread{Id=b.Id,Title=b.Title,Project=b.Project,
                        Rows=(detail?b.TaskRows:b.Rows).Where(r=>!r.Price.HasValue||IsAlert(r,7)).ToList()}),true),true);
                    Workbook(file,sheets);
                }
                else using(var output=new StreamWriter(file,new UTF8Encoding(true)))
                {
                    if(kind=="MD")
                    {
                        output.WriteLine("# Codex 用量摘要\n\n| 统计口径 | 数值 |\n|---|---:|");
                        foreach(var line in summary.Skip(1))
                            output.WriteLine("| "+line[0]+" | "+Esc(Convert.ToString(line[1]??"—",Format)).Replace("|","&#124;").Replace("\n"," ")+" |");
                        output.WriteLine();
                        output.WriteLine("API 价格估值仅供参考，未计价请求不计入金额。");
                    }
                    else if(kind=="CSV")foreach(var row in rows)output.WriteLine(string.Join(",",row.Select(Csv)));
                    else
                    {
                        output.Write("<!doctype html><html lang='zh-CN'><meta charset='utf-8'><title>Codex 用量监控</title><style>body{background:#101318;color:#edf3ff;font:14px system-ui;margin:32px}table{border-collapse:collapse;white-space:nowrap}td,th{padding:12px;border-bottom:1px solid #324158;text-align:right}th{background:#20314e;color:#95e6da;position:sticky;top:0}tr:hover{background:#1c2a41}td:first-child{text-align:left;max-width:340px;overflow:hidden;text-overflow:ellipsis}</style><h1>Codex · "+Esc(scope)+"</h1><p>API 价格估算，未计价项留空。价格快照 "+Esc(prices.Label)+"</p><table>");
                        foreach(var line in summary.Skip(3).Take(9))output.Write("<tr><th>"+Esc((string)line[0])+"</th><td>"+Esc(Convert.ToString(line[1]??"—",Format))+"</td></tr>");
                        output.Write("</table><table>");
                        if(comparison!=null)
                        {
                            foreach(var line in comparison)output.Write("<tr><th>"+Esc((string)line[0])+"</th><td>"+Esc((string)line[1])+"</td></tr>");
                            output.Write("</table><table>");
                        }
                        string tag="th";
                        foreach(var row in rows)
                        {
                            output.Write("<tr>");
                            foreach(var v in row)output.Write("<"+tag+">"+Esc(Convert.ToString(v,Format))+"</"+tag+">");
                            output.Write("</tr>");tag="td";
                        }
                        output.Write("</table></html>");
                    }
                }
            }
            return path;
        }
    }
}
