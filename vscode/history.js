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
    return (distro?'meter.v2.':'meter.v3.')+createHash('sha256').update(JSON.stringify(parts)).digest('hex');
}

// Persist only matched, non-reversible references, partitioned by Windows owner.
function retained(rows,now=Date.now()){
    return Array.isArray(rows)?rows.filter(r=>typeof r?.ref==='string' && /^[a-f0-9]{128}$/.test(r.ref) &&
        Number.isSafeInteger(r.at) && r.at<=now && r.at>=now-AGE):[];
}
function turnsFor(store,account,found){
    const key=keyFor(account);
    const prior=key?retained(store.get(key)?.turns):[];
    return [...new Set([...found,...prior.map(r=>r.ref)])].slice(0,8192);
}

// Only persist numeric totals. In particular, never serialize an RPC response or a session.
function point(row,now){
    if(!row)return;
    const {minutes,reset,at,remaining,spent,priced,missing}=row;
    if(!durations.includes(minutes) || !Number.isSafeInteger(at) || at>now || at<now-AGE ||
        !Number.isFinite(remaining) || remaining<0 || remaining>100 || !Number.isSafeInteger(reset) ||
        !(reset===0 && remaining===100 || reset>at && reset-at<=minutes*60000))return;
    const valid=Number.isFinite(spent) && spent>0 && Number.isSafeInteger(priced) && priced>0;
    return {minutes,reset,at,remaining,spent:valid?spent:null,priced:valid?priced:0,
        missing:Number.isSafeInteger(missing) && missing>0?missing:0};
}
const capacity=s=>s.spent*100/(100-s.remaining);
// Reset timestamps reconstructed from a countdown can shift by a few seconds between reads.
const sameCycle=(a,b)=>a.minutes===b.minutes && Math.abs(a.reset-b.reset)<=60000;
const coverage=s=>s.priced?s.priced/(s.priced+s.missing):0;
function median(values){
    const n=values.length;
    if(!n)return null;
    values.sort((a,b)=>a-b);
    return (values[Math.floor(n/2)]+values[Math.floor((n-1)/2)])/2;
}
function references(snapshot,cycles,now){
    // Only use finished, non-overlapping windows. A changed reset can end a cycle early.
    const end=snapshot.reset?Math.min(now,snapshot.reset-snapshot.minutes*60000+60000):now;
    const candidates=cycles.filter(s=>s.minutes===snapshot.minutes && s.reset<=end &&
        s.remaining<=90 && coverage(s)>=0.8 && s.priced>=(s.minutes===300?5:30))
        .sort((a,b)=>b.at-a.at).slice(0,9);
    if(candidates.length<2)return candidates;
    const center=median(candidates.map(capacity));
    if(candidates.length===2 && Math.max(...candidates.map(capacity))>3*Math.min(...candidates.map(capacity)))return [];
    return candidates.filter(s=>capacity(s)>=center/3 && capacity(s)<=center*3);
}
function estimate(snapshot,cycles,now,fromCache){
    const {minutes,at,reset,remaining}=snapshot;
    const expired=reset>0 && reset<=now;
    const fresh=!expired && now-at<=FRESH && !fromCache;
    const used=100-remaining;
    const direct=used>0 && snapshot.spent!=null && Number.isFinite(capacity(snapshot));
    const past=direct?[]:references(snapshot,cycles,now);
    const total=direct?capacity(snapshot):median(past.map(capacity));
    const method=total==null?'样本不足':direct?'当期估算':'历史估算';
    const historyCount=past.length;
    const ratio=coverage(snapshot);
    const confidence=total==null?'不足':!fresh || !direct || used<5 || ratio<0.8?'低':
        used>=20 && ratio>=0.95 && snapshot.priced>=30?'较高':'中';
    const label=(!fresh?'上次记录 · ':'')+method;
    return {...snapshot,fresh,expired,fromCache,method,label,historyCount,confidence,coverage:ratio,
        historyAt:historyCount?Math.max(...past.map(s=>s.at)):null,
        partial:!!snapshot.missing || (historyCount>0 && past.some(s=>s.missing)),
        capacity:total,spent:expired?null:snapshot.spent,
        left:total==null || expired?null:total*remaining/100};
}

function calculate(result,old={},now=Date.now()){
    const byCycle=[];
    function remember(raw){
        const s=point(raw,now);
        if(!s?.spent || s.remaining>=100 || !Number.isFinite(capacity(s)))return;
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
    if(key || account || result.source==='wsl'){
        const old=key?store.get(key):undefined;
        const {windows,book}=calculate(result,old);
        if(account && !distro){
            const refs=new Map();
            for(const r of [...retained(old?.turns),...retained(result.matchedTurns)])
                refs.set(r.ref,Math.max(refs.get(r.ref)||0,r.at));
            book.turns=[...refs].map(([ref,at])=>({ref,at})).sort((a,b)=>b.at-a.at).slice(0,8192);
        }
        result.windows=windows;
        result.ledger=book.days;
        if(key && !result.updating && JSON.stringify(old)!==JSON.stringify(book)){
            store.update(key,book).catch(()=>{result.storageFailed=true;onFailure?.();});
        }
    }
    delete result.prior;
    delete result.matchedTurns;
    delete result.daily;
}
module.exports={enrich,calculate,keyFor,turnsFor};
