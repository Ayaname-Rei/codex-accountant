'use strict';
const assert=require('node:assert/strict');
const fs=require('node:fs');
const vm=require('node:vm');
const path=require('node:path');
const html=fs.readFileSync(path.join(__dirname,'panel.html'),'utf8');
assert.ok(html.includes("default-src 'none'"));
assert.ok(!html.includes('innerHTML'));
const script=html.match(/<script[^>]*>([\s\S]+?)<\/script>/)[1];
class Element {
    constructor(){this.children=[];}
    setAttribute(k,v){this[k]=v;}
    append(...kids){this.children.push(...kids);}
    replaceChildren(...kids){this.children=kids;}
}
const controls=Object.fromEntries([...html.matchAll(/id="(\w+)"/g)].map(m=>[m[1],new Element()]));
const tabs=[new Element(),new Element(),new Element()];
let listener,request;
const host={
    acquireVsCodeApi:()=>({getState(){},setState(){},postMessage(msg){request=msg;}}),
    document:{getElementById:k=>controls[k],querySelectorAll:()=>tabs,querySelector:()=>new Element(),
        createElement:()=>new Element(),createElementNS:()=>new Element()},
    window:{addEventListener:(ev,fn)=>{listener=fn;}}
};
vm.runInNewContext(script,host);
assert.equal(request,'ready');
const today={tokens:2300,input:2000,cached:1600,output:300,priced:1,count:2,usd:.03,
    calls:[{model:'<img>',speed:null,first:null}],models:[{name:'test',tokens:2300,count:2,usd:.03}]};
const data={source:'desktop',periods:[today,{...today,count:12},today],available:true,at:Date.now(),
    days:Array.from({length:30},(_,i)=>({tokens:({0:7,22:5,23:3,29:2})[i]||0,day:'12-'+String(i+1).padStart(2,'0')})),windows:[{minutes:300,remaining:60,at:Date.now(),reset:Date.now()+3600000,fresh:true,capacity:10,left:6,spent:4,priced:1,missing:1},
        {minutes:10080,remaining:33,fresh:false,capacity:999,left:333}]};
listener({data});
assert.equal(controls.summary.children.length,4);
assert.equal(controls.bars.children.length,1);
assert.equal(controls.limits.children.length,2);
assert.ok(JSON.stringify(controls.limits).includes('$6.00'));
assert.ok(!JSON.stringify(controls.limits).includes('$333'));
function checkChart(tab,bars,total,start){
    tab.onclick();
    assert.equal(controls.bars.children.length,bars);
    assert.equal(controls.total.textContent,'合计 '+total);
    assert.ok(controls.chartTitle.textContent.includes(start));
    assert.ok(JSON.stringify(controls.limits).includes('$6.00'));
}
for(const i of [2,1,0,1,2,1])
    checkChart(tabs[i],[1,7,30][i],[2,5,17][i],['12-30','12-24','12-01'][i]);
tabs[2].onclick();
assert.match(controls.rangeNote.textContent,/较早 23 天/);
listener({data:{...data,periods:[today,today,{...today,usd:.030001}]}});
assert.match(controls.rangeNote.textContent,/显示精度/);
listener({data});
tabs[1].onclick();
assert.ok(controls.rangeNote.hidden && !controls.rangeNote.textContent);
assert.equal(controls.summary.children[2].children[1].textContent,'12');
controls.refresh.onclick();
assert.equal(request,'refresh');
listener({data:{error:'read error'}});
assert.equal(controls.message.textContent,'read error');
console.log('PASS VS Code panel: CSP, two quotas, stale suppression, charts, ranges, refresh and errors');

const {EventEmitter}=require('node:events');
const {PassThrough}=require('node:stream');
const proc=Object.assign(new EventEmitter(),{stdin:new PassThrough(),stdout:new PassThrough(),kill(){this.killed=true;}});
const bar={show(){this.visible=true;},hide(){this.visible=false;},dispose(){}};
const commands=new Map();
const subscriptions=[];
let draw,mode='summary',configListener;
const mock={
    StatusBarAlignment:{Right:2},ViewColumn:{Active:1},env:{remoteName:undefined},
    commands:{registerCommand(k,fn){commands.set(k,fn);}},
    window:{createStatusBarItem:()=>bar,onDidChangeWindowState(){},
        createWebviewPanel(){return {webview:{postMessage(value){draw=value;},onDidReceiveMessage(){return {dispose(){}};}},
            onDidDispose(){},dispose(){}};}},
    workspace:{isTrusted:true,onDidGrantWorkspaceTrust(){},getConfiguration:()=>({get:(k,def)=>k==='statusBar'?mode:def}),
        onDidChangeConfiguration:fn=>{configListener=fn;},onDidChangeWorkspaceFolders(){}}
};
const context={require:k=>k==='vscode'?mock:k==='node:child_process'?{spawn:()=>proc}:require(k),
    process:{platform:'win32'},module:{exports:{}},setInterval,clearInterval,setTimeout,clearTimeout};
