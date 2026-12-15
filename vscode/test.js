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
    days:Array.from({length:7},()=>({tokens:1,day:'12-12'})),windows:[{minutes:300,remaining:60,fresh:true,capacity:10,left:6,priced:1,missing:1},
        {minutes:10080,remaining:33,fresh:false,capacity:999,left:333}]};
listener({data});
assert.equal(controls.summary.children.length,4);
assert.equal(controls.bars.children.length,7);
assert.equal(controls.limits.children.length,2);
assert.ok(JSON.stringify(controls.limits).includes('$6.00'));
assert.ok(!JSON.stringify(controls.limits).includes('$333'));
tabs[1].onclick();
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
    const storage={get:()=>undefined};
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

mode='summary';
mock.env.remoteName='wsl';
const index='D:\\Example';
for(const trusted of [true,false]){
    mock.workspace.isTrusted=trusted;
    mock.workspace.workspaceFolders=[{uri:{scheme:'vscode-remote',path:'/mnt/d/tmp/project A'}}];
    const child=Object.assign(new EventEmitter(),{stdin:new PassThrough(),stdout:new PassThrough(),kill(){}});
    context.require=k=>k==='vscode'?mock:k==='node:child_process'?{spawn:()=>child}:require(k);
    const isolated={...context,module:{exports:{}}};
    vm.runInNewContext(fs.readFileSync(path.join(__dirname,'extension.js'),'utf8'),isolated);
    const rules=[];
    try{
        const api=isolated.module.exports.activate({extensionPath:__dirname,subscriptions:rules,
            globalState:{get:()=>index},workspaceState:{get:()=>true}});
        assert.deepEqual(JSON.parse(child.stdin.read().toString()),trusted?
            {index,folders:['D:\\tmp\\project A']}:{index:null,folders:[]});
        child.stdout.write(JSON.stringify(data)+'\n');
        assert.ok(api.health().wsl && api.health().restricted===!trusted && bar.text.includes('Win'));
        mock.workspace.workspaceFolders=[{uri:{scheme:'vscode-remote',path:'/home/test'}}];
        commands.get('codexAccountant.refresh')();
        if(trusted)assert.ok(bar.text.includes('warning'));
        else assert.deepEqual(JSON.parse(child.stdin.read().toString()),{index:null,folders:[]});
    }finally{for(const sub of rules)sub?.dispose?.();}
}
console.log('PASS WSL: Windows UI host, mount mapping, no false Linux match, restricted ledger only');
