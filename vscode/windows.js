'use strict';
const path = require('node:path');
const {spawn} = require('node:child_process');
const {createInterface} = require('node:readline');
const fs = require('node:fs/promises');
const {createHash} = require('node:crypto');

// A resumed thread retains its original creator. Accept only the official local
// extension's structured completion suffix, never arbitrary mentions of IDs.
const uuid='[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}';
const completion=new RegExp(' summaryPartCount=\\d+ threadId=('+uuid+') turnId=('+uuid+')$');
const hash=s=>createHash('sha256').update(s).digest('hex');
function turnReference(line){
    if(!/^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} \[info\] Reasoning summary item completed itemId=\S+ summary=/.test(line))return;
    const match=completion.exec(line);
    if(match)return hash(match[1])+hash(match[1]+'\n'+match[2]);
}

// Limit discovery to the current VS Code instance's log root, including older
// windows. Keep only digests in memory. Missing/rotated logs must not block reads.
function turnReader(){
    const cache=new Map();
    async function children(dir,pattern){
        const entries=await fs.readdir(dir,{withFileTypes:true}).catch(()=>[]);
        return entries.filter(e=>e.isDirectory() && !e.isSymbolicLink() && pattern.test(e.name))
            .map(e=>path.join(dir,e.name)).sort().reverse();
    }
    return async logUri=>{
        if(logUri?.scheme!=='file')return [];
        const root=path.resolve(logUri.fsPath,'../../../..');
        if(path.basename(root)!=='logs')return [];
        const files=new Set(),refs=new Set();
        for(const session of (await children(root,/^\d{8}T\d{6}$/)).slice(0,32)){
            for(const win of await children(session,/^window\d+$/)){
                const host=path.join(win,'exthost'),ext=path.join(host,'openai.chatgpt');
                try{
                    if(!(await fs.lstat(host)).isDirectory() || !(await fs.lstat(ext)).isDirectory())continue;
                    const file=path.join(ext,'Codex.log');
                    const stat=await fs.lstat(file);
                    if(!stat.isFile() || Date.now()-stat.mtimeMs>30*86400000)continue;
                    files.add(file);
                    const stamp=stat.ino+':'+stat.size+':'+stat.mtimeMs;
                    if(cache.get(file)?.stamp!==stamp){
                        const turns=new Set();
                        const handle=await fs.open(file,'r');
                        try{
                            const start=Math.max(0,stat.size-16*1024*1024);
                            const lines=createInterface({input:handle.createReadStream({start,autoClose:false}),crlfDelay:Infinity});
                            for await(const line of lines){
                                const ref=turnReference(line);
                                if(ref)turns.add(ref);
                            }
                        }finally{await handle.close();}
                        cache.set(file,{stamp,turns});
                    }
                    for(const ref of cache.get(file).turns)refs.add(ref);
                }catch{/* Optional evidence. Account and native metering remain available. */}
            }
        }
        for(const file of cache.keys())if(!files.has(file))cache.delete(file);
        return [...refs];
    };
}

class AccountError extends Error {}

