'use strict';
const assert=require('node:assert/strict');
const {EventEmitter}=require('node:events');
const {PassThrough}=require('node:stream');
const path=require('node:path');
const {read}=require('./windows');
const {turnReference,turnReader}=require('./windows');
const {createHash}=require('node:crypto');
const hash=s=>createHash('sha256').update(s).digest('hex');
const thread='11111111-1111-4111-8111-111111111111',turn='22222222-2222-4222-8222-222222222222';
const completion='2026-12-26 01:22:33.456 [info] Reasoning summary item completed itemId=test summary=private text summaryPartCount=1 threadId='+thread+' turnId='+turn;
assert.equal(turnReference(completion),hash(thread)+hash(thread+'\n'+turn));
assert.notEqual(turnReference(completion.replace(thread,turn)),turnReference(completion));
for(const line of [completion+' extra',completion.slice(0,-1),completion.replace('Reasoning','Other'),
    completion.replace('turnId','other'),completion.replace(thread,'missing'),completion.replace(' [info]',' [error]')])
    assert.equal(turnReference(line),undefined);
const host={env:{},extensions:{getExtension:id=>id==='openai.chatgpt' &&
    {extensionPath:'C:\\Extension',extensionUri:{scheme:'file'}}},workspace:{getConfiguration:()=>({get(){}})}};
const owner={account:{type:'chatgpt',planType:'plus',email:'private@example.org'},
    workspaceRouting:{chatgptAccountId:'private-account'},userId:'private-user'};
const primary={windowDurationMins:300,resetsAt:Math.floor(Date.now()/1000)+600,usedPercent:20};
const quota={accountId:'private-account',rateLimits:{limitId:'codex',primary}};

const customPath='D:/Codex Client/bin/codex.exe';
function customHost(value=customPath,source={globalValue:value},isTrusted=true){
    return {...host,workspace:{isTrusted,getConfiguration:()=>({
        get:key=>key==='cliExecutable'?value:undefined,inspect:()=>source
    })}};
}
async function query(answers,previous,mode='local',interval=120,custom=false){
    let changed=false;
    function start(file,args,opts){
        assert.equal(file,custom?'D:\\Codex Client\\bin\\codex.exe':path.join('C:\\Extension','bin','windows-x86_64','codex.exe'));
        assert.equal(opts.cwd,path.win32.dirname(file));
        assert.deepEqual(args,['app-server','--stdio']);
        assert.equal(opts.shell,false);
        const proc=Object.assign(new EventEmitter(),{stdin:new PassThrough(),stdout:new PassThrough(),exitCode:0});
        proc.stdin.on('data',raw=>{
            const {method,id,params}=JSON.parse(raw);
            if(method==='initialized')return;
            let result;
            if(method==='initialize'){
                assert.ok(params.capabilities.experimentalApi);
                result={codexHome:'\\\\?\\D:\\Mock'};
            }else{
                const [expected,value]=answers.shift();
                assert.equal(method,expected);
                if(method==='account/read')assert.equal(params.refreshToken,false);
                result=value;
            }
            proc.stdout.write(JSON.stringify({id,result})+'\n');
        });
        return proc;
    }
    const result=await read(custom?customHost():host,require('./package.json').version,
        new AbortController().signal,mode,interval,previous,()=>{changed=true;},start);
    assert.equal(answers.length,0);
    return {...result,changed};
}
const who=value=>['account/read',value], limits=value=>['account/rateLimits/read',value];
async function main(){
    assert.deepEqual(await turnReader()({scheme:'vscode-remote'}),[]);
    assert.deepEqual(await turnReader()({scheme:'file',fsPath:path.resolve('not-a-log-root')}),[]);
    const first=await query([who(owner),limits(quota),who(owner)]);
    assert.ok(first.changed && first.display==='pr***@example.org · 账户尾号 ccount · PLUS');
    assert.equal(first.index,'D:\\Mock');
    assert.equal(first.quota.primary.usedPercent,20);
    const week={...primary,windowDurationMins:10080};
    const one=await query([who(owner),limits({...quota,rateLimits:{primary:week,secondary:null}}),who(owner)]);
    assert.equal(one.quota.primary.windowDurationMins,10080);
    assert.equal(one.quota.secondary,undefined);
    const cached=await query([who(owner)],first);
    assert.ok(!cached.changed && cached.quota===first.quota);
    for(const bad of [null,{...quota,accountId:'other'},{...quota,userId:'other'},
        {...quota,rateLimits:{limitId:'other',primary}},{...quota,rateLimits:{primary,planType:'pro'}},
        {...quota,rateLimits:{primary,secondary:primary}},
        {...quota,rateLimits:{primary:week,secondary:{...primary,usedPercent:101}}},
        {...quota,rateLimits:{primary:{},secondary:week}},
        {...quota,rateLimits:{primary:{...primary,resetsAt:primary.resetsAt+18000}}}]){
        const failed=await query([who(owner),limits(bad),who(owner)],first,'manual',0);
        assert.ok(failed.failed && failed.quota===first.quota);
    }
    const next={...owner,userId:'another'};
    const manual=await query([who(next)],first,'local',0);
    assert.ok(manual.changed && !manual.quota);
    async function usageOnly(answers,prev=first,custom=false){
        const local=await query(answers,prev,'manual',0,custom);
        assert.equal(local.index,first.index);
        assert.ok(local.changed && !local.accountId && !local.userId && !local.quota && !local.display);
    }
    await usageOnly([who(owner),limits(quota),who(next)]);
    const changedPlan={...owner,account:{...owner.account,planType:'pro'}};
    const updated=await query([who(changedPlan)],first,'local',0);
    assert.ok(updated.changed && !updated.quota && updated.plan==='pro');
    await usageOnly([who(owner),limits(quota),who(changedPlan)]);
    await usageOnly([who({account:null})]);
    await usageOnly([who({account:{type:'apiKey'}})]);
    await usageOnly([who({...owner,userId:null})]);
    await usageOnly([who(null)]);
    await assert.rejects(read({extensions:{getExtension(){}}}),/安装/);
    const selected=await query([who(owner)],first,'local',0,true);
    assert.ok(selected.custom && selected.changed && !selected.quota);
    const current=await query([who(owner),limits(quota),who(owner)],selected,'manual',0,true);
    assert.ok(!current.changed && current.quota.primary.usedPercent===20);
    await usageOnly([who(owner),limits(quota),who(next)],current,true);
    const attempt=(v,start)=>read(v,'test',new AbortController().signal,'local',0,null,()=>{},start);
    let launches=0;
    const denied=()=>{launches++;throw new Error('unexpected launch');};
    for(const cli of ['codex.exe','./codex.exe','\\\\server\\codex.exe','D:/codex.cmd',
        'D:/codex.exe --other','D:/codex.exe:other.exe','"D:/codex.exe"'])
        await assert.rejects(attempt(customHost(cli),denied),/完整路径/);
    for(const v of [customHost(customPath,{workspaceValue:customPath}),
        customHost(customPath,{globalValue:customPath,workspaceFolderValue:customPath}),
        customHost(customPath,undefined,false)])
        await assert.rejects(attempt(v,denied),/用户设置/);
    assert.equal(launches,0);
    await assert.rejects(attempt(customHost(),denied),/无法启动自定义 Codex/);
    assert.equal(launches,1);
    console.log('PASS custom Codex path, trusted user setting, errors, identity checks and cache separation');
    console.log('PASS Windows account RPC, quota ownership, logout, account switches, redaction and manual polling');
}
main().catch(e=>{console.error(e);process.exitCode=1;});