vm.runInNewContext(fs.readFileSync(path.join(__dirname,'extension.js'),'utf8'),context);
try {
    const storage={get:key=>key==='windowsSource'?'desktop':undefined};
    context.module.exports.activate({extensionPath:__dirname,subscriptions,globalState:storage,workspaceState:storage});
    assert.equal(commands.size,4);
    assert.deepEqual(JSON.parse(proc.stdin.read().toString()),{index:null,folders:[]});
    proc.stdout.write(JSON.stringify(data)+'\n');
    assert.ok(bar.visible && bar.text.includes('5h 60%') && !bar.text.includes('33%'));
    commands.get('codexAccountant.open')();
    proc.stdout.write(JSON.stringify(data)+'\n');
    assert.equal(draw.periods[0].tokens,2300);
    mode='hidden';configListener({affectsConfiguration:()=>true});
    assert.equal(bar.visible,false);
} finally {
    for(const sub of subscriptions)sub?.dispose?.();
}
assert.ok(proc.killed);
console.log('PASS VS Code status bar, local transport, panel data, settings and cleanup');

mode='quota';
const editor={...data,source:'vscode',account:'te***@example.org · 账户尾号 123456 · PLUS',quotaSeconds:120};
listener({data:editor});
tabs[0].onclick();
const todayApi={usd:1.28,inferred:2,inferredUsd:1.25,at:data.at};
const apiPeriods=[todayApi,{...todayApi,usd:4.28,carried:4,carriedUsd:3,cached:true},
    {...todayApi,usd:7.28,inferred:8,inferredUsd:4.25,carried:4,carriedUsd:3}];
