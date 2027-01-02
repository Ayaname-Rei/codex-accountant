'use strict';
const assert=require('node:assert/strict');
const {calculate,keyFor,usageKey,enrich,turnsFor,windowsQuota,wslPairs}=require('./history');
const now=1797300000000, hour=3600000, day=hour*24;
const owner={accountId:'secret-account',userId:'secret-user',plan:'plus',bin:'secret-program',index:'secret-dir'};
const key=keyFor(owner);
assert.match(key,/^meter\.v4\./);
for(const field of Object.keys(owner))assert.notEqual(key,keyFor({...owner,[field]:'other'}));
assert.equal(keyFor({...owner,plan:''}),null);
const scope='a'.repeat(64);
assert.notEqual(keyFor(null,'Demo',scope),key);
assert.notEqual(keyFor(null,'Demo',scope),keyFor(null,'Other',scope));
assert.notEqual(keyFor(null,'Demo',scope),keyFor(null,'Demo','b'.repeat(64)));
assert.equal(keyFor(null,'Demo',null),null);

const row={minutes:300,at:now,reset:now+3*hour,remaining:75,priced:0,spent:null,missing:0,fresh:true};
for(const source of ['wsl','vscode']){
    const win={...row,minutes:10080,weeklyOnly:true,online:true,paired:false,spent:7,priced:8,inferred:7,inferredUsd:6};
    const first=calculate({source,windows:[win]}, {},now);
    const next=calculate({source,windows:[{...win,at:now+1000,spent:8}]},first.book,now+1000);
    assert.equal(next.windows.length,1);
    assert.ok(next.windows[0].weeklyOnly && !next.windows[0].incomplete);
    assert.equal(next.windows[0].confidence,'低');
    assert.equal(next.windows[0].capacity,32);
    const partial=calculate({source,windows:[{...win,at:now+2000,weeklyOnly:false}]},next.book,now+2000);
    assert.ok(partial.windows[0].incomplete && partial.windows[0].capacity==null);
}
// Account totals and the visible project can differ. Refresh replaces the sample.
for(const minutes of [300,10080]){
    const win={...row,minutes,reset:now+hour,spent:12,priced:8,missing:1};
    const first=calculate({windows:[win],periods:[{usd:3}]},{},now);
    const w=first.windows[0];
    assert.equal(w.spent,12);
    assert.equal(w.capacity,48);
    assert.equal(w.left,36);
    assert.equal(w.coverage,8/9);
    const update={...win,at:now+1000,remaining:50,spent:24,priced:16};
    const second=calculate({windows:[update],periods:[{usd:3}]},first.book,now+1000);
    assert.equal(second.windows[0].capacity,48);
    assert.equal(second.windows[0].left,24);
    assert.deepEqual(second.book.cycles, [second.book.last[minutes]]);
    assert.equal(second.book.cycles[0].spent,24);
}
const earlier=(days,cost)=>({...row,at:now-days*day,reset:row.reset-days*day,spent:cost,priced:5});
const weekly={...earlier(8,100),minutes:10080,priced:35};
const prior=[earlier(1,10),earlier(2,9),earlier(3,5000),earlier(4,11),earlier(1,10),weekly];
const daily=[{day:Math.floor((now+28800000)/day),count:3,priced:2,tokens:200,usd:10,title:'secret-title'}];
const source={windows:[row,{...row,minutes:10080,remaining:90}],prior,daily};
const initial=calculate(source,undefined,now);
const [short,week]=initial.windows;
assert.equal(short.capacity,40);
assert.equal(short.left,30);
assert.equal(short.historyCount,3);
assert.equal(short.method,'历史估算');
assert.equal(week.capacity,400);
assert.equal(week.left,360);
assert.equal(short.spent,null);
assert.equal(initial.book.cycles.length,5);
const drift=calculate({windows:[],prior:[{...weekly,reset:weekly.reset+3000,at:weekly.at+1000},
    {...earlier(1,10),reset:earlier(1,10).reset-1000}]},initial.book,now);
