'use strict';
const {createHash}=require('node:crypto');
const path=require('node:path');
const DAY=86400000, AGE=30*DAY, FRESH=300000;
const durations=[300,10080], SHORT=300*60000;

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
    return (distro?'meter.v2.':'meter.v4.')+createHash('sha256').update(JSON.stringify(parts)).digest('hex');
}

// The local meter follows the directory, even across login, plan and CLI changes.
// It never stores percentages or any other one-account quota evidence.
function usageKey(account,distro,scope){
    let parts;
    if(distro){
        if(!/^[a-f0-9]{64}$/.test(scope || ''))return null;
        parts=['wsl',distro.toLowerCase(),scope];
    }else{
        if(!account?.index)return null;
        parts=['vscode',path.win32.normalize(account.index).replace(/\\$/,'').toLowerCase()];
    }
    return 'usage.v1.'+createHash('sha256').update(JSON.stringify(parts)).digest('hex');
}

// Keep editor history and the original turn proofs. Old Windows quota samples
// measured only editor rows, so they must not seed account-wide estimates.
function saved(store,key){
    if(!key)return;
    const book=store.get(key);
    if(book || !key.startsWith('meter.v4.'))return book;
    const old=store.get(key.replace('meter.v4.','meter.v3.'));
    if(old)return {days:old.days,turns:old.turns};
}

// Persist only matched, non-reversible references, partitioned by Windows owner.
function retained(rows,now=Date.now()){
    return Array.isArray(rows)?rows.filter(r=>typeof r?.ref==='string' && /^[a-f0-9]{128}$/.test(r.ref) &&
        Number.isSafeInteger(r.at) && r.at<=now && r.at>=now-AGE):[];
}
function turnsFor(store,account,found,aggregate=false){
    const key=keyFor(account);
    const prior=retained(saved(store,key)?.turns);
    const shared=aggregate?retained(saved(store,usageKey(account))?.turns):[];
    return [...new Set([...found,...shared.map(r=>r.ref),...prior.map(r=>r.ref)])].slice(0,8192);
}

