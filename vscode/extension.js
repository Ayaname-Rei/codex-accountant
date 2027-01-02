'use strict';
const vscode = require('vscode');
const {spawn} = require('node:child_process');
const {createInterface} = require('node:readline');
const fs = require('node:fs');
const path = require('node:path');
const {randomBytes} = require('node:crypto');
const windows = require('./windows');
const history = require('./history');
const archive = require('./archive');
const id = 'codexAccountant.';
const config = () => vscode.workspace.getConfiguration('codexAccountant');
const compact = n => Intl.NumberFormat('en-US',{notation:'compact',maximumFractionDigits:1}).format(n);
const usd = n => n == null ? '—' : n > 0 && n < .01 ? '<$0.01' : '$' + n.toFixed(2);
const label = m => m === 300 ? '5h' : '周';
const wsl = () => vscode.env.remoteName==='wsl';
const quotaSeconds = () => config().get('quotaRefreshSeconds',120);
const restricted = () => !vscode.workspace.isTrusted;
function workspaceUris(){
    return [vscode.workspace.workspaceFile,...(vscode.workspace.workspaceFolders || []).map(f=>f.uri)].filter(Boolean);
}
function wslDistro() {
    const roots=workspaceUris();
    const remote=roots.filter(uri=>uri.scheme==='vscode-remote');
    if(!roots.length && vscode.window.activeTextEditor)remote.push(vscode.window.activeTextEditor.document.uri);
    const name=/^wsl\+([a-z0-9][a-z0-9_. -]{0,127})$/i.exec(remote[0]?.authority)?.[1];
    if(!name || remote.some(u=>u.scheme!=='vscode-remote' || u.authority.toLowerCase()!=='wsl+'+name.toLowerCase()))return;
    if(roots.some(u=>u.scheme==='file'))return;
    return name;
}

function folders() {
    if(restricted())return [];
    const roots=[];
    for(const {uri} of vscode.workspace.workspaceFolders || []) {
        if(wsl() && uri.scheme==='vscode-remote' && uri.authority.toLowerCase()==='wsl+'+wslDistro()?.toLowerCase())
            roots.push(uri.path);
        else if(!wsl() && uri.scheme==='file')roots.push(uri.fsPath);
        else return [];
    }
    return roots;
}

function launchMeter(ctx, distro) {
    const options={cwd:ctx.extensionPath,windowsHide:true,shell:false,stdio:['pipe','pipe','ignore']};
    const file=name=>path.join(ctx.extensionPath,name);
    if(!distro)return spawn(file('CodexMeter.exe'),[],options);
    // Send only the bundled reader and prices over stdin. No workspace code or shell.
    const code=fs.readFileSync(file('wsl_meter.py'),'base64');
    const prices=JSON.stringify(JSON.parse(fs.readFileSync(file('prices.json'),'utf8')));
    const proc=spawn(path.join(process.env.SystemRoot,'System32','wsl.exe'),
        ['--distribution',distro,'--exec','/usr/bin/python3','-I','-S','-u','-c',
         'import sys,base64;exec(base64.b64decode(sys.stdin.buffer.readline()))'],options);
    proc.stdin.write(code+'\n'+prices+'\n');
    return proc;
}