assert.equal(drift.book.cycles.length,5);
assert.equal(drift.book.cycles.find(s=>s.minutes===10080).at,weekly.at+1000);
assert.equal(initial.book.days.length,1);
assert.equal(calculate({windows:[row]},undefined,now).windows[0].capacity,null);
assert.equal(calculate({windows:[{...row,remaining:100,reset:0}]},initial.book,now).windows[0].left,40);
assert.equal(calculate({windows:[{...row,remaining:0}]},initial.book,now).windows[0].left,0);
const first=calculate({windows:[{...row,remaining:95,spent:3,priced:1}]},initial.book,now);
assert.equal(first.windows[0].capacity,60);
assert.equal(first.windows[0].method,'当期估算');
const full={...row,spent:15,priced:4,at:now+1000};
const next=calculate({windows:[full]},first.book,now+1000);
assert.equal(next.windows[0].capacity,60);
assert.equal(next.windows[0].left,45);
assert.equal(next.windows[0].method,'当期估算');
assert.equal(next.book.cycles.length,6);
assert.equal(calculate({windows:[{...full,missing:4}]},first.book,now+1000).windows[0].capacity,60);
// Small or incomplete prior weeks and overlapping resets cannot depress the bill.
const badWeeks=[{...weekly,priced:20,remaining:86,spent:1.273},
    {...weekly,at:now-16*day,reset:now-16*day+hour,priced:31,missing:34,spent:0.843},
    {...weekly,at:now-3*day,reset:now-2*day,priced:500,spent:20}];