// Keep exact pairs from online reads. An idle 5h countdown can move on
// every poll. Its provisional values must never push out active periods.
const firstDay=now=>(Math.floor((now+28800000)/DAY)-29)*DAY-28800000;
function pairs(rows,now=Date.now(),archive=false){
    const unique=new Map();
    const earliest=archive?firstDay(now):now;
    for(const row of Array.isArray(rows)?rows:[]){
        const {short,week}=row || {};
        if(![short,week].every(Number.isSafeInteger) || week*1000<=earliest || week*1000>now+7*DAY ||
            short*1000>now+SHORT || short<=week-7*86400 || (archive && short*1000<=earliest))continue;
        const key=short+'-'+week;
        if(row.idle===true && unique.has(key))continue;
        unique.set(key,row.idle===true?{short,week,idle:true}:{short,week});
    }
    const all=[...unique.values()];
    return all.filter(p=>!p.idle).slice(archive?-1024:-256).concat(all.filter(p=>p.idle).slice(-4));
}
// The capacity cache keeps only one point per cycle. An idle poll can
// overwrite the weekly point without leaving a corresponding 5h point.
// Keep the last active joint read per week, without costs or request IDs.
function apiReads(rows,now){
    const weeks=new Map();
    for(const r of Array.isArray(rows)?rows:[]){
        if(!r)continue;
        const {at,short,week,shortUsed,weekUsed}=r;
        if(![at,short,week].every(Number.isSafeInteger) || at<firstDay(now) || at>now ||
            short*1000<=at || short*1000>at+SHORT || week*1000<=at || week*1000>at+7*DAY ||
            ![shortUsed,weekUsed].every(n=>Number.isFinite(n) && n>=0 && n<=100))continue;
        if(!weeks.has(week) || weeks.get(week).at<at)weeks.set(week,{at,short,week,shortUsed,weekUsed});
    }
    return [...weeks.values()].sort((a,b)=>b.at-a.at).slice(0,64);
}
// Only an explicitly carried weekly subtotal can attest to evicted pairs.
// The bridge must still corroborate each entire segment against local usage.
function carriedParts(w,shorts,previous){
    if(!w.carried || !w.carriedUsd)return [];
    const parts=shorts.filter(s=>s.inferred && s.inferredUsd>0 && !s.drift && s.remaining===0 &&
        s.reset-SHORT>=w.reset-7*DAY && s.reset<=w.at &&
        !previous.some(p=>Math.abs(p.short*1000-s.reset)<=1000))
        .sort((a,b)=>a.reset-b.reset);
    if(parts.some((s,i)=>i && s.reset-SHORT<parts[i-1].reset) ||
        parts.reduce((n,s)=>n+s.inferred,0)!==w.carried ||
        Math.abs(parts.reduce((n,s)=>n+s.inferredUsd,0)-w.carriedUsd)>1e-8)return [];
    return parts.map(({at,reset,inferred,inferredUsd})=>({at,reset,inferred,inferredUsd}));
}
function apiChecks(old,now){
    const previous=pairs(old?.pairs,now,true).filter(p=>!p.idle);
    const cycles=(Array.isArray(old?.cycles)?old.cycles:[]).map(c=>point(c,now))
        .filter(c=>c && c.at>=firstDay(now) && !c.incomplete && (c.verified || c.inferred));
    const shorts=cycles.filter(c=>c.minutes===300);
    const checks=[];
    const slot=(windowDurationMins,resetsAt,usedPercent)=>({windowDurationMins,resetsAt,usedPercent});
    const seen=(week,at)=>previous.filter(p=>Math.abs(p.week-week)<=1 && p.short*1000<=at+SHORT);
    for(const r of apiReads(old?.apiReads,now)){
        const group=seen(r.week,r.at);
        if(group.some(p=>p.short===r.short && p.week===r.week))
            checks.push({at:r.at,primary:slot(300,r.short,r.shortUsed),secondary:slot(10080,r.week,r.weekUsed),previous:group});
    }
    for(const w of cycles.filter(c=>c.minutes===10080)){
        const group=seen(w.reset/1000,w.at);
        const check={at:w.at,secondary:slot(10080,w.reset/1000,100-w.remaining)};
        const s=shorts.find(c=>c.at===w.at && group.some(p=>p.short*1000===c.reset && p.week*1000===w.reset));
        const parts=carriedParts(w,shorts,group);
        if(parts.length)check.parts=parts;
        if(s){
            check.primary=slot(300,s.reset/1000,100-s.remaining);
            check.previous=group;
        }else{
            // No joint read at w.at. Only an earlier, already observed pair
            // with a verified, finished short cycle can use the weekly cutoff.
            check.previous=group.filter(p=>p.week*1000===w.reset && p.short*1000<=w.at &&
                shorts.some(c=>c.reset<=w.at && Math.abs(c.reset-p.short*1000)<=1000));
        }
        if(parts.length || (check.previous.length &&
            !checks.some(c=>c.at===w.at && c.secondary.resetsAt===w.reset/1000)))checks.push(check);
    }
    return checks.sort((a,b)=>b.at-a.at).slice(0,96);
}
function wslPairs(store,distro,scope){
    const key=keyFor(null,distro,scope);
    return pairs(saved(store,key)?.pairs).filter(p=>!p.idle);
}

function windowsQuota(store,account,aggregate=false){
    const quota=account.quota;
    const old=saved(store,keyFor(account));
    const checks=aggregate?[]:apiChecks(old,Date.now());
    if(!quota)return checks.length?{apiChecks:checks}:quota;
    const previous=pairs(old?.pairs).map(({short,week})=>({short,week}));
    // A v4 book may have lost its pairs while idle. Ask the bridge to
    // corroborate old totals, never treat these timestamps as online pairs.
    const ended=(Array.isArray(old?.cycles)?old.cycles:[]).map(c=>point(c,quota.at))
        .filter(c=>c?.minutes===300 && c.inferred && !c.drift && c.remaining===0 &&
            c.reset<=quota.at && c.reset>quota.at-7*DAY)
        .slice(0,34).map(({reset,at})=>({reset,at}));
    return {...quota,previous,ended,apiChecks:checks};
}