// Follow the OpenAI extension's application setting. Never run a command from a workspace.
function executable(vscode) {
    const ext=vscode.extensions.getExtension('openai.chatgpt');
    if(!ext || ext.extensionUri.scheme!=='file')
        throw new AccountError('请在 Windows 端安装并启用 OpenAI 的 Codex 扩展。');
    if(vscode.env.remoteName)
        throw new AccountError('此远程窗口无法确认 Windows VS Code 账户，请在本地或 Remote - WSL 窗口使用。');
    const settings=vscode.workspace.getConfiguration('chatgpt');
    if(settings.get('runCodexInWindowsSubsystemForLinux'))
        throw new AccountError('Codex 配置为在 WSL 中运行，请通过 Remote - WSL 打开文件夹。');
    const configured=settings.get('cliExecutable');
    if(configured==null || configured==='')
        return {bin:path.join(ext.extensionPath,'bin','windows-x86_64','codex.exe'),custom:false};
    const source=settings.inspect('cliExecutable');
    if(!vscode.workspace.isTrusted || source?.globalValue!==configured ||
        source.workspaceValue!==undefined || source.workspaceFolderValue!==undefined)
        throw new AccountError('仅支持受信任窗口中由用户设置的 chatgpt.cliExecutable，请检查 VS Code 用户设置。');
    if(typeof configured!=='string' || !/^[a-z]:[\\/][^<>:"|?*\x00-\x1f]+\.exe$/i.test(configured))
        throw new AccountError('请将 chatgpt.cliExecutable 设为本地 Codex .exe 文件的完整路径，不含引号或启动参数。');
    return {bin:path.win32.normalize(configured),custom:true};
}

function identity(reply) {
    const {account,userId,workspaceRouting}=reply;
    if(!account)throw new AccountError('请先在 VS Code 的 Codex 扩展中登录，然后点击刷新。');
    if(account.type!=='chatgpt')throw new AccountError('VS Code 当前未使用 ChatGPT 账户，无法核对个人用量和订阅额度。');
    const accountId=workspaceRouting?.chatgptAccountId ?? account.accountId;
    if(![accountId,userId].every(s=>typeof s==='string' && /^[a-zA-Z0-9_.:-]{1,256}$/.test(s)))
        throw new AccountError('无法核实 VS Code 的账户和用户标识。请更新 Codex 扩展并重新登录。');
    const email=/^([^@\s]+)@([^@\s]+)$/.exec(account.email || '');
    const display=[email && email[1].slice(0,2)+'***@'+email[2], '账户尾号 '+accountId.slice(-6),
        account.planType?.toUpperCase()].filter(Boolean).join(' · ');
    return {accountId,userId,display,plan:account.planType?.toLowerCase() || ''};
}

function snapshot(reply,owner) {
    if(reply.accountId!==owner.accountId || (reply.userId!=null && reply.userId!==owner.userId))return null;
    const bucket=reply.rateLimitsByLimitId?.codex ?? reply.rateLimits;
    if(!bucket || (bucket.limitId!=null && bucket.limitId!=='codex'))return null;
    if(owner.plan && bucket.planType && bucket.planType.toLowerCase()!==owner.plan)return null;
    const sample={at:Date.now()};
    for(const key of ['primary','secondary']){
        const w=bucket[key];
        if(w==null)continue;
        // Dropping an invalid short slot would make a partial read look weekly-only.
        if(![300,10080].includes(w.windowDurationMins) || !Number.isFinite(w.usedPercent)
            || w.usedPercent<0 || w.usedPercent>100)return null;
        const valid=Number.isSafeInteger(w.resetsAt) && w.resetsAt*1000>sample.at &&
            w.resetsAt*1000<=sample.at+w.windowDurationMins*60000;
        if(!valid && !(w.usedPercent===0 && (w.resetsAt==null || w.resetsAt===0)))return null;
        if(sample.primary?.windowDurationMins===w.windowDurationMins)return null;
        sample[key]={windowDurationMins:w.windowDurationMins,usedPercent:w.usedPercent,resetsAt:w.resetsAt||0};
    }
    return sample.primary || sample.secondary ? sample : null;
}

// A new local server for each read picks up account changes made in the IDE.
// Keep raw replies, the account key and the data root out of the webview and storage.
async function read(vscode,version,signal,mode,interval,previous,onIdentity,start=spawn) {
    const {bin,custom}=executable(vscode);
    const launchError=()=>new AccountError(custom?'无法启动自定义 Codex，请检查 chatgpt.cliExecutable 的文件路径和执行权限。':
        '无法启动内置 Codex，请检查 OpenAI 扩展是否安装完整。');
    let proc;
    try {
        proc=start(bin,['app-server','--stdio'],{cwd:path.win32.dirname(bin),shell:false,windowsHide:true,
            stdio:['pipe','pipe','ignore'],signal});
    } catch {throw launchError();}
    const lines=createInterface({input:proc.stdout});
    let sequence=0,pending,closed=false;
    function lost(){closed=true;pending?.reject(new Error('rpc'));}
    proc.on('error',()=>{closed=true;pending?.reject(launchError());});
    proc.stdin.on('error',lost);
    lines.on('close',lost);
    lines.on('line',line=>{
        if(!pending)return;
        let msg;
        try{msg=JSON.parse(line);}catch{return;}
        if(msg.method || msg.id!==sequence)return;
        if(msg.result)pending.resolve(msg.result);
        else pending.reject(new Error('rpc'));
    });
    function rpc(method,params) {
        if(closed)throw new Error('rpc');
        const timeout=setTimeout(()=>pending?.reject(new Error('rpc')),20000);
        return new Promise((resolve,reject)=>{
            pending={resolve,reject};
            proc.stdin.write(JSON.stringify({id:++sequence,method,params})+'\n');
        }).finally(()=>{clearTimeout(timeout);pending=null;});
    }
    try {
        const init=await rpc('initialize',{clientInfo:{name:'codex_accountant',title:'Codex Accountant',version},
            capabilities:{experimentalApi:true}});
        proc.stdin.write('{"method":"initialized","params":{}}\n');
        const index=init.codexHome?.replace(/^\\\\\?\\/,'');
        if(!index || !/^[a-z]:\\/i.test(index))throw new AccountError('无法识别 VS Code 的本地 Codex 数据目录。');
        // Once the local root is known, login only controls subscription cards.
        // Never reuse the previous account's snapshot if identity becomes unavailable.
        const getOwner=async()=>{
            try{return identity(await rpc('account/read',{refreshToken:false}));}
            catch(e){if(signal.aborted)throw e;return null;}
        };
        const localOnly={index,bin,custom,quota:null,failed:false};
        const owner=await getOwner();
        if(!owner){
            if(previous?.accountId || previous?.index!==index)onIdentity();
            return localOnly;
        }
        const same=other=>other && owner.accountId===other.accountId && owner.userId===other.userId && owner.plan===other.plan;
        const changed=!same(previous) || previous.index!==index || previous.bin!==bin;
        if(changed)onIdentity();
        let quota=changed?null:previous.quota, failed=changed?false:previous.failed;
        if(mode==='manual' || (interval && (changed || mode==='scheduled'))){
            let fresh;
            try{fresh=snapshot(await rpc('account/rateLimits/read',{excludeResetCreditDetails:true}),owner);}
            catch{fresh=null;}
            if(!same(await getOwner())){onIdentity();return localOnly;}
            failed=!fresh;
            if(fresh)quota=fresh;
        }
        return {...owner,index,bin,custom,quota,failed};
    } catch(e) {
        if(!custom || e instanceof AccountError || signal.aborted)throw e;
        throw new AccountError('自定义 Codex 未能返回账户信息，请确认该版本支持 app-server --stdio 和 account/read。');
    } finally {
        lines.close();
        proc.stdin.end();
        if(proc.exitCode==null){
            const kill=setTimeout(()=>proc.kill(),1000);
            proc.once('exit',()=>clearTimeout(kill));
        }
    }
}
module.exports={read,AccountError,turnReference,turnReader};
