'use strict';
const vscode = require('vscode');
const {spawn} = require('node:child_process');
const {createInterface} = require('node:readline');
const fs = require('node:fs');
const path = require('node:path');
const {randomBytes} = require('node:crypto');
const id = 'codexAccountant.';
const config = () => vscode.workspace.getConfiguration('codexAccountant');
const compact = n => Intl.NumberFormat('en-US',{notation:'compact',maximumFractionDigits:1}).format(n);
const usd = n => n == null ? '—' : n > 0 && n < .01 ? '<$0.01' : '$' + n.toFixed(2);
const label = m => m === 300 ? '5h' : '周';
const wsl = () => vscode.env.remoteName==='wsl';
const restricted = () => !vscode.workspace.isTrusted;
function folders() {
    if(restricted())return [];
    const roots=[];
    for(const {uri} of vscode.workspace.workspaceFolders || []) {
        if(uri.scheme==='file')roots.push(uri.fsPath);
        else if(wsl() && uri.scheme==='vscode-remote') {
            // Only used as a project key. Never open a path supplied by the workspace.
            const mount=/^\/mnt\/([a-z])(?:\/(.*))?$/i.exec(uri.path);
            if(!mount || /[\\:\x00]/.test(uri.path) || uri.path.split('/').some(s=>s==='..'||s==='.'))return [];
            roots.push(mount[1].toUpperCase()+':\\'+(mount[2]||'').replaceAll('/','\\'));
        } else return [];
    }
    return roots;
}