// Only persist numeric totals. In particular, never serialize an RPC response or a session.
function point(row,now){
    if(!row)return;
    const {minutes,reset,at,remaining,spent,priced,missing,reviews,unverified,pending}=row;
    if(!durations.includes(minutes) || !Number.isSafeInteger(at) || at>now || at<now-AGE ||
        !Number.isFinite(remaining) || remaining<0 || remaining>100 || !Number.isSafeInteger(reset) ||
        !(reset===0 && remaining===100 || reset>at && reset-at<=minutes*60000))return;
    const valid=Number.isFinite(spent) && spent>0 && Number.isSafeInteger(priced) && priced>0;
    const {inferred,inferredUsd}=row;
    const included=valid && Number.isSafeInteger(inferred) && inferred>0 && inferred<=priced &&
        Number.isFinite(inferredUsd) && inferredUsd>=0 && inferredUsd<=spent;
    const {drift,driftUsd}=row;
    const bounded=included && Number.isSafeInteger(drift) && drift>0 && drift<=inferred &&
        Number.isFinite(driftUsd) && driftUsd>=0 && driftUsd<=inferredUsd;
    const {carried,carriedUsd}=row;
    const fromClosed=included && minutes===10080 && Number.isSafeInteger(carried) && carried>0 && carried<=inferred &&
        Number.isFinite(carriedUsd) && carriedUsd>0 && carriedUsd<=inferredUsd;
    const {restored,restoredUsd}=row;
    const recovered=valid && minutes===10080 && Number.isSafeInteger(restored) && restored>0 &&
        restored<=priced-(included?inferred:0) && Number.isFinite(restoredUsd) && restoredUsd>0 &&
        restoredUsd+(included?inferredUsd:0)<=spent+1e-8;
    return {minutes,reset,at,remaining,spent:valid?spent:null,priced:valid?priced:0,
        ...(minutes===10080 && row.weeklyOnly===true?{weeklyOnly:true}:{}),
        ...(row.verified===true?{verified:true}:{}),
        ...(row.incomplete===true?{incomplete:true}:{}),
        ...(included?{inferred,inferredUsd}:{}),
        ...(bounded?{drift,driftUsd}:{}),
        ...(fromClosed?{carried,carriedUsd}:{}),
        ...(recovered?{restored,restoredUsd}:{}),
        ...(Number.isSafeInteger(reviews) && reviews>0 && reviews<=missing?{reviews}:{}),
        ...(included && Number.isSafeInteger(unverified) && unverified>0?{unverified}:{}),
        ...(included && Number.isSafeInteger(unverified) && Number.isSafeInteger(pending) && pending>0 && pending<=unverified?{pending}:{}),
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
    const candidates=cycles.filter(s=>!s.inferred && !s.restored && s.minutes===snapshot.minutes && s.reset<=end &&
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
    const direct=!snapshot.incomplete && used>0 && snapshot.spent!=null && Number.isFinite(capacity(snapshot));
    const past=direct?[]:references(snapshot,cycles,now);
    const total=direct?capacity(snapshot):median(past.map(capacity));
    const method=total==null?'样本不足':direct?'当期估算':'历史估算';
    const historyCount=past.length;
    const historyMissing=past.some(s=>s.missing);
    const ratio=coverage(snapshot);
    const confidence=total==null?'不足':!fresh || !direct || used<5 || ratio<0.8 || snapshot.inferred || snapshot.restored?'低':
        used>=20 && ratio>=0.95 && snapshot.priced>=30?'较高':'中';
    const label=(!fresh?'上次记录 · ':'')+method+(snapshot.inferred?' · 含续聊推断':'')+(snapshot.restored || snapshot.carried?' · 含已核对汇总':'');
    return {...snapshot,fresh,expired,fromCache,method,label,historyCount,confidence,coverage:ratio,
        historyAt:historyCount?Math.max(...past.map(s=>s.at)):null,
        historyMissing,partial:!!snapshot.incomplete || !!snapshot.missing || !!snapshot.unverified || historyMissing,
        capacity:total,spent:expired?null:snapshot.spent,
        left:total==null || expired?null:total*remaining/100};
}

// Only non-overlapping, exhausted periods with no priced creator rows.
// Normally the bridge already counted the inferred calls. If all online
// pairs were evicted, cap the recovery at the previously verified total.
function restoreClosed(week,raw,old,now){
    if(!week || week.minutes!==10080 || week.remaining===100 || !raw.online || !raw.fresh || now-week.at>FRESH ||
        !Array.isArray(raw.closed) || !Array.isArray(old?.cycles))return;
    const pairsSeen=pairs(old.pairs,now);
    let through=week.reset-7*DAY,restored=0,restoredUsd=0,carried=0,carriedUsd=0;
    for(const part of [...raw.closed].sort((a,b)=>a.reset-b.reset)){
        if(!Number.isSafeInteger(part.reset) || part.reset-SHORT<through || part.reset>week.at)continue;
        const past=point(old.cycles.find(c=>c?.minutes===300 && c.reset===part.reset),now);
        // In v4 a positive inference proves both windows were read online.
        if(!past?.inferred || past.remaining!==0 || past.inferredUsd<=0)continue;
        const seen=pairsSeen.some(p=>p.week*1000===week.reset && p.short*1000===part.reset);
        if(!seen && !past.drift && part.inferred===0 && part.inferredUsd===0 && part.checkedAt===past.at &&
            part.checkedWeek===week.reset && Number.isSafeInteger(part.checked) && part.checked>=past.inferred &&
            Number.isFinite(part.checkedUsd) && part.checkedUsd+1e-8>=past.inferredUsd){
            carried+=past.inferred;
            carriedUsd+=past.inferredUsd;
            if(week.unverified && Number.isSafeInteger(part.overlap) && part.overlap>0 && part.overlap<=part.checked){
                week.unverified-=Math.min(week.unverified-(week.pending||0),part.overlap,past.inferred);
                if(!week.unverified)delete week.unverified;
            }
        }else if(!seen || !week.inferred || !(part.inferred>=past.inferred && part.inferred<=week.inferred &&
            part.inferredUsd+1e-8>=past.inferredUsd && part.inferredUsd<=week.inferredUsd+1e-8))continue;
        through=part.reset;
        if(past.priced>past.inferred && past.spent>past.inferredUsd){
            restored+=past.priced-past.inferred;
            restoredUsd+=past.spent-past.inferredUsd;
        }
    }
    if(carried || restored){
        week.priced+=carried+restored;
        week.spent=(week.spent||0)+carriedUsd+restoredUsd;
        if(carried)Object.assign(week,{carried,carriedUsd,inferred:(week.inferred||0)+carried,
            inferredUsd:(week.inferredUsd||0)+carriedUsd});
        if(restored)Object.assign(week,{restored,restoredUsd});
    }
}

function calculate(result,old={},now=Date.now()){
    const byCycle=[];
    const windowsAccount=result.source==='vscode';
    const quotaAccount=windowsAccount || result.source==='wsl';
    const verified=s=>quotaAccount && !!(s?.verified || s?.inferred || s?.restored);
    function remember(raw){
        const s=point(raw,now);
        if(!s?.spent || s.incomplete || s.remaining>=100 || !Number.isFinite(capacity(s)))return;
        const i=byCycle.findIndex(prev=>sameCycle(prev,s));
        if(i<0)byCycle.push(s);
        else if(verified(s)!==verified(byCycle[i])){
            if(verified(s))byCycle[i]=s;
        }else if(s.at>=byCycle[i].at)byCycle[i]=s;
    }
    if(Array.isArray(old?.cycles))old.cycles.forEach(remember);
    for(const s of result.prior || [])remember(s);
    const current=[];
    for(const minutes of durations){
        const raw=result.windows.find(w=>w.minutes===minutes);
        const live=point(raw,now);
        if(windowsAccount)restoreClosed(live,raw,old,now);
        const cache=point(old?.last?.[minutes],now);
        const authenticated=quotaAccount && raw?.online && raw.fresh && live && now-live.at<=FRESH;
        const same=s=>s && live && s.minutes===minutes && Math.abs(s.reset-live.reset)<=1000;
        // A missing slot prevents cross-owner reconciliation. Keep the fresh
        // percentage, but never extrapolate a creator-only subtotal as full usage.
        if(authenticated)live.verified=true;
        if(quotaAccount && live && (raw.unavailable || (raw.paired===false && !(authenticated && live.weeklyOnly) &&
            [cache,...byCycle].some(s=>same(s) && (s.inferred || s.restored || s.incomplete)))))live.incomplete=true;
        const recentOnline=verified(cache) && same(cache) && now-cache.at<=FRESH && cache.reset>now;
        const sameRead=verified(cache) && same(cache) && cache.at===live.at && cache.remaining===live.remaining;
        const cached=cache && (!live ||
            (cache.at>live.at && (verified(cache) || !authenticated)) ||
            (recentOnline && !authenticated) ||
            (sameRead && cache.spent && live.incomplete) ||
            (!authenticated && cache.at===live.at && cache.spent && !live.spent));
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
    return {windows,book:{cycles,last,days:dailyRows(result,old,now)}};
}

function dailyRows(result,old,now){
    const days=new Map();
    const today=Math.floor(((result.at ?? now)+28800000)/DAY);
    for(const rows of [old?.days,result.daily]){
        if(!Array.isArray(rows))continue;
        for(const row of rows){
            if(!row)continue;
            const {day,tokens,count,priced,usd}=row;
            if(!Number.isInteger(day) || day>today || day<=today-30 ||
                ![tokens,count,priced].every(v=>Number.isSafeInteger(v) && v>=0) ||
                !(usd===null || (Number.isFinite(usd) && usd>=0)))continue;
            // A partial rescan of an archived day must not erase the last
            // complete ledger entry. Never sum two snapshots of one date.
            const savedDay=days.get(day);
            if(day<today && savedDay && (result.gaps || result.unavailable) &&
                count<savedDay.count && priced<=savedDay.priced && tokens<=savedDay.tokens)continue;
            days.set(day,{day,tokens,count,priced,usd});
        }
    }
    return [...days.values()].sort((a,b)=>b.day-a.day);
}

// Closed daily rows contain direct usage only, without workspace, model or
// response IDs. Never distribute them across projects or add two partial days.
function includeLedgerDays(result,days){
    if(result.workspace || !Array.isArray(result.daily) || !Array.isArray(result.periods) ||
        !Number.isSafeInteger(result.at) || !['vscode','wsl'].includes(result.source))return;
    const today=Math.floor((result.at+28800000)/DAY);
    const scanned=new Set(result.daily.map(r=>r?.day));
    const covered=new Set();
    for(const api of result.apiPeriods || []){
        if(!api)continue;
        if(!Array.isArray(api.coveredDays))return;
        for(const day of api.coveredDays)covered.add(day);
    }
    const missing=days.filter(r=>r.day<today && r.day>today-30 && !scanned.has(r.day) &&
        r.count>0 && r.priced<=r.count && (r.priced?r.usd!=null:r.usd==null || r.usd===0) &&
        !(r.priced && covered.has(r.day)));
    if(!missing.length)return;
    for(const r of missing){
        const bar=result.days?.[result.days.length-1-(today-r.day)];
        if(bar){bar.tokens=r.tokens;bar.fromLedger=true;}
    }
    for(const [i,n] of [[1,7],[2,30]]){
        const v=result.periods[i];
        const rows=missing.filter(r=>r.day>today-n);
        if(!v || !rows.length)continue;
        const sum=k=>rows.reduce((total,r)=>total+(r[k]??0),0);
        const money=n=>Number(n.toFixed(12));
        const count=sum('count'),tokens=sum('tokens'),priced=sum('priced'),usd=money(sum('usd'));
        const history={days:rows.length,count,tokens,priced,usd:priced?usd:null};
        result.periods[i]={...v,history,count:v.count+count,tokens:v.tokens+tokens,priced:v.priced+priced,
            usd:v.priced+priced?money((v.usd??0)+usd):null};
        const api=result.apiPeriods?.[i];
        if(api)result.apiPeriods[i]={...api,usd:money(api.usd+usd)};
    }
}

function enrich(result,store,account,distro,onFailure){
    const key=keyFor(account,distro,result.historyScope);
    const aggregate=result.aggregate===true;
    const usage=aggregate?usageKey(account,distro,result.usageScope):key;
    delete result.historyScope;
    delete result.usageScope;
    if(aggregate)delete result.apiPeriods;
    if(key || account || result.source==='wsl'){
        const old=saved(store,key);
        const source=aggregate?saved(store,usage):old;
        const {windows,book}=calculate(aggregate?{...result,daily:undefined}:result,old);
        const ledger=aggregate?{days:dailyRows(result,source,Date.now())}:book;
        // Preserve pre-upgrade per-account ledgers. Never import or sum them:
        // multiple partitions can contain the very same response.
        if(aggregate && old?.days)book.days=old.days;
        if(distro && key){
            const [short,week]=windows;
            const current=short?.minutes===300 && week?.minutes===10080 && short.at===week.at &&
                windows.every(w=>w.fresh && w.online && w.reset && !w.incomplete) &&
                result.windows.every(w=>w.paired===true) && short.remaining<100?
                [{short:short.reset/1000,week:week.reset/1000}]:[];
            book.pairs=pairs([...pairs(old?.pairs),...current]);
        }
        if(account && !distro){
            const observed=windows.filter(w=>w.online && w.fresh && w.reset>0);
            const pair=observed.length===2 && observed[0].at===observed[1].at?
                [{short:observed[0].reset/1000,week:observed[1].reset/1000,
                    ...(observed[0].remaining===100 && !observed[0].priced?{idle:true}:{})}]:[];
            const now=Date.now();
            book.pairs=pairs([...pairs(old?.pairs,now,true),...pair],now,true);
            const active=pair.length && !pair[0].idle && !observed.some(w=>w.incomplete);
            const reads=apiReads(old?.apiReads,now);
            if(active)reads.push({...pair[0],at:observed[0].at,shortUsed:100-observed[0].remaining,weekUsed:100-observed[1].remaining});
            book.apiReads=apiReads(reads,now);
            const refs=new Map();
            for(const r of [...retained(source?.turns),...retained(result.matchedTurns)])
                refs.set(r.ref,Math.max(refs.get(r.ref)||0,r.at));
            ledger.turns=[...refs].map(([ref,at])=>({ref,at})).sort((a,b)=>b.at-a.at).slice(0,8192);
            if(aggregate && old?.turns)book.turns=retained(old.turns);
        }
        result.windows=windows;
        result.ledger=ledger.days;
        if(usage && store.get(usage))includeLedgerDays(result,ledger.days);
        function save(id,before,after){
            if(id && !result.updating && JSON.stringify(before)!==JSON.stringify(after))
                store.update(id,after).catch(()=>{result.storageFailed=true;onFailure?.();});
        }
        if(aggregate)save(usage,source,ledger);
        save(key,old,book);
    }
    delete result.prior;
    delete result.matchedTurns;
    delete result.daily;
}
module.exports={enrich,calculate,keyFor,usageKey,turnsFor,windowsQuota,wslPairs};