const amount=()=>controls.summary.children[1].children[1].textContent;
for(let i=0;i<2;i++){
    listener({data:{...editor,apiPeriods}});
    assert.equal(amount(),'$1.28');
    assert.match(controls.summary.children[1].children[2].textContent,/续聊推断 2 次 · \$1\.25/);
    assert.ok(!controls.apiNote.hidden && controls.apiNote.textContent.includes('明细已计价 1/2'));
    assert.ok(!controls.apiNote.textContent.includes('历史汇总'));
    assert.equal(today.usd,.03);
}
for(const i of [1,2,1]){
    tabs[i].onclick();
    assert.equal(amount(),i===1?'$4.28':'$7.28');
    assert.ok(controls.rangeNote.hidden);
    assert.ok(!controls.apiNote.hidden && controls.apiNote.textContent.includes('历史汇总 4 次 · $3.00'));
    assert.equal(controls.apiNote.textContent.includes('上次记录'),i===1);
    assert.equal(controls.summary.children[1].children[2].textContent.includes('8 次'),i===2);
}
tabs[0].onclick();
listener({data:{...editor,periods:[{...today,priced:0,count:0,usd:null},today,today],apiPeriods:[{...todayApi,cached:true,usd:1.25}]}});
assert.equal(amount(),'$1.25');
assert.ok(controls.apiNote.textContent.includes('上次记录') && !controls.message.textContent);
tabs[1].onclick();
listener({data:{...editor,apiPeriods:[null,{...apiPeriods[1],inferred:0,inferredUsd:0,usd:3.03}]}});
assert.equal(amount(),'$3.03');
assert.match(controls.summary.children[1].children[2].textContent,/含已核对的历史汇总/);
assert.match(controls.apiNote.textContent,/历史汇总 4 次/);
tabs[0].onclick();
for(const source of ['wsl','desktop','direct']){
    listener({data:{...editor,source,apiPeriods}});
    assert.equal(amount(),'$0.0300');
    assert.ok(controls.apiNote.hidden);
}
listener({data:{...editor,periods:[{...today,usd:0},{...today,usd:null},today],apiPeriods:[null,null,null]}});
assert.equal(amount(),'$0.0000');
tabs[1].onclick();
assert.equal(amount(),'—');
tabs[0].onclick();
listener({data:editor});
assert.equal(amount(),'$0.0300');
const recalled={...today,usd:10.03,priced:3,count:5,tokens:2500,history:{days:1,tokens:200,count:3,priced:2,usd:10}};
listener({data:{...editor,periods:[today,today,recalled],apiPeriods:[null,null,{...todayApi,usd:11.28}]}});
tabs[2].onclick();
assert.equal(amount(),'$11.28');
assert.equal(controls.summary.children[2].children[1].textContent,'5');
assert.match(controls.ledgerNote.textContent,/补入 1 天.*3 次请求.*200 Token.*\$10.00/);
assert.ok(!controls.ledgerNote.hidden);
tabs[1].onclick();
assert.ok(controls.ledgerNote.hidden && !controls.ledgerNote.textContent);
assert.equal(amount(),'$0.0300');
console.log('PASS API panel: three calendar ranges, separate historical subtotal, zero vs missing, refresh and source isolation');
assert.ok(controls.meta.textContent.includes('VS Code · te***@example.org'));
assert.ok(controls.range.textContent.includes('VS Code'));
const withReviews={...editor,periods:[today,{...today,reviews:1},today]};
for(const data of [withReviews,{...withReviews,apiPeriods}]){
    listener({data});
    assert.ok(!controls.apiNote.hidden);
    assert.match(controls.apiNote.textContent,/1 次自动审核缺少内置单价/);
    assert.equal(amount(),data.apiPeriods?'$4.28':'$0.0300');
    tabs[2].onclick();
    assert.ok(!controls.apiNote.textContent.includes('自动审核'));
    tabs[1].onclick();
}
listener({data:{...editor,windows:[{...editor.windows[0],inferred:2,inferredUsd:1.25}]}});
assert.ok(JSON.stringify(controls.limits).includes('2 次续聊推断，约 $1.25'));
assert.ok(controls.notes.textContent.includes('两个在线重置时间'));
for(const wsl of [true,false]){
    listener({data:{...editor,wsl,aggregate:true,windows:[{...editor.windows[0],minutes:10080,
        weeklyOnly:true,inferred:2,inferredUsd:1.25,unverified:2,pending:1}]}});
    const text=JSON.stringify(controls.limits);
    assert.ok(text.includes('只返回周额度') && text.includes('1 次响应未通过') && text.includes('1 次用量快照晚于'));
}
listener({data:{...editor,windows:[{...editor.windows[0],minutes:10080,inferred:10,inferredUsd:4,drift:2,driftUsd:.75,unverified:4,pending:1},
    {...editor.windows[0],capacity:null,incomplete:true}]}});
for(const text of ['其中 2 次重置时间偏差 1 秒','约 $0.75','3 次响应未通过','1 次用量快照晚于额度采样','暂停用本期金额推算总额'])
    assert.ok(JSON.stringify(controls.limits).includes(text));
listener({data:{...editor,windows:[{...editor.windows[0],minutes:10080,restored:3,restoredUsd:1.25}]}});
assert.ok(JSON.stringify(controls.limits).includes('补回 3 次已核对费用，约 $1.25'));
listener({data:{...editor,windows:[{...editor.windows[0],reviews:1,unverified:2},
    {...editor.windows[0],minutes:10080,inferred:4,inferredUsd:2.5,carried:3,carriedUsd:2}]}});
for(const text of ['1 次自动审核没有可用单价','2 次响应未通过用量或周期核对','其中 3 次来自本周已核对的 5 小时汇总，约 $2.00'])
    assert.ok(JSON.stringify(controls.limits).includes(text));
