'use strict';
const fs=require('node:fs/promises');
const path=require('node:path');
const zlib=require('node:zlib');
const {promisify}=require('node:util');
const {createHash}=require('node:crypto');
const decode=zlib.zstdDecompress && promisify(zlib.zstdDecompress);
const MiB=1024*1024;
const pattern=/^(?:sessions|archived_sessions)(?:[\\/]\d{2,4})*[\\/]rollout-[0-9T:-]+-[a-f0-9]{8}-[a-f0-9-]{27}(?:_[a-f0-9-]{36})?\.jsonl\.zst$/;

// Node's one-shot decoder may accept a truncated frame and silently return a
// prefix. Require one complete frame before trusting any of its meter rows.
function frameSize(bytes){
    if(bytes.readUInt32LE(0)!==0xfd2fb528)throw Error();
    const flags=bytes[4],single=flags&32;
    const width=[single?1:0,2,4,8][flags>>6];
    let pos=5+(single?0:1)+[0,1,2,4][flags&3];
    const size=!width?null:width===8?Number(bytes.readBigUInt64LE(pos)):
        bytes.readUIntLE(pos,width)+(width===2?256:0);
    pos+=width;
    for(;;){
        const block=bytes.readUIntLE(pos,3);
        pos+=3+((block&6)===2?1:block>>>3);
        if(block&1)break;
    }
    if(pos+(flags&4?4:0)!==bytes.length || size>128*MiB)throw Error();
    return size;
}

// Only the bundled meter can request an indexed file. No workspace program,
// temporary plaintext, network, or paths supplied by the webview.
async function readArchive(root,file,owner){
    if(!decode || !root || !path.isAbsolute(root) || !path.isAbsolute(file))throw Error();
    const relative=path.relative(root,file);
    if(!pattern.test(relative) || path.resolve(root,relative)!==file)throw Error();
    let dir=root;
    for(const part of relative.split(path.sep).slice(0,-1)){
        dir=path.join(dir,part);
        if(!(await fs.lstat(dir)).isDirectory())throw Error();
    }
    const stat=await fs.lstat(file);
    if(!stat.isFile() || !stat.size || stat.size>32*MiB)throw Error();
    const bytes=await fs.readFile(file);
    const after=await fs.lstat(file);
    if(!after.isFile() || bytes.length!==stat.size || stat.ino!==after.ino || stat.mtimeMs!==after.mtimeMs)throw Error();
    const size=frameSize(bytes);
    const {buffer,engine}=await decode(bytes,{info:true,maxOutputLength:128*MiB,
        params:{[zlib.constants.ZSTD_d_windowLogMax]:27}});
    if(engine.bytesWritten!==bytes.length || (size!=null && buffer.length!==size) ||
        buffer.at(-1)!==10)throw Error();
    const end=buffer.indexOf(10);
    if(end<=0 || end>2*MiB)throw Error();
    const header=JSON.parse(buffer.toString('utf8',0,end));
    if(header.type!=='session_meta' || !header.payload)throw Error();
    const meta={};
    for(const k of ['id','session_id','parent_thread_id','forked_from_id','originator','source',
        'creator_account_id','creator_user_id']){
        if(typeof header.payload[k]==='string')meta[k]=header.payload[k];
    }
    const rows=[Buffer.from(JSON.stringify({type:'session_meta',payload:meta})+'\n')];
    if(owner && !owner.aggregate && (meta.creator_account_id!==owner.accountId || meta.creator_user_id!==owner.userId)){
        if(!meta.creator_account_id || !meta.creator_user_id || !owner.plan || !meta.session_id ||
            typeof meta.id!=='string' || !owner.threads.has(createHash('sha256').update(meta.id).digest('hex')))
            return rows[0];
    }
    let total=rows[0].length;
    for(let i=end+1;i<buffer.length;){
        const next=buffer.indexOf(10,i)+1;
        const head=buffer.toString('utf8',i,Math.min(next,i+256));
        const match=/^\s*\{\s*"timestamp"\s*:\s*"([^"]+)"\s*,(?:\s*"[a-z_]+"\s*:\s*\d+\s*,)?\s*"type"\s*:\s*"(turn_context|token_usage_record|compacted|event_msg)"\s*,\s*"payload"\s*:\s*\{/.exec(head);
        const start=i;
        i=next;
        if(!match)continue;
        const [,timestamp,type]=match;
        let row=buffer.subarray(start,Math.min(next,start+65536));
        const event=type==='event_msg' && /^\s*"type"\s*:\s*"(token_count|thread_settings_applied|task_started|task_complete|turn_aborted)"/.exec(head.slice(match[0].length));
        if(type==='event_msg' && !event)continue;
        // Preserve turn boundaries without transporting summaries, context
        // instructions, or final assistant messages on the meter pipe.
        if(type!=='token_usage_record' && (!event || !['token_count','thread_settings_applied'].includes(event[1]))){
            const payload=event?{type:event[1]}:{};
            if(type==='turn_context'){
                for(const [,k,v] of row.toString('utf8').matchAll(/"(model|effort|turn_id|service_tier)"\s*:\s*"([A-Za-z0-9_.:-]{1,160})"/g))
                    if(!(k in payload))payload[k]=v;
            }
            row=Buffer.from(JSON.stringify({timestamp,type,payload})+'\n');
        }
        rows.push(row);
        total+=row.length;
        if(row.at(-1)!==10){rows.push(Buffer.from('\n'));total++;}
        if(total>32*MiB)throw Error();
    }
    return Buffer.concat(rows,total);
}
module.exports={readArchive,available:!!decode};