function activate(ctx) {
    const bar = vscode.window.createStatusBarItem('codexAccountant.summary', vscode.StatusBarAlignment.Right, 32);
    bar.name = 'Codex 用量监控';
    bar.command = id+'open';
    const subscriptions = ctx.subscriptions;
    const file = name=>path.join(ctx.extensionPath,name);
    let index = wsl()?null:ctx.globalState.get('index') || null;
    let selection=wsl()?'wsl':ctx.globalState.get('windowsSource','vscode');
    const accountMode=()=>!wsl() && selection==='vscode';
    const automatic=()=>wsl() || accountMode();
    const readTurns=windows.turnReader();
    let controller,account,activeDistro,archiveRoot,archiveOwner;
    let project = ctx.workspaceState.get('project',false);
    let child, timer, quotaTimer, deadline, panel, state = {loading:true}, busy=false, disposed=false;
    let reads=0, rendered=0, queued=null;
    function draw() {
        const mode = config().get('statusBar','summary');
        if (state.loading) {
            bar.text='$(sync~spin) Codex';
            bar.tooltip='正在读取本地用量';
        } else if (state.error || !state.available) {
            bar.text='$(warning) Codex';
            bar.tooltip=state.error || (restricted()?'未找到 Windows 桌面账本':'点击选择 Codex 数据来源');
        } else {
            const d=state.periods[0];
            const scope=(state.workspace?'当前工作区':wsl()?'WSL':accountMode()?'VS Code':'本机')+(automatic()?' · 全部账户':'');
            const limits=state.windows.filter(w=>w.fresh);
            const quota=limits.map(w=>label(w.minutes)+' '+Number(w.remaining.toFixed(1))+'%'+
                (mode==='quota' && w.left!=null?' ≈'+usd(w.left)+(w.historyCount?'*':''):'')).join(' · ');
            const references=state.windows.filter(w=>!w.fresh && w.label && w.capacity!=null);
            const api=accountMode() && state.apiPeriods?.[0];
            const cost=api?'≈'+usd(api.usd):usd(d.usd);
            const text=mode==='quota'?(quota || references.map(w=>label(w.minutes)+' 历史总额≈'+usd(w.capacity)).join(' · ') || '额度待更新'):mode==='cost'?cost:
                [compact(d.tokens)+' tok',cost,quota].filter(Boolean).join(' · ');
            bar.text='$(pulse) Codex '+text;
            bar.tooltip=[...(wsl()?['WSL · '+state.distro]:[]),scope+' · 今日  ·  '+d.tokens.toLocaleString('en-US')+' Token  ·  '+cost,
                (api?'明细请求 ':'请求 ')+d.count+' 次，已计价 '+d.priced+' 次',
                ...(api?['含续聊推断 '+api.inferred+' 次，约 '+usd(api.inferredUsd)+
                    (api.cached?'（上次在线核对）':'')+'，不计入明细和历史账本']:[]),
                ...(automatic()?[state.account?'额度账户 · '+state.account:'无法确认登录账户，暂停额度估算']:[]),
                ...limits.map(w=>label(w.minutes)+' 剩余 '+Number(w.remaining.toFixed(1))+'%  ·  '+
                    (w.capacity==null?'等待有效用量':'API 剩余约 '+usd(w.left)+' / 总额约 '+usd(w.capacity))+
                    (w.label?' · '+w.label+(w.historyCount?'（* 含 '+w.historyCount+' 个历史周期）':''):'')+
                    (w.confidence && w.capacity!=null?' · 可信度'+w.confidence:'')),
                ...references.map(w=>label(w.minutes)+' 历史总额约 '+usd(w.capacity)+' · 等待更新'),
                ...(state.updating?['正在查询 Codex 额度…']:state.quotaFailed?['在线查询失败，显示最近可用记录']:[]),
                '点击查看用量面板'].join('\n');
        }
        if(wsl())bar.text=bar.text.replace('Codex', 'Codex · WSL');
        if(mode==='hidden')bar.hide();else bar.show();
        if(panel)panel.webview.postMessage({...state,wsl:wsl(),restricted:restricted(),revision:reads});
    }
    function stop() {
        controller?.abort();
        controller=account=archiveRoot=archiveOwner=undefined;
        clearTimeout(deadline);
        queued=null;
        busy=false;
        const old=child;
        child=undefined;
        activeDistro=undefined;
        if(old)old.kill();
    }
    function fail(message) {
        stop();
        state={error:message};
        draw();
    }
    async function refresh(mode='local') {
        if(disposed)return;
        if(busy){
            if(automatic() && mode!=='local' && queued!=='manual')queued=mode;
            return;
        }
        if(process.platform!=='win32')return fail('此版本仅支持 Windows x64 本地扩展宿主。');
        if(restricted() && (wsl() || selection!=='desktop'))return fail('受限窗口已暂停读取账户和会话。请在受信任窗口中使用。');
        const distro=wsl()?wslDistro():null;
        if(wsl() && !distro)return fail('无法确定唯一的 WSL 发行版，请在此窗口打开同一发行版的文件夹。');
        if(!wsl() && workspaceUris().some(u=>/^wsl\+/i.test(u.authority) || /^wsl(?:\$|\.localhost)$/i.test(u.authority)))
            return fail('请通过 Remote - WSL 打开此目录，已暂停 Windows 计量。');
        if(child && activeDistro!==distro){stop();state={loading:true};draw();}
        const sourceIndex=!wsl() && selection==='direct'?index:null;
        if(!automatic() && selection!=='desktop' && !sourceIndex)return fail('请重新选择数据来源。');
        const local=(automatic() || sourceIndex) && project ? folders() : [];
        if((automatic() || sourceIndex) && project && !local.length)return fail('无法识别工作区目录，请在统计范围选择全部。');
        busy=true;
        deadline=setTimeout(()=>fail('读取超时，请重试或切换数据来源。'),90000);
        const request={index:sourceIndex,folders:local};
        if(accountMode()){
            const current=controller=new AbortController();
            try {
                const next=await windows.read(vscode,ctx.extension.packageJSON.version,current.signal,mode,quotaSeconds(),account,
                    ()=>{if(!current.signal.aborted){state={loading:true};draw();}});
                if(current.signal.aborted)return;
                const turns=await readTurns(ctx.logUri);
                if(current.signal.aborted)return;
                account=next;
                request.aggregate=true;
                request.index=next.index;
                request.turns=history.turnsFor(ctx.globalState,next,turns,true);
                if(next.accountId)Object.assign(request,{accountId:next.accountId,userId:next.userId,plan:next.plan,
                    quota:history.windowsQuota(ctx.globalState,next,true)});
            } catch(e) {
                if(current.signal.aborted)return;
                return fail(e instanceof windows.AccountError?e.message:'无法查询 VS Code 账户，请确认官方 Codex 扩展可用并重试。');
            }
        }
        archiveRoot=!distro && !restricted() && archive.available && request.index;
        archiveOwner=archiveRoot && accountMode()?{aggregate:true,accountId:request.accountId,userId:request.userId,plan:request.plan,
            threads:new Set(request.turns.map(ref=>ref.slice(0,64)))}:null;
        if(archiveRoot)request.archives=true;
        if(!child){
            try { child=launchMeter(ctx,distro);activeDistro=distro; }
            catch { return fail('无法启动计量程序，请检查扩展文件。'); }
            const proc=child;
            const lost=()=>{if(child===proc)fail(wsl()?'无法启动 WSL 计量，请检查发行版和 /usr/bin/python3。':'计量程序未能运行。请检查安装包并重试。');};
            proc.on('error',lost);
            proc.on('exit',lost);
            proc.stdin.on('error',lost);
            const lines=createInterface({input:proc.stdout});
            lines.on('line',line=>{
                if(child!==proc || !busy)return;
                try {
                    const result=JSON.parse(line);
                    if(!distro && typeof result.archive==='string'){
                        const reply=content=>{
                            if(child===proc && busy)proc.stdin.write(content+'\n');
                        };
                        if(!archiveRoot || restricted())reply('!');
                        else archive.readArchive(archiveRoot,result.archive,archiveOwner).then(
                            bytes=>reply(bytes.toString('base64')),()=>reply('!'));
                        return;
                    }
                    if(distro && wslDistro()!==distro)return reset();
                    if(distro && typeof result.quotaScope==='string'){
                        const previous=restricted()?[]:history.wslPairs(ctx.globalState,distro,result.quotaScope);
                        proc.stdin.write(JSON.stringify(previous)+'\n');
                        return;
                    }
                    if(result.available && result.source!==(distro?'wsl':selection))
                        return fail('计量来源已改变，请重新加载窗口。');
                    if(distro)result.distro=distro;
                    if(automatic() && result.available && !result.error)
                        history.enrich(result,ctx.globalState,account,distro,()=>{if(!disposed && state===result)draw();});
                    if(wsl() && result.updating){state=result;draw();return;}
                    clearTimeout(deadline);
                    busy=false;
                    if(result.error)return fail(wsl()?result.error:'无法读取计量文件。请检查数据目录、读取权限，或稍后重试。');
                    reads++;
                    state=result;
                    if(accountMode())Object.assign(state,{account:account.display?(account.custom?'自定义 Codex · ':'')+account.display:null,
                        quotaFailed:account.failed,quotaSeconds:quotaSeconds()});
                    draw();
                    if(queued){const next=queued;queued=null;refresh(next);}
                } catch { fail('计量程序返回的数据格式异常，请重新加载扩展。'); }
            });
        }
        if(wsl())Object.assign(request,{history:true,quotaSeconds:quotaSeconds(),forceQuota:mode==='manual',scheduled:mode==='scheduled'});
        child.stdin.write(JSON.stringify(request)+'\n');
    }
    function configure() {
        clearInterval(timer);
        clearInterval(quotaTimer);
        if(automatic() && quotaSeconds())quotaTimer=setInterval(()=>refresh('scheduled'),quotaSeconds()*1000);
        timer=setInterval(refresh, Math.max(10,config().get('refreshSeconds',30))*1000);
        draw();
    }
    function reset() {
        stop();
        state={loading:true};
        draw();
        refresh();
    }
    async function source() {
        if(wsl())return vscode.window.showInformationMessage(restricted()?'受限窗口已暂停读取 WSL 数据。':
            '此窗口累计 WSL（'+(state.distro || wslDistro() || '未知')+'）当前数据目录内全部账户的 Codex 用量。仅额度随登录账户切换。');
        if(restricted())return vscode.window.showInformationMessage('请在受信任窗口中切换数据来源。');
        const pick=await vscode.window.showQuickPick([
            {label:'VS Code 全部账户（默认）',description:'累计 Windows 的 VS Code 请求，仅额度按当前登录账户估算',key:'vscode'},
            {label:'桌面账本',description:'桌面应用的本机合计与额度快照，不区分账户',key:'desktop'},
            {label:'直接读取 Codex 计量',description:'指定本机目录，不区分账户和客户端',key:'direct'}
        ],{title:'选择数据来源 · 各来源独立统计'});
        if(!pick)return;
        let dir=null;
        if(pick.key==='direct'){
            const choices=await vscode.window.showOpenDialog({title:'选择 Codex 数据目录（如 .codex）',canSelectFiles:false,
                canSelectFolders:true,canSelectMany:false,openLabel:'读取其中的本机计量记录'});
            if(!choices)return;
            const folder=choices[0];
            if(folder.scheme!=='file'|| !/^[a-z]:\\/i.test(folder.fsPath) ||
                !fs.existsSync(path.join(folder.fsPath,'state_5.sqlite')) || !fs.existsSync(path.join(folder.fsPath,'sessions')))
                return vscode.window.showWarningMessage('请选择含 state_5.sqlite 和 sessions 的本地 Codex 数据目录。');
            dir=folder.fsPath;
        }
        if(dir){index=dir;await ctx.globalState.update('index',dir);}
        selection=pick.key;
        reset();
        configure();
        await ctx.globalState.update('windowsSource',selection);
    }
    async function scope() {
        if(wsl() && restricted())return vscode.window.showInformationMessage('受限窗口已暂停读取 WSL 数据。');
        if(restricted())return vscode.window.showInformationMessage('请在受信任窗口中切换统计范围。');
        if(!automatic() && selection==='desktop')return vscode.window.showInformationMessage('桌面账本显示本机合计。切换数据来源后可按工作区筛选。','选择来源')
            .then(action=>action && source());
        const opts=[{label:wsl()?'WSL 全部账户':accountMode()?'VS Code 全部账户':'本机全部',filter:false}];
        if(folders().length)opts.push({label:'当前工作区',description:'按工作区根目录精确匹配，额度保持全局',filter:true});
        const pick=await vscode.window.showQuickPick(opts,{title:'统计范围'});
        if(!pick)return;
        project=pick.filter;
        await ctx.workspaceState.update('project',project);
        if(automatic()){
            if(busy)queued=queued || 'local';
            else refresh();
        } else reset();
    }
    function open() {
        if(panel){panel.reveal();refresh();return;}
        panel=vscode.window.createWebviewPanel('codexAccountant.dashboard','Codex 用量监控',vscode.ViewColumn.Active,
            {enableScripts:true,localResourceRoots:[]});
        const view=panel.webview;
        const listener=view.onDidReceiveMessage(msg=>{
            if(msg==='ready')draw();
            else if(msg?.rendered===reads && state.available)rendered=reads;
            else if(msg==='refresh')refresh('manual');
            else if(msg==='source')source();
            else if(msg==='scope')scope();
        });
        panel.onDidDispose(()=>{listener.dispose();panel=undefined;rendered=0;});
        view.html=fs.readFileSync(file('panel.html'),'utf8').replaceAll('__NONCE__',randomBytes(16).toString('hex'));
        refresh();
    }
    for(const [key,fn] of Object.entries({open,refresh:()=>refresh('manual'),source,scope}))
        subscriptions.push(vscode.commands.registerCommand(id+key,fn));
    subscriptions.push(bar,vscode.workspace.onDidChangeConfiguration(e=>{
        if(accountMode() && (e.affectsConfiguration('chatgpt.cliExecutable') || e.affectsConfiguration('chatgpt.runCodexInWindowsSubsystemForLinux')))reset();
        if(e.affectsConfiguration('codexAccountant')){configure();refresh();}
    }),vscode.workspace.onDidChangeWorkspaceFolders(reset),vscode.workspace.onDidGrantWorkspaceTrust(reset),
    vscode.window.onDidChangeWindowState(e=>{if(e.focused)refresh();}),
    {dispose(){disposed=true;clearInterval(timer);clearInterval(quotaTimer);stop();if(panel)panel.dispose();}});
    configure();
    refresh();
    // Integration checks can observe readiness, never paths, costs, or usage data.
    return Object.freeze({health:()=>({reads,rendered,available:!!state.available,
        statusReady:!!state.available && config().get('statusBar','summary')!=='hidden',
        restricted:restricted(),wsl:wsl(),desktop:state.source==='desktop',vscode:state.source==='vscode'})});
}
module.exports={activate};