function activate(ctx) {
    const bar = vscode.window.createStatusBarItem('codexAccountant.summary', vscode.StatusBarAlignment.Right, 32);
    bar.name = 'Codex 用量监控';
    bar.command = id+'open';
    const subscriptions = ctx.subscriptions;
    const file = name=>path.join(ctx.extensionPath,name);
    let index = ctx.globalState.get('index') || null;
    let project = ctx.workspaceState.get('project',false);
    let child, timer, deadline, panel, state = {loading:true}, busy=false, disposed=false;
    let reads=0, rendered=0;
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
            const scope=state.workspace?'工作区':wsl()?'WSL 窗口 · Windows 本机':'本机';
            const limits=state.windows.filter(w=>w.fresh);
            const quota=limits.map(w=>label(w.minutes)+' '+Number(w.remaining.toFixed(1))+'%').join(' · ');
            const cost=usd(d.usd);
            const text=mode==='quota'?(quota || '额度待更新'):mode==='cost'?cost:
                [compact(d.tokens)+' tok',cost,quota].filter(Boolean).join(' · ');
            bar.text='$(pulse) Codex '+text;
            bar.tooltip=[scope+'今日  ·  '+d.tokens.toLocaleString('en-US')+' Token  ·  '+cost,
                '请求 '+d.count+' 次，已计价 '+d.priced+' 次',
                ...limits.map(w=>label(w.minutes)+' 剩余 '+w.remaining.toFixed(1)+'%  ·  API 约 '+usd(w.left)),
                '点击查看用量面板'].join('\n');
        }
        if(wsl())bar.text=bar.text.replace('Codex ', 'Codex · Win ');
        if(mode==='hidden')bar.hide();else bar.show();
        if(panel)panel.webview.postMessage({...state,wsl:wsl(),restricted:restricted(),revision:reads});
    }
    function stop() {
        clearTimeout(deadline);
        busy=false;
        const old=child;
        child=undefined;
        if(old)old.kill();
    }
    function fail(message) {
        stop();
        state={error:message};
        draw();
    }
    function refresh() {
        if(disposed || busy)return;
        if(process.platform!=='win32')return fail('此版本仅支持 Windows x64 本地扩展宿主。');
        const sourceIndex=restricted()?null:index;
        const local=sourceIndex && project ? folders() : [];
        if(sourceIndex && project && !local.length)return fail('当前工作区无法映射到 Windows 目录，请在统计范围选择本机全部。');
        if(!child){
            const proc=child=spawn(file('CodexMeter.exe'),[],{cwd:ctx.extensionPath,windowsHide:true,
                shell:false,stdio:['pipe','pipe','ignore']});
            const lost=()=>{if(child===proc)fail('计量程序未能运行。请检查安装包并重试。');};
            proc.on('error',lost);
            proc.on('exit',lost);
            proc.stdin.on('error',lost);
            const lines=createInterface({input:proc.stdout});
            lines.on('line',line=>{
                if(child!==proc || !busy)return;
                clearTimeout(deadline);
                busy=false;
                try {
                    const result=JSON.parse(line);
                    if(result.error)return fail('无法读取计量文件。请检查数据目录、读取权限，或稍后重试。');
                    reads++;
                    state=result;
                    draw();
                } catch { fail('计量程序返回的数据格式异常，请重新加载扩展。'); }
            });
        }
        busy=true;
        deadline=setTimeout(()=>fail('读取超时，请重试或切换数据来源。'),90000);
        child.stdin.write(JSON.stringify({index:sourceIndex,folders:local})+'\n');
    }
    function configure() {
        clearInterval(timer);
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
        if(restricted())return vscode.window.showInformationMessage('受限窗口只读 Windows 桌面账本。');
        const pick=await vscode.window.showQuickPick([
            {label:'桌面账本',description:'只读 Codex 用量监控的本机账本与额度快照',direct:false},
            {label:'直接读取 Codex 计量',description:'选择包含 state_5.sqlite 和 sessions 的本机目录',direct:true}
        ],{title:'选择数据来源 · 不合并两个来源'});
        if(!pick)return;
        let dir=null;
        if(pick.direct){
            const choices=await vscode.window.showOpenDialog({title:'选择 Codex 数据目录（如 .codex）',canSelectFiles:false,
                canSelectFolders:true,canSelectMany:false,openLabel:'读取其中的本机计量记录'});
            if(!choices)return;
            const folder=choices[0];
            if(folder.scheme!=='file'|| !/^[a-z]:\\/i.test(folder.fsPath) ||
                !fs.existsSync(path.join(folder.fsPath,'state_5.sqlite')) || !fs.existsSync(path.join(folder.fsPath,'sessions')))
                return vscode.window.showWarningMessage('请选择含 state_5.sqlite 和 sessions 的本地 Codex 数据目录。');
            dir=folder.fsPath;
        }
        index=dir;
        await ctx.globalState.update('index',index || undefined);
        reset();
    }
    async function scope() {
        if(restricted())return vscode.window.showInformationMessage('受限窗口仅显示 Windows 本机合计。');
        if(!index)return vscode.window.showInformationMessage('桌面账本显示本机合计。选择直接读取 Codex 计量后可按工作区筛选。','选择来源')
            .then(action=>action && source());
        const opts=[{label:'本机全部',filter:false}];
        if(folders().length)opts.push({label:'当前工作区',description:'按本机根目录精确匹配，额度保持全局',filter:true});
        const pick=await vscode.window.showQuickPick(opts,{title:'统计范围'});
        if(!pick)return;
        project=pick.filter;
        await ctx.workspaceState.update('project',project);
        reset();
    }
    function open() {
        if(panel){panel.reveal();refresh();return;}
        panel=vscode.window.createWebviewPanel('codexAccountant.dashboard','Codex 用量监控',vscode.ViewColumn.Active,
            {enableScripts:true,localResourceRoots:[]});
        const view=panel.webview;
        const listener=view.onDidReceiveMessage(msg=>{
            if(msg==='ready')draw();
            else if(msg?.rendered===reads && state.available)rendered=reads;
            else if(msg==='refresh')refresh();
            else if(msg==='source')source();
            else if(msg==='scope')scope();
        });
        panel.onDidDispose(()=>{listener.dispose();panel=undefined;rendered=0;});
        view.html=fs.readFileSync(file('panel.html'),'utf8').replaceAll('__NONCE__',randomBytes(16).toString('hex'));
        refresh();
    }
    for(const [key,fn] of Object.entries({open,refresh,source,scope}))
        subscriptions.push(vscode.commands.registerCommand(id+key,fn));
    subscriptions.push(bar,vscode.workspace.onDidChangeConfiguration(e=>{
        if(e.affectsConfiguration('codexAccountant'))configure();
    }),vscode.workspace.onDidChangeWorkspaceFolders(reset),vscode.workspace.onDidGrantWorkspaceTrust(reset),
    vscode.window.onDidChangeWindowState(e=>{if(e.focused)refresh();}),
    {dispose(){disposed=true;clearInterval(timer);stop();if(panel)panel.dispose();}});
    configure();
    refresh();
    // Integration checks can observe readiness, never paths, costs, or usage data.
    return Object.freeze({health:()=>({reads,rendered,available:!!state.available,
        statusReady:!!state.available && config().get('statusBar','summary')!=='hidden',
        restricted:restricted(),wsl:wsl(),desktop:state.source==='desktop'})});
}
module.exports={activate};
