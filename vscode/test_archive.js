'use strict';
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const {spawn}=require('node:child_process');
const {createInterface}=require('node:readline');
const {zstdCompressSync,constants}=require('node:zlib');
const archive=require('./archive');

async function main(){
    if(!archive.available){
        console.log('SKIP native Zstandard unavailable. Daily fallback tested separately.');
        return;
    }
    const {DatabaseSync}=require('node:sqlite');
    const base=path.resolve('qa-vscode/fixtures');
    fs.mkdirSync(base,{recursive:true});
    const root=fs.mkdtempSync(path.join(base,'archive-'));
    const folder=path.join(root,'archived_sessions','2026','12');
    fs.mkdirSync(folder,{recursive:true});
    const thread='aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa';
    const project='D:\\demo';
    const db=new DatabaseSync(path.join(root,'state_5.sqlite'));
    db.exec('CREATE TABLE threads(id TEXT,tokens_used INTEGER,created_at INTEGER,updated_at INTEGER,archived INTEGER,cwd TEXT,model TEXT,source TEXT)');
    const now=Date.now(),day=86400000,midnight=Math.floor((now+28800000)/day)*day-28800000;
    db.prepare('INSERT INTO threads VALUES(?,?,?,?,?,?,?,?)').run(thread,1,0,Math.floor(now/1000),1,project,'gpt-6-sol','vscode');
    db.close();
    const file=path.join(folder,'rollout-2026-12-15T00-00-01-'+thread+'.jsonl');
    const event=(type,payload,at=midnight-day)=>JSON.stringify({timestamp:new Date(at).toISOString(),type,payload});
    const row=n=>event('token_usage_record',{thread_id:thread,response_id:'response-'+n,model:'gpt-6-sol',
        usage:{input_tokens:12000,cached_input_tokens:4000,output_tokens:1000}},midnight-n*day);
    const raw=[event('session_meta',{id:thread,originator:'VS Code',creator_account_id:'demo',creator_user_id:'user',instructions:'SECRET'}),
        event('turn_context',{model:'gpt-6-sol',instructions:'SECRET'}),event('response_item',{text:'SECRET'}),
        event('event_msg',{type:'task_complete',last_agent_message:'SECRET'}),event('compacted',{message:'SECRET'}),
        ...[30,29,7,7,6,1].map(row),''].join('\n');
    const pack=text=>zstdCompressSync(text,{params:{[constants.ZSTD_c_checksumFlag]:1}});
    const compressed=pack(raw);
    fs.writeFileSync(file+'.zst',compressed);
    const clean=await archive.readArchive(root,file+'.zst');
    assert.ok(!clean.includes('SECRET') && clean.includes('task_complete') && clean.includes('compacted'));
    const foreign=await archive.readArchive(root,file+'.zst',{accountId:'different',userId:'user',plan:'plus',threads:new Set()});
    assert.ok(!foreign.includes('token_usage_record') && foreign.includes('session_meta'));
    const shared=await archive.readArchive(root,file+'.zst',{aggregate:true,accountId:'other'});
    assert.ok(shared.includes('token_usage_record') && !shared.includes('SECRET'));
    await assert.rejects(archive.readArchive(folder,file+'.zst'));
    await assert.rejects(archive.readArchive(path.dirname(root),file+'.zst'));
    const meter=spawn(path.resolve(process.argv[2]),[],{windowsHide:true,stdio:['pipe','pipe','ignore']});
    const lines=createInterface({input:meter.stdout})[Symbol.asyncIterator]();
    let decoded=0;
    async function read(changes={}){
        meter.stdin.write(JSON.stringify({index:root,archives:true,folders:[],accountId:'demo',userId:'user',plan:'plus',...changes})+'\n');
        for(;;){
            const value=JSON.parse((await lines.next()).value);
            if(!value.archive){
                assert.ok(!value.error && !JSON.stringify(value).includes('SECRET'));
                return value;
            }
            decoded++;
            assert.equal(value.archive,file+'.zst');
            const result=await archive.readArchive(root,value.archive).catch(()=>null);
            meter.stdin.write((result?result.toString('base64'):'!')+'\n');
        }
    }
    try{
        const first=await read();
        assert.deepEqual(first.periods.map(v=>v.count),[0,2,4]);
        assert.deepEqual(first.periods.map(v=>v.usd),[null,.0536,.1072]);
        assert.equal(first.gaps,0);
        assert.equal(first.days.length,30);
        for(const [i,n] of [1,7,30].entries())
            assert.equal(first.days.slice(-n).reduce((a,d)=>a+d.tokens,0),first.periods[i].tokens);
        assert.deepEqual((await read({folders:[project]})).periods,first.periods);
        assert.equal((await read({folders:['D:\\other']})).periods[2].count,0);
        assert.equal(decoded,1);
        assert.equal((await read({userId:'other'})).periods[2].count,0);
        for(const login of [{userId:'other'},{accountId:undefined,userId:undefined,plan:undefined},{}]){
            const report=await read({aggregate:true,...login});
            assert.ok(report.aggregate && report.source==='vscode' && !report.apiPeriods);
            assert.deepEqual(report.periods,first.periods);
            assert.deepEqual(report.daily,first.daily);
        }
        assert.equal((await read({archives:false})).gaps,1);
        for(const broken of [compressed.subarray(0,-1),Buffer.concat([compressed,compressed]),pack(raw.slice(0,-1))]){
            fs.writeFileSync(file+'.zst',broken);
            const bad=await read();
            assert.ok(bad.gaps && !bad.periods[2].count);
        }
        fs.writeFileSync(file+'.zst',compressed);
        assert.deepEqual((await read()).periods,first.periods);
        fs.writeFileSync(file,raw);
        assert.deepEqual((await read()).periods,first.periods);
        console.log('PASS archived metering: 7/8 and 30/31 days, duplicate, owner, workspace, cache, damaged frames and plain-file priority');
    }finally{meter.stdin.end();}
}
main().catch(error=>{console.error(error);process.exitCode=1;});