listener({data:{...editor,periods:[today,{...today,recovered:2},today]}});
assert.ok(controls.range.textContent.includes('跨端续聊 2 次'));
listener({data:{...editor,periods:[today,{...today,count:0},today]}});
assert.ok(controls.message.textContent.includes('跨端续聊'));
assert.ok(!controls.range.textContent.includes('跨端续聊'));
const sample={...data.windows[0],label:'历史估算',confidence:'低',spent:null,historyCount:2,historyAt:Date.now()};
const past={...data.windows[1],expired:true,label:'上次记录 · 历史估算',left:null};
listener({data:{...editor,windows:[sample,past],ledger:[{day:20000,tokens:900,count:2,priced:2,usd:8}]}});
assert.ok(JSON.stringify(controls.limits).includes('2 个历史周期'));
assert.ok(JSON.stringify(controls.limits).includes('本期已计价'));
assert.ok(JSON.stringify(controls.limits).includes('可信度低'));
assert.ok(JSON.stringify(controls.limits).includes('50.0%'));
assert.ok(!JSON.stringify(controls.limits).includes('$4.00'));
assert.ok(JSON.stringify(controls.limits).includes('周期已结束'));
assert.ok(JSON.stringify(controls.limits).includes('历史总额约 $999.00'));
assert.ok(!JSON.stringify(controls.limits).includes('33%'));
assert.ok(!controls.history.hidden && JSON.stringify(controls.ledger).includes('$8.00'));
assert.ok(controls.poll.textContent.includes('2 分钟'));
listener({data});
assert.ok(!controls.meta.textContent.includes('example.org'));
assert.ok(controls.history.hidden && !JSON.stringify(controls.ledger).includes('$8.00'));
assert.ok(!controls.notes.textContent?.includes('VS Code'));
mock.env.remoteName='wsl';
const linux={...data,source:'wsl',wsl:true,distro:'Demo',account:'test',quotaSeconds:120};
listener({data:{...linux,aggregate:true,windows:[{...linux.windows[0],inferred:2,inferredUsd:4}]}});
assert.match(JSON.stringify(controls.limits),/2 次续聊推断.*跨账户累计不会重复加算/);
for(const sample of [editor,linux]){
    listener({data:{...sample,aggregate:true,apiPeriods}});
    assert.equal(amount(),'$0.0300');
    assert.match(controls.meta.textContent,/全部账户累计/);
    assert.ok(!controls.meta.textContent.includes(sample.account));
    assert.ok(controls.quotaTitle.textContent.includes(sample.account));
    assert.match(controls.range.textContent,/全部账户/);
    listener({data:{...sample,aggregate:true,account:null,workspace:true,windows:[]}});
    assert.match(controls.range.textContent,/当前工作区.*全部账户/);
    assert.match(JSON.stringify(controls.limits),/本地用量仍会累计/);
    assert.ok(!controls.quotaTitle.textContent.includes(sample.account));
}
listener({data:linux});
assert.ok(controls.poll.textContent.includes('2 分钟'));
for(const amount of ['$10.00','$4.00','$6.00'])assert.ok(JSON.stringify(controls.limits).includes(amount));
const uri={scheme:'vscode-remote',authority:'wsl+Demo',path:'/home/demo/project A'};
for(const [trusted,authority,enabled] of [[true,'wsl+Demo',true],[false,'wsl+Demo',false],[true,'wsl+bad/name',false]]){
    mock.workspace.isTrusted=trusted;
    mock.workspace.workspaceFolders=[{uri:{...uri,authority}}];
    const child=Object.assign(new EventEmitter(),{stdin:new PassThrough(),stdout:new PassThrough(),kill(){this.killed=true;}});
    let launch;
    const reader={...fs,readFileSync:(name,encoding)=>fs.readFileSync(path.basename(name)==='prices.json'
        ?path.join(__dirname,'..','packaging','prices.json'):name,encoding)};
    const isolated={...context,module:{exports:{}},process:{platform:'win32',env:{SystemRoot:'C:\\Mock'}},
        require:k=>k==='vscode'?mock:k==='node:fs'?reader:k==='node:child_process'?
            {spawn:(...args)=>{launch=args;return child;}}:require(k)};
    vm.runInNewContext(fs.readFileSync(path.join(__dirname,'extension.js'),'utf8'),isolated);
    const rules=[];
    try{
        const api=isolated.module.exports.activate({extensionPath:__dirname,subscriptions:rules,
            globalState:{get:()=>{throw Error('unexpected Windows state access');}},workspaceState:{get:()=>true}});
        assert.ok(api.health().wsl && api.health().restricted===!trusted && bar.text.includes('WSL'));
        if(!enabled){
            commands.get('codexAccountant.refresh')();
            assert.ok(!launch && bar.text.includes('warning'));
            continue;
        }
        assert.equal(path.basename(launch[0]),'wsl.exe');
        assert.deepEqual(Array.from(launch[1].slice(0,4)),['--distribution','Demo','--exec','/usr/bin/python3']);
        assert.equal(launch[2].shell,false);
        const [code,prices,request]=child.stdin.read().toString().split('\n');
        assert.equal(code,fs.readFileSync(path.join(__dirname,'wsl_meter.py'),'base64'));
        assert.ok(JSON.parse(prices).models);
        assert.deepEqual(JSON.parse(request),{index:null,folders:[uri.path],history:true,quotaSeconds:120,forceQuota:false,scheduled:false});
        child.stdout.write(JSON.stringify({quotaScope:'invalid'})+'\n');
        assert.deepEqual(JSON.parse(child.stdin.read().toString()),[]);
        child.stdout.write(JSON.stringify({...linux,updating:true})+'\n');
        assert.ok(bar.tooltip.includes('正在查询'));
        child.stdout.write(JSON.stringify(linux)+'\n');
        assert.ok(api.health().available && bar.text.includes('≈$6.00'));
        commands.get('codexAccountant.refresh')();
        assert.equal(JSON.parse(child.stdin.read().toString()).forceQuota,true);
        child.stdout.write(JSON.stringify(editor)+'\n');
        assert.ok(child.killed && !api.health().available && !bar.tooltip.includes('example.org'));
    }finally{for(const sub of rules)sub?.dispose?.();}
}
console.log('PASS WSL: native paths, trusted distribution, bundled meter, quota refresh and restricted mode');
for(const [remoteName,uris] of [['wsl',[uri,{...uri,authority:'wsl+Other'}]],
    [undefined,[uri]],[undefined,[{scheme:'file',authority:'wsl.localhost'}]]]){
    mock.env.remoteName=remoteName;
    mock.workspace.workspaceFolders=uris.map(uri=>({uri}));
    const rules=[];
    try{
        const api=context.module.exports.activate({extensionPath:__dirname,subscriptions:rules,
            globalState:{get:(key,d)=>d},workspaceState:{get:()=>false}});
        assert.ok(!api.health().available && bar.tooltip.includes('WSL'));
    }finally{for(const sub of rules)sub?.dispose?.();}
}
console.log('PASS mixed WSL and Windows paths never fall back to another reader');

