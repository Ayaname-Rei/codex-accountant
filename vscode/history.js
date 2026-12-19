'use strict';
const {createHash}=require('node:crypto');
const DAY=86400000, AGE=30*DAY, FRESH=300000;
const durations=[300,10080];

// VS Code's extension-local database. Keys are never sent to the dashboard or synced.
function keyFor(account,distro,scope){
    let parts;
    if(distro){
        if(!/^[a-f0-9]{64}$/.test(scope || ''))return null;
        parts=['wsl',distro.toLowerCase(),scope];
    }else{
        if(!account?.plan || !account.accountId || !account.userId)return null;
        parts=['windows',account.index,account.bin,account.accountId,account.userId,account.plan];
    }
    return 'meter.v1.'+createHash('sha256').update(JSON.stringify(parts)).digest('hex');
}

// Only persist numeric totals. In particular, never serialize an RPC response or a session.
function point(row,now){
    if(!row)return;
    const {minutes,reset,at,remaining,spent,priced,missing}=row;
    if(!durations.includes(minutes) || !Number.isSafeInteger(at) || at>now || at<now-AGE ||
        !Number.isFinite(remaining) || remaining<0 || remaining>100 || !Number.isSafeInteger(reset) ||
        !(reset===0 && remaining===100 || reset>at && reset-at<=minutes*60000))return;
    const valid=Number.isFinite(spent) && spent>0 && remaining<100 && Number.isSafeInteger(priced) && priced>0;
    return {minutes,reset,at,remaining,spent:valid?spent:null,priced:valid?priced:0,
        missing:Number.isSafeInteger(missing) && missing>0?missing:0};
}
const capacity=s=>s.spent*100/(100-s.remaining);
// Reset timestamps reconstructed from a countdown can shift by a few seconds between reads.
const sameCycle=(a,b)=>a.minutes===b.minutes && Math.abs(a.reset-b.reset)<=60000;
function estimate(snapshot,cycles,now,fromCache){
    const {minutes,at,reset,remaining}=snapshot;
    const expired=reset>0 && reset<=now;
    const fresh=!expired && now-at<=FRESH && !fromCache;
    const direct=!expired && snapshot.spent!=null;
    // One vote per completed cycle. Prefer complete samples over partial pricing.
    const past=cycles.filter(s=>s.minutes===minutes && s.reset<=now && !sameCycle(s,snapshot))
        .sort((a,b)=>Number(!!a.missing)-Number(!!b.missing) || b.at-a.at).slice(0,9);
    const saved=cycles.find(s=>sameCycle(s,snapshot));
    if(!direct && saved)past.unshift(saved);
    const values=past.map(capacity).sort((a,b)=>a-b);
    const n=values.length;
    const median=n?(values[Math.floor(n/2)]+values[Math.floor((n-1)/2)])/2:null;
    const used=100-remaining;
    const weight=direct?(n?Math.min(1,used/10)*snapshot.priced/(snapshot.priced+snapshot.missing):1):0;
    const total=direct?capacity(snapshot)*weight+(median||0)*(1-weight):median;
    const method=total==null?'样本不足':!direct?'历史估算':weight<1?'综合估算':'当期估算';
    const historyCount=weight===1?0:n;
    const label=(!fresh?'上次记录 · ':'')+method;
    return {...snapshot,fresh,expired,fromCache,method,label,historyCount,
        historyAt:historyCount?Math.max(...past.map(s=>s.at)):null,
        partial:!!snapshot.missing || (historyCount>0 && past.some(s=>s.missing)),
        capacity:total,spent:total==null || expired?null:total*used/100,
        left:total==null || expired?null:total*remaining/100};
}

function calculate(result,old={},now=Date.now()){
    const byCycle=[];
    function remember(raw){
        const s=point(raw,now);
        if(!s?.spent || !Number.isFinite(capacity(s)))return;
        const i=byCycle.findIndex(prev=>sameCycle(prev,s));
        if(i<0)byCycle.push(s);
        else if(s.at>=byCycle[i].at)byCycle[i]=s;
    }
    if(Array.isArray(old?.cycles))old.cycles.forEach(remember);
    for(const s of result.prior || [])remember(s);
    const current=[];
    for(const minutes of durations){
        const raw=result.windows.find(w=>w.minutes===minutes);
        const live=point(raw,now);
        const cache=point(old?.last?.[minutes],now);
        const cached=cache && (!live || cache.at>live.at || (cache.at===live.at && cache.spent && !live.spent));
        const s=cached?cache:live;
        if(!s)continue;
        if(!cached && raw.fresh && now-s.at<=FRESH)remember(s);
        current.push({s,cached:!!cached,online:!cached && !!raw.online});
    }
    const cycles=byCycle.sort((a,b)=>b.at-a.at).slice(0,180);
    const last={},windows=[];
    for(const {s,cached,online} of current){
        last[s.minutes]=s;
        windows.push({...estimate(s,cycles,now,cached),online});
    }
    // A historical cycle is useful even on the first offline launch without a current snapshot.
    for(const m of durations){
        if(last[m])continue;
        const previous=cycles.find(s=>s.minutes===m);
        if(previous)windows.push(estimate(previous,cycles,now,true));
    }
    windows.sort((a,b)=>a.minutes-b.minutes);
    const days=new Map();
    const today=Math.floor((now+28800000)/DAY);
    for(const rows of [old?.days,result.daily]){
        if(!Array.isArray(rows))continue;
        for(const row of rows){
            if(!row)continue;
            const {day,tokens,count,priced,usd}=row;
            if(!Number.isInteger(day) || day>today || day<=today-30 ||
                ![tokens,count,priced].every(v=>Number.isSafeInteger(v) && v>=0) ||
                !(usd===null || (Number.isFinite(usd) && usd>=0)))continue;
            days.set(day,{day,tokens,count,priced,usd});
        }
    }
    return {windows,book:{cycles,last,days:[...days.values()].sort((a,b)=>b.day-a.day)}};
}

function enrich(result,store,account,distro,onFailure){
    const key=keyFor(account,distro,result.historyScope);
    delete result.historyScope;
    if(key){
        const old=store.get(key);
        const {windows,book}=calculate(result,old);
        result.windows=windows;
        result.ledger=book.days;
        if(!result.updating && JSON.stringify(old)!==JSON.stringify(book)){
            store.update(key,book).catch(()=>{result.storageFailed=true;onFailure?.();});
        }
    }
    delete result.prior;
    delete result.daily;
}
module.exports={enrich,calculate,keyFor};