const current={...row,minutes:10080,remaining:98,spent:7.4250368,priced:63,missing:21};
const check=(changes,prior=badWeeks)=>calculate({windows:[{...current,...changes}],prior},undefined,now).windows[0];
assert.equal(check({}).spent,current.spent);
assert.equal(check({}).confidence,'低');
assert.equal(check({}).coverage,0.75);
assert.ok(Math.abs(check({}).capacity-371.25184)<1e-8);
assert.equal(check({spent:null}).capacity,null);
assert.equal(check({spent:null},[weekly]).spent,null);
assert.equal(check({spent:null},[weekly]).capacity,400);
assert.equal(check({remaining:100}).spent,current.spent);
assert.equal(check({remaining:100}).capacity,null);
assert.equal(check({remaining:0}).left,0);
assert.equal(check({remaining:0,missing:0}).confidence,'较高');
assert.equal(check({spent:null},[weekly,{...badWeeks[1],missing:0}]).capacity,null);
const verified=check({remaining:93,spent:42.9683304,priced:258,missing:73},[weekly]);
assert.equal(verified.spent,42.9683304);
assert.equal(verified.historyCount,0);
assert.ok(Math.abs(verified.capacity-verified.left-verified.spent)<1e-8);
assert.equal(check({spent:null,remaining:100,reset:0},[weekly]).left,400);
// A fresh process with zero session rows must not turn its own extrapolated value into a sample.
const empty={windows:[]};
const offline=calculate(empty,JSON.parse(JSON.stringify(next.book)),now+hour);
assert.equal(offline.windows[0].left,45);
assert.ok(!offline.windows[0].fresh && offline.windows[0].fromCache);
assert.deepEqual(offline.book,next.book);
const expired=calculate(empty,offline.book,row.reset);
assert.ok(expired.windows[0].expired && expired.windows[0].capacity>0);
assert.equal(expired.windows[0].left,null);
assert.equal(expired.windows[0].spent,null);
assert.equal(calculate(empty,expired.book,now+31*day).windows.length,0);
assert.equal(calculate(empty,expired.book,now+31*day).book.days.length,0);
for(const invalid of [{at:now+1},{remaining:-1},{reset:now-1},{minutes:123},{reset:now+day}]){
    assert.equal(calculate({windows:[{...row,...invalid}]},undefined,now).windows.length,0);
}
const state=new Map();
const store={get:k=>state.get(k),async update(k,v){state.set(k,JSON.parse(JSON.stringify(v)));}};
function testLedgerDays(){
    const today=daily[0].day;
    const savedDays=[0,1,6,7,29,30].map(offset=>({...daily[0],day:today-offset}));
    const liveDay={day:today,tokens:50,count:1,priced:1,usd:1};
    const report=(overrides={})=>({source:'vscode',at:now,windows:[],daily:[liveDay],workspace:false,
        periods:[1,7,30].map(()=>({...liveDay})),days:Array.from({length:30},(_,i)=>({tokens:i===29?50:0})),
        ...overrides});
    const run=(changes={},rows=savedDays,who=owner,distro=null)=>{
        const partition=distro?keyFor(null,'Demo',scope):key;
        let saved={days:rows};
        const storage={get:k=>k===partition?saved:undefined,async update(k,v){if(k===partition)saved=v;}};
        const input=report(changes);
        enrich(input,storage,who,distro);
        return input;
    };
    const repaired=run();
    assert.deepEqual(repaired.periods.map(v=>[v.count,v.priced,v.usd,v.tokens]),[[1,1,1,50],[7,5,21,450],[13,9,41,850]]);
    assert.equal(repaired.ledger.length,5);
    assert.equal(repaired.periods[2].history.days,4);
    assert.deepEqual(repaired.days.filter(d=>d.fromLedger).map(d=>d.tokens),[200,200,200,200]);
    assert.deepEqual(run({},repaired.ledger).periods,repaired.periods);
    const partial={...liveDay,day:today-6};
    const incomplete=run({daily:[liveDay,partial],gaps:1});
    assert.equal(incomplete.periods[1].history.days,1);
    assert.equal(incomplete.ledger.find(r=>r.day===partial.day).usd,10);
    for(const field of Object.keys(owner))
        assert.equal(run({},savedDays,{...owner,[field]:'different'}).periods[2].history,undefined);
    for(const change of [{workspace:true},{source:'direct'},{source:'desktop'},{daily:null}]){
        assert.equal(run(change).periods[2].history,undefined);
    }
    assert.equal(run({source:'wsl',historyScope:scope},savedDays,null,'Demo').periods[2].usd,41);
    assert.equal(run({source:'wsl',historyScope:scope},savedDays,null,'Other').periods[2].usd,1);
    const api={inferred:1,inferredUsd:2,usd:3,coveredDays:[today-6]};
    const combined=run({apiPeriods:[null,api,{...api,carried:2,carriedUsd:4,usd:7,coveredDays:[today-6,today-7]}]});
    assert.deepEqual(combined.apiPeriods.map(v=>v?.usd),[undefined,13,27]);
    assert.equal(combined.periods[2].usd,21);
    assert.equal(combined.periods[2].history.days,2);
    assert.equal(run({apiPeriods:[null,null,{usd:7}]}).periods[2].usd,1);
    const unpriced={...daily[0],day:today-1,priced:0,usd:null};
    const absent=run({daily:[],periods:[1,7,30].map(()=>({tokens:0,count:0,priced:0,usd:null}))},[unpriced]);
    assert.equal(absent.periods[2].usd,null);
    assert.equal(absent.periods[2].tokens,200);
    assert.equal(run({},[{...unpriced,priced:4,usd:30}]).periods[2].usd,1);
    assert.equal(run({daily:[]},[daily[0]]).periods[2].usd,1);
    console.log('PASS closed daily ledger: 7/8 and 30/31 days, restart, partial reads, API overlap, account and workspace isolation');
}
const realNow=Date.now();
Date.now=()=>now;
try{
    testLedgerDays();
    {
        const records=new Map();
        const storage={get:k=>records.get(k),async update(k,v){records.set(k,structuredClone(v));}};
        const a={...owner,index:'D:\\Mock'}, b={...a,accountId:'other',userId:'second',plan:'pro',bin:'new'};
        const ref='d'.repeat(128);
        const day=daily[0].day, oldDay={day:day-1,count:2,priced:2,usd:12,tokens:300};
        const original=[{...oldDay,usd:500}];
        const windows=[{...row,spent:12,priced:10}];
        records.set(keyFor(a),{days:original,turns:[{ref,at:now}]});
        const run=(user,distro,changes={})=>{
            const data={aggregate:true,source:distro?'wsl':'vscode',usageScope:scope,historyScope:user?.plan?'b'.repeat(64):null,
                at:now,windows:[],daily:[],periods:[1,7,30].map(()=>({count:0,priced:0,tokens:0,usd:null})),
                apiPeriods:[{usd:999}],...changes};
            enrich(data,storage,user,distro);
            assert.ok(!('usageScope' in data || 'historyScope' in data || 'apiPeriods' in data));
            return data;
        };
        assert.deepEqual(turnsFor(storage,a,[],true),[ref]);
        assert.equal(run(a).periods[2].usd,null);
        run(a,null,{daily:[oldDay],windows,matchedTurns:[{ref,at:now}]});
        assert.equal(usageKey(a),usageKey({...b,index:'d:\\mock\\'}));
        assert.deepEqual(records.get(keyFor(a)).days,original);
        assert.deepEqual(records.get(usageKey(a)),{days:[oldDay],turns:[{ref,at:now}]});
        assert.deepEqual(turnsFor(storage,b,[],true),[ref]);
        for(const who of [b,{index:a.index},a,b]){
            const result=run(who);
            assert.deepEqual(result.periods.map(p=>p.usd),[null,12,12]);
            assert.equal(result.windows.length,who===a?1:0);
        }
        assert.equal(run({...b,index:'D:\\other'}).periods[2].usd,null);
        assert.equal(run(a,null,{workspace:true}).periods[2].usd,null);
        assert.equal(run(null,'Ubuntu').periods[2].usd,null);
        run(a,'Ubuntu',{daily:[oldDay],windows});
        const linux=run(null,'ubuntu',{historyScope:'e'.repeat(64)});
        assert.equal(linux.windows.length,0);
        assert.equal(linux.periods[1].usd,12);
        assert.equal(run(null,'Ubuntu',{usageScope:'f'.repeat(64)}).periods[2].usd,null);
        assert.equal(run(null,'Debian').periods[1].usd,null);
        assert.equal(run(null,'Ubuntu',{daily:[oldDay],periods:[0,1,2].map(()=>({...oldDay}))}).periods[2].usd,12);
        assert.ok(!JSON.stringify([...records]).includes('secret'));
        console.log('PASS shared source ledger, persisted turn proofs, old book preservation, login, plan, directory, distro and quota isolation');
    }
    {
        const records=new Map();
        const storage={get:k=>records.get(k),async update(k,v){records.set(k,structuredClone(v));}};
        const slot={...row,online:true,paired:true,spent:12,priced:100,missing:36,reviews:36,
            inferred:100,inferredUsd:12};
        const weekly={...slot,minutes:10080,remaining:92,reset:now+4*day};
        const run=(windows,distro='Demo',login=scope)=>{
            const data={source:'wsl',aggregate:true,historyScope:login,usageScope:'f'.repeat(64),
                at:now,windows,daily:[],periods:[{usd:350},{usd:700},{usd:1100}]};
            enrich(data,storage,null,distro);
            assert.deepEqual(data.periods.map(r=>r.usd),[350,700,1100]);
            return data.windows;
        };
        const cards=run([slot,weekly]);
        assert.deepEqual(cards.map(r=>[r.capacity,r.left,r.confidence]),[[48,36,'低'],[150,138,'低']]);
        const expected=[{short:slot.reset/1000,week:weekly.reset/1000}];
        assert.deepEqual(wslPairs(storage,'Demo',scope),expected);
        assert.deepEqual(wslPairs(storage,'Other',scope),[]);
        assert.deepEqual(wslPairs(storage,'Demo','b'.repeat(64)),[]);
        const near=run([{...slot,online:false,paired:false,spent:1,at:now}]);
        assert.ok(near.every(w=>w.fromCache && w.spent===12));
        assert.ok(run([], 'Other').length===0);
        assert.ok(run([], 'Demo', 'b'.repeat(64)).length===0);
        const partial=run([{...slot,paired:false,reset:slot.reset+1000,remaining:74,spent:1,inferred:0}]);
        assert.ok(partial[0].incomplete && partial[0].capacity==null);
        assert.deepEqual(wslPairs(storage,'Demo',scope),expected);
        assert.deepEqual(run([slot,weekly]).map(w=>w.capacity),[48,150]);
        Date.now=()=>now+4*day;
        assert.deepEqual(wslPairs(storage,'Demo',scope),[]);
        Date.now=()=>now;
        console.log('PASS WSL quota pair persistence, result isolation, stale protection, incomplete and expired windows');
    }
    const input=structuredClone(source);
    const ref='a'.repeat(128);
    input.matchedTurns=[{ref,at:now,content:'secret'},{ref:'b'.repeat(128),at:now-31*day},{ref:'secret',at:now}];
    enrich(input,store,owner);
    assert.ok(!('matchedTurns' in input));
    assert.deepEqual(turnsFor(store,owner,[ref]),[ref]);
    assert.deepEqual(turnsFor(store,{...owner,userId:'other'},[]),[]);
    assert.deepEqual(turnsFor(store,{...owner,accountId:'other'},[]),[]);
    assert.deepEqual(turnsFor(store,{...owner,index:'other'},[]),[]);
    assert.deepEqual(turnsFor(store,{...owner,bin:'other'},[]),[]);
    assert.deepEqual(turnsFor(store,{...owner,plan:'other'},[]),[]);
    assert.ok(!('prior' in input) && !('daily' in input));
    assert.ok(!JSON.stringify([...state]).includes('secret'));
    const other={windows:[]};
    enrich(other,store,{...owner,userId:'other'});
    assert.equal(other.windows.length,0);
    const linux={...structuredClone(source),historyScope:scope};
    enrich(linux,store,null,'Demo');
    assert.ok(!('historyScope' in linux));
    assert.equal(linux.windows[0].capacity,40);
    assert.equal(state.size,3);
    const distroA={windows:[{...row,spent:25,priced:1}],historyScope:scope,
        daily:[{...daily[0],tokens:9999}]};
    enrich(distroA,store,null,'Ubuntu');
    const restart={get:k=>JSON.parse(JSON.stringify(state.get(k) || null)),async update(){}};
    const win={windows:[]}, wslA={windows:[],historyScope:scope}, wslB={windows:[],historyScope:scope};
    enrich(win,restart,owner);
    assert.deepEqual(turnsFor(restart,owner,[]),[ref]);
    enrich(wslA,restart,null,'Ubuntu');
    enrich(wslB,restart,null,'Debian');
    assert.equal(win.windows[0].capacity,40);
    assert.equal(win.ledger[0].tokens,200);
    assert.equal(wslA.windows[0].capacity,100);
    assert.equal(wslA.ledger[0].tokens,9999);
    assert.equal(wslA.windows.length,1);
    assert.equal(wslB.windows.length+wslB.ledger.length,0);
    const migrated=new Map([[key.replace('meter.v4.','meter.v3.'),{...initial.book,turns:[{ref,at:now}]}]]);
    const local={get:k=>migrated.get(k),async update(k,v){migrated.set(k,structuredClone(v));}};
    const noLive={windows:[],source:'vscode'};
    enrich(noLive,local,owner);
    assert.deepEqual(turnsFor(local,owner,[]),[ref]);
    assert.equal(noLive.ledger[0].tokens,200);
    assert.equal(noLive.windows.length,0);
    const matched={...row,online:true,inferred:4,inferredUsd:7,priced:36,spent:12};
    const pair={source:'vscode',windows:[matched,{...matched,minutes:10080,reset:now+4*day}]};
    enrich(pair,local,owner);
    assert.equal(pair.windows[0].capacity,48);
    assert.equal(pair.windows[1].confidence,'低');
    assert.match(pair.windows[0].label,/续聊推断/);
    const onlineOwner={...owner,quota:{at:now}};
    assert.deepEqual(windowsQuota(local,onlineOwner).previous,[{short:row.reset/1000,week:(now+4*day)/1000}]);
    const checks=windowsQuota(local,owner).apiChecks;
    assert.deepEqual(checks,[{at:now,primary:{windowDurationMins:300,usedPercent:25,resetsAt:row.reset/1000},
        secondary:{windowDurationMins:10080,usedPercent:25,resetsAt:(now+4*day)/1000},
        previous:[{short:row.reset/1000,week:(now+4*day)/1000}]}]);
    for(const field of ['accountId','userId','plan','index','bin'])
        assert.equal(windowsQuota(local,{...owner,[field]:'other'}),undefined);
    const oldPair={short:row.reset/1000,week:(now+4*day)/1000};
    const priorWeek={...matched,minutes:10080,reset:now+4*day};
    const legacy={pairs:[oldPair],cycles:[matched,priorWeek]};
    const archive=b=>windowsQuota({get:()=>b},onlineOwner).apiChecks;
    assert.deepEqual(archive(legacy),checks);
    for(const b of [{...legacy,pairs:[]},{...legacy,pairs:[{...oldPair,idle:true}]},
        {...legacy,cycles:[matched,{...priorWeek,at:now-1}]},
        {...legacy,cycles:[{...matched,inferred:0},priorWeek]},
        {...legacy,cycles:[matched,{...priorWeek,incomplete:true}]},
        {...legacy,cycles:[matched,{...priorWeek,reset:priorWeek.reset+1000}]}])
        assert.deepEqual(archive(b),[]);
    const boundary=Math.floor((now+28800000)/day)*day-28800000;
    const before=boundary+hour;
    const early={...matched,at:before,reset:before+hour};
    const earlierWeek={...early,minutes:10080};
    let dayBook={cycles:[early,earlierWeek],pairs:[{short:early.reset/1000,week:earlierWeek.reset/1000}]};
    const dayStore={get:()=>dayBook,async update(k,b){dayBook=b;}};
    Date.now=()=>before+2*hour;
    enrich({source:'vscode',windows:[]},dayStore,owner);
    assert.equal(windowsQuota(dayStore,onlineOwner).apiChecks.length,1);
    assert.deepEqual(windowsQuota(dayStore,onlineOwner).previous,[]);
    Date.now=()=>boundary+day;
    assert.equal(windowsQuota(dayStore,onlineOwner).apiChecks.length,1);
    assert.deepEqual(windowsQuota(dayStore,onlineOwner).previous,[]);
    Date.now=()=>boundary+30*day-1;
    assert.equal(windowsQuota(dayStore,onlineOwner).apiChecks.length,1);
    Date.now=()=>boundary+30*day;
    assert.deepEqual(windowsQuota(dayStore,onlineOwner).apiChecks,[]);
    enrich({source:'vscode',windows:[]},dayStore,owner);
    assert.deepEqual(dayBook.pairs,[]);
    Date.now=()=>now;
    assert.deepEqual(archive({...legacy,cycles:[],apiReads:migrated.get(key).apiReads}),checks);
    const read=migrated.get(key).apiReads[0];
    for(const bad of [{at:now+1},{shortUsed:-1},{weekUsed:101},{short:read.short+1},{week:read.week+1}])
        assert.deepEqual(archive({cycles:[],pairs:[oldPair],apiReads:[{...read,...bad}]}),[]);
    const cache={...legacy,cycles:[],apiReads:[{...read,secret:'discard'}]};
    let sanitized;
    enrich({source:'vscode',windows:[],apiPeriods:[{inferred:3,usd:77}]},
        {get:()=>cache,async update(k,b){sanitized=b;}},owner);
    assert.deepEqual(sanitized.apiReads,[read]);
    assert.ok(!('apiPeriods' in sanitized));
    const afterIdle={...priorWeek,at:now,verified:true};
    const finished={...matched,reset:now-hour,at:now-2*hour};
    const finishedPair={...oldPair,short:finished.reset/1000};
    const endedBook={cycles:[finished,afterIdle],pairs:[finishedPair]};
    assert.deepEqual(archive(endedBook),[{at:now,secondary:checks[0].secondary,previous:[finishedPair]}]);
    for(const book of [{...endedBook,pairs:[]},{...endedBook,pairs:[{...finishedPair,idle:true}]},
        {...endedBook,cycles:[afterIdle]},{...endedBook,cycles:[finished,{...afterIdle,verified:false,inferred:0}]},
        {...endedBook,cycles:[finished,{...afterIdle,reset:priorWeek.reset+1000}]}])
        assert.deepEqual(archive(book),[]);
    console.log('PASS API read pairs: same timestamp, closed 5h after idle, partitioning, weekly rollover and 30-day UTC+08 expiration');
    for(const field of ['accountId','userId','plan','index','bin'])
        assert.deepEqual(windowsQuota(local,{...onlineOwner,[field]:'other'}).previous,[]);
    const afterRestart={source:'vscode',windows:[]};
    enrich(afterRestart,local,owner);
    assert.equal(afterRestart.windows[0].inferredUsd,7);
    assert.ok(!afterRestart.windows[0].fresh);
    const withoutLive={windows:[{...row,at:now+day,reset:now+day+hour}]};
    assert.equal(calculate(withoutLive,migrated.get(key),now+day).windows[0].capacity,null);
    const staleLocal={last:{300:{...row,spent:100,priced:20,at:now+500}}};
    assert.equal(calculate({source:'vscode',windows:[matched]},staleLocal,now+1000).windows[0].spent,12);
    const adjusted={...matched,drift:2,driftUsd:1.5,unverified:3,pending:1};
    const adjustedWeek={...adjusted,minutes:10080,reset:now+4*day};
    const confirmed=calculate({source:'vscode',windows:[adjusted,adjustedWeek]},undefined,now);
    for(const s of confirmed.windows){
        assert.equal(s.unverified,3);
        assert.equal(s.pending,1);
        assert.equal(s.drift,2);
        assert.equal(s.driftUsd,1.5);
        assert.equal(s.spent,12);
        assert.equal(s.priced,36);
        assert.equal(s.confidence,'低');
    }
    const localOnly={...row,at:now+1000,remaining:33,priced:5,spent:1,paired:false};
    const weaker=calculate({source:'vscode',windows:[localOnly],prior:[localOnly]},confirmed.book,now+1000);
    assert.equal(weaker.windows[0].remaining,75);
    assert.equal(weaker.windows[0].spent,12);
    assert.equal(weaker.book.cycles.find(s=>s.minutes===300).drift,2);
    const partial=calculate({source:'vscode',windows:[{...localOnly,online:true}]},confirmed.book,now+1000);
    assert.equal(partial.windows[0].remaining,33);
    assert.equal(partial.windows[0].capacity,null);
    assert.equal(partial.windows[0].incomplete,true);
    assert.equal(partial.book.cycles.find(s=>s.minutes===300).spent,12);
    const repeat=calculate({source:'vscode',windows:[{...adjusted,spent:null,priced:0,unavailable:true}]},confirmed.book,now);
    assert.equal(repeat.windows[0].spent,12);
    assert.equal(repeat.windows[0].fromCache,true);
    const changedCycle=calculate({source:'vscode',windows:[{...localOnly,online:true,reset:now+4*hour}]},confirmed.book,now+1000);
    assert.equal(changedCycle.windows[0].spent,1);
    assert.equal(changedCycle.windows[0].capacity,100/67);
    const updated=calculate({source:'vscode',windows:[{...localOnly,online:true,paired:true}]},confirmed.book,now+1000);
    assert.equal(updated.windows[0].spent,1);
    assert.equal(updated.windows[0].drift,undefined);
    assert.equal(updated.book.cycles.find(s=>s.minutes===300).spent,1);
    console.log('PASS authenticated snapshot priority, incomplete periods, unavailable index, drift subtotals and live corrections');
    // Synthetic example: the prior short period had 3 direct calls worth $4.25
    // and 8 inferred calls. The latter are already covered in this week's data.
    const ended={...matched,reset:now-3*hour,at:now-4*hour,remaining:0,spent:16.75,
        priced:11,inferred:8,inferredUsd:12.50};
    const closed={reset:ended.reset,inferred:9,inferredUsd:13.50};
    const weekNow={...matched,minutes:10080,reset:now+5*day,remaining:75,priced:15,spent:20.75,
        inferred:15,inferredUsd:20.75,closed:[closed,closed]};
    const savedCycle={cycles:[ended],pairs:[{short:ended.reset/1000,week:weekNow.reset/1000}]};
    const apply=(changes={},book=savedCycle)=>calculate({source:'vscode',windows:[{...weekNow,...changes}]},book,now);
    const merged=apply();
    const weeklyValue=report=>report.windows.find(w=>w.minutes===10080);
    const restored=weeklyValue(merged);
    assert.equal(restored.restored,3);
    assert.equal(restored.restoredUsd,4.25);
    assert.equal(restored.priced,18);
    assert.equal(restored.spent,25);
    assert.equal(restored.capacity,100);
    assert.equal(weeklyValue(apply({},{...merged.book,pairs:savedCycle.pairs})).spent,restored.spent);
    for(const changes of [{closed:[]},{online:false},{fresh:false},{reset:weekNow.reset+1000},
        {closed:[{...closed,inferred:7}]},{closed:[{...closed,inferredUsd:12}]}])
        assert.equal(weeklyValue(apply(changes)).spent,weekNow.spent);
    for(const book of [{...savedCycle,pairs:[]},{...savedCycle,cycles:[{...ended,remaining:1}]}])
        assert.equal(weeklyValue(apply({},book)).spent,weekNow.spent);
    console.log('PASS closed 5h restoration is bounded, week-specific, idempotent and never adds inferred fees twice');
    // During an idle gap the server can return "now + 5h" every two minutes.
    // Such reads used to evict every earlier pair from the same week.
    const mem=new Map();
    const polling={get:k=>mem.get(k),async update(k,v){mem.set(k,structuredClone(v));}};
    function poll(at,short){
        Date.now=()=>at;
        enrich({source:'vscode',windows:[short,{...weekNow,at,closed:[]}]},polling,owner);
    }
    poll(ended.at,ended);
    for(let i=0;i<=100;i++){
        const at=ended.reset+i*120000;
        poll(at,{...row,at,reset:at+5*hour,remaining:100,online:true});
    }
    const seen=windowsQuota(polling,onlineOwner).previous;
    assert.ok(seen.some(p=>p.short===ended.reset/1000 && p.week===weekNow.reset/1000));
    const preserved=windowsQuota(polling,owner).apiChecks;
    assert.ok(preserved.some(c=>c.at===ended.at && c.primary?.resetsAt===ended.reset/1000));
    assert.ok(seen.length<=5);
    assert.deepEqual(windowsQuota(polling,{...onlineOwner,userId:'other'}).previous,[]);
    Date.now=()=>now;
    console.log('PASS idle polls do not evict verified pairs or mix accounts');
    const evicted={cycles:[ended],pairs:[]};
    const carryWeek={...weekNow,inferred:15,inferredUsd:20,carried:8,carriedUsd:12.50};
    const archived={cycles:[carryWeek,ended],pairs:[]};
    assert.deepEqual(archive(archived)[0].parts,[{at:ended.at,reset:ended.reset,inferred:8,inferredUsd:12.50}]);
    assert.deepEqual(archive({...archived,pairs:savedCycle.pairs})[0].parts,undefined);
    for(const cycles of [[{...carryWeek,carried:7},ended],[{...carryWeek,carriedUsd:12.51},ended],
        [carryWeek,{...ended,remaining:1}],[carryWeek,{...ended,drift:1,driftUsd:1}],
        [carryWeek,{...ended,reset:now+hour}],[carryWeek,{...ended,incomplete:true}],
        [{...carryWeek,reset:now+7*day-hour},ended],[carryWeek,ended,ended]])
        assert.deepEqual(archive({cycles,pairs:[]}),[]);
    console.log('PASS historical API blocks require matching carried counts, amount, time, exhaustion and no duplicate pairs');
    const audit={reset:ended.reset,checkedAt:ended.at,checkedWeek:weekNow.reset,checked:9,checkedUsd:13.5,
        inferred:0,inferredUsd:0};
    const recovered=apply({closed:[audit,audit]},evicted);
    const total=weeklyValue(recovered);
    assert.equal(total.spent,37.5);
    assert.equal(total.priced,26);
    assert.equal(total.inferred,23);
    assert.equal(total.inferredUsd,33.25);
    assert.equal(total.carried,8);
    assert.equal(total.carriedUsd,12.5);
    assert.equal(weeklyValue(apply({unverified:10,closed:[{...audit,overlap:9}]},evicted)).unverified,2);
    assert.equal(weeklyValue(apply({closed:[audit]},{cycles:[{...ended,drift:1,driftUsd:2}]})).spent,weekNow.spent);
    assert.equal(total.restored,3);
    assert.equal(total.confidence,'低');
    assert.equal(weeklyValue(apply({closed:[audit]},recovered.book)).spent,total.spent);
    const idle=weeklyValue(apply({closed:[audit],spent:null,priced:0,inferred:0,inferredUsd:0},evicted));
    assert.equal(idle.spent,ended.spent);
    assert.equal(idle.priced,ended.priced);
    const again=calculate({windows:[]},JSON.parse(JSON.stringify(recovered.book)),now);
    assert.equal(weeklyValue(again).carried,8);
    assert.equal(weeklyValue(again).spent,37.5);
    const lost={get:k=>k===key?evicted:undefined};
    assert.deepEqual(windowsQuota(lost,onlineOwner).ended,[{reset:ended.reset,at:ended.at}]);
    assert.deepEqual(windowsQuota(lost,onlineOwner).previous,[]);
    for(const field of ['accountId','userId','plan','index','bin'])
        assert.deepEqual(windowsQuota(lost,{...onlineOwner,[field]:'other'}).ended,[]);
    for(const bad of [{checked:7},{checkedUsd:12.49},{checkedAt:ended.at-1},{checkedWeek:weekNow.reset+1000},
        {inferred:1},{inferredUsd:0.1},{checked:Infinity},{checkedUsd:Infinity}]){
        assert.equal(weeklyValue(apply({closed:[{...audit,...bad}]},evicted)).spent,weekNow.spent);
    }
    for(const bad of [{online:false},{fresh:false},{remaining:100},{at:now-300001}])
        assert.equal(weeklyValue(apply({...bad,closed:[audit]},evicted)).spent,weekNow.spent);
    for(const bad of [{remaining:1},{inferred:0},{inferredUsd:0},{at:ended.at+1}])
        assert.equal(weeklyValue(apply({closed:[audit]},{cycles:[{...ended,...bad}]})).spent,weekNow.spent);
    const outside={...weekNow,reset:now+7*day-hour,closed:[{...audit,checkedWeek:now+7*day-hour}]};
    assert.equal(weeklyValue(apply(outside,evicted)).spent,weekNow.spent);
    const overlap={...ended,reset:ended.reset+hour,at:ended.at+hour};
    const secondAudit={...audit,reset:overlap.reset,checkedAt:overlap.at};
    assert.equal(weeklyValue(apply({closed:[secondAudit,audit]},{cycles:[ended,overlap]})).spent,total.spent);
    const isolated=calculate({source:'wsl',windows:[{...weekNow,closed:[audit]}]},evicted,now);
    assert.equal(weeklyValue(isolated).spent,weekNow.spent);
    console.log('PASS evicted pair recovery requires corroboration, caps totals and survives restart without duplication');
    Date.now=()=>now+5*day;
    assert.deepEqual(windowsQuota(local,onlineOwner).previous,[]);
    console.log('PASS Windows quota migration, inference labels, online pairing, isolation and expiration');
    console.log('PASS restart with separate Windows, Ubuntu and Debian ledgers and quotas');
}finally{Date.now=()=>realNow;}
console.log('PASS independent history: backfill, median, recalibration, reset, persistence, offline, redaction and scope isolation');