async function todayStatus(){
    mock.env.remoteName=undefined;
    mock.workspace.isTrusted=true;
    mock.workspace.workspaceFolders=[];
    const owner={accountId:'fake',userId:'fake',index:'D:\\mock',bin:'fake',plan:'example',display:'example'};
    const child=Object.assign(new EventEmitter(),{stdin:new PassThrough(),stdout:new PassThrough(),kill(){}});
    const reader={available:true,async readArchive(root,path,account){
        assert.equal(root,owner.index);
        assert.equal(account.userId,owner.userId);
        if(path==='bad')throw Error();
        return Buffer.from('meter records only');
    }};
    const ctx={...context,AbortController,module:{exports:{}},require:k=>k==='vscode'?mock:
        k==='node:child_process'?{spawn:()=>child}:k==='./archive'?reader:k==='./windows'?{read:async()=>owner,turnReader:()=>async()=>[]}:require(k)};
    vm.runInNewContext(fs.readFileSync(path.join(__dirname,'extension.js'),'utf8'),ctx);
    const rules=[],storage={get:(key,value)=>value,async update(){}};
    try{
        mode='summary';
        ctx.module.exports.activate({extensionPath:__dirname,extension:{packageJSON:{version:'test'}},
            subscriptions:rules,globalState:storage,workspaceState:storage});
        for(const [value,api] of [['summary',todayApi],['cost',todayApi],['quota',todayApi],['summary',null]]){
            mode=value;
            await new Promise(resolve=>setImmediate(resolve));
            const req=JSON.parse(child.stdin.read());
            assert.ok(req.archives && req.aggregate && req.index===owner.index);
            for(const archive of ['ok','bad']){
                child.stdout.write(JSON.stringify({archive})+'\n');
                await new Promise(resolve=>setImmediate(resolve));
                const reply=child.stdin.read().toString().trim();
                assert.equal(reply,archive==='bad'?'!':Buffer.from('meter records only').toString('base64'));
            }
            child.stdout.write(JSON.stringify({...editor,windows:[],apiPeriods:[api,...apiPeriods.slice(1)]})+'\n');
            if(value==='quota')assert.ok(!bar.text.includes('$1.28'));
            else assert.ok(bar.text.includes(api?'≈$1.28':'$0.03'));
            assert.equal(bar.tooltip.includes('含续聊推断 2 次，约 $1.25'),!!api);
            if(value==='cost')assert.equal(bar.text,'$(pulse) Codex ≈$1.28');
            if(api)commands.get('codexAccountant.refresh')();
        }
        console.log('PASS today API status bar: summary, cost, quota and fresh direct-only result');
    }finally{for(const sub of rules)sub?.dispose?.();}
}
todayStatus().catch(e=>{console.error(e);process.exitCode=1;});
