"""Exercise the shipped reader using synthetic inputs, without launching Codex."""
import base64
import io
import json
import posixpath
import runpy
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
from types import SimpleNamespace
from unittest.mock import Mock, patch

meter = SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("wsl_meter.py"))))
now = 1797300000000
owner = ("demo-account-123456", "demo-user", "plus")
rates = {"standard": {"input": 1, "cached_input": .5, "output": 2}}
prices = {"unit_tokens": 1000, "long_context_threshold": 272000, "models": {"demo": rates}}
claims = {"email": "example@example.invalid", "https://api.openai.com/auth":
          {"chatgpt_account_id": owner[0], "chatgpt_user_id": owner[1], "chatgpt_plan_type": "plus"}}
payload = base64.urlsafe_b64encode(json.dumps(claims).encode()).decode()
home = Path("synthetic")
with patch.dict(meter.identity.__globals__, linux_path=lambda _: True), \
        patch.object(Path, "read_bytes", return_value=json.dumps({"tokens": {"id_token": "x."+payload+".x"}}).encode()):
    account, label = meter.identity(home)
    assert account == owner and owner[0] not in label and claims["email"] not in label

def event(kind, **data):
    return json.dumps(dict(type=kind, payload=data,
                           timestamp=datetime.fromtimestamp(now / 1000, timezone.utc).isoformat()))

def parse(account, user, plan='plus'):
    meta = event("session_meta", creator_account_id=account, creator_user_id=user, cwd="/demo")
    usage = dict(input_tokens=1000, cached_input_tokens=400, output_tokens=100)
    bill = event("event_msg", type="token_count",
                 info=dict(last_token_usage=usage, total_token_usage=dict(total_tokens=1100)),
                 rate_limits=dict(plan_type=plan, primary=dict(window_minutes=300, used_percent=25, resets_at=now//1000+600)))
    lines = [meta, event("turn_context", model="demo"), bill, bill]
    path = Mock()
    path.open.return_value = io.BytesIO("\n".join(lines).encode())
    return meter.parse_session(path, prices)


def fork_cases():
    meta = event('session_meta', id='child', session_id='session', creator_account_id=owner[0],
                 creator_user_id=owner[1], cwd='/demo', forked_from_id='parent', model='demo')
    usage = dict(input_tokens=1000, cached_input_tokens=400, output_tokens=100)
    def snap(i):
        return event('event_msg', type='token_count',
                     info=dict(last_token_usage=usage, total_token_usage=dict(total_tokens=1100*i)),
                     rate_limits=dict(plan_type='plus', primary=dict(window_minutes=300,
                                      used_percent=25, resets_at=now//1000+600)))

    def exact(response, **kw):
        fields = dict(thread_id='child', session_id='session', response_id=response, usage=usage)
        return event('token_usage_record', **dict(fields, **kw))

    def read(lines):
        path = Mock()
        path.open.return_value = io.BytesIO('\n'.join(lines).encode())
        return meter.parse_session(path, prices)

    replay = [meta] + [snap(i) for i in range(1, 942)]
    copied = exact('parent-r', thread_id='parent')
    own = exact('r1')
    child = event('session_meta', id='child', session_id='session', creator_account_id=owner[0],
                  creator_user_id=owner[1], cwd='/demo', forked_from_id='parent', parent_thread_id='parent',
                  source={'subagent': {'thread_spawn': {'parent_thread_id': 'parent'}}}, model='demo')
    parent = event('session_meta', id='parent', creator_account_id='old', creator_user_id='old-user')
    replayed = exact('copied', thread_id='parent', account_id='old')
    spawned = read([child, parent, replayed, snap(1), own, own])
    assert len(spawned[0]) == 1 and spawned[3] == owner[:2] and not spawned[1]
    for unsafe in [[meta, parent, own], [child, parent.replace('parent', 'wrong'), own],
                   [child, own, parent], [child, parent, exact('bad', user_id='old-user')]]:
        assert read(unsafe)[3] is None
    print('PASS WSL child owner preserved only for declared parent replay before first child response')
    result = read(replay + [copied, own, own, exact('r2'), exact('session2', session_id='other')])
    for bad in [exact('foreign', account_id='other'), exact('wrong', user_id='other-user'),
                exact('conflict', usage=dict(usage, user_id='other-user'))]:
        mixed = read([meta, own, bad, snap(1)])
        assert len(mixed[0]) == 2 and mixed[3] is None
    assert len(result[0]) == 2 and not result[1] and not result[2]
    assert meter.charges(result[0])['usd'] == 2
    with patch.dict(rates, fast={'input': 2, 'cached_input': 1, 'output': 4}):
        fast = event('event_msg', type='thread_settings_applied', thread_settings={'service_tier':'priority'})
        normal = event('event_msg', type='thread_settings_applied', settings={'service_tier':'standard'})
        rows = read([meta, fast, own, snap(1), normal, exact('r2')])[0]
        assert [r['usd'] for r in rows] == [2, 1]
    assert read(replay)[0] == []
    assert not read([meta, copied, snap(1)])[0]
    assert len(read([meta.replace(owner[0], 'other-account'), own])[0]) == 1
    local = read([meta, own, snap(1), snap(2), exact('r2')])
    assert len(local[0]) == 2 and local[1]['plus', 300][2] == 25
    main = event('session_meta', id='child', creator_account_id=owner[0], creator_user_id=owner[1],
                 cwd='/demo', model='demo')
    assert len(read([main, snap(1), own, snap(2), exact('r2')])[0]) == 2
    assert len(read([main, snap(1), snap(1), snap(2)])[0]) == 2
    if meter.zstd:
        path = Mock(suffix='.zst')
        raw = ('\n'.join([main, own, own, exact('r2')]) + '\n').encode()
        data = meter.zstd.compress(raw)
        path.open.side_effect = lambda *_: io.BytesIO(data)
        parsed = meter.parse_session(path, prices)
        assert len(parsed[0]) == 2 and parsed[3] == owner[:2]
        for damaged in (data[:-1], data+data, meter.zstd.compress(raw[:-1]), b'invalid'):
            path.open.return_value = io.BytesIO(damaged)
            path.open.side_effect = None
            try:
                meter.parse_session(path, prices)
                raise AssertionError('invalid archive accepted')
            except OSError:
                pass
        print('PASS WSL compressed sessions: owner, duplicate, damaged and incomplete frames')
    with patch.object(Path, 'rglob', return_value=[Path('fixture.jsonl')]), \
            patch.object(Path, 'stat', return_value=SimpleNamespace(st_mtime=1, st_ino=1, st_size=1, st_mtime_ns=1)), \
            patch.object(Path, 'is_symlink', return_value=False), patch.dict(namespace, parse_session=lambda *_: local):
        merged, _, _, owned = meter.records(home, owner, prices, 0)
        assert len(merged) == len(owned) == 2
        merged, windows, _, owned = meter.records(home, ('other', owner[1], 'plus'), prices, 0)
        assert len(merged) == 2 and not owned and not windows
        assert 'r1' not in json.dumps(meter.period(merged))
    print('PASS WSL fork replay, quota isolation, explicit usage, duplicate responses and legacy snapshots')

# Simulate Linux paths and process inputs even when the package is built on Windows.
fake_os = SimpleNamespace(path=posixpath, getenv=lambda key: "Demo", environ={"CODEX_HOME": "synthetic"})
namespace = meter.report.__globals__
def price_edges():
    def price(rate, cached=0, writes=0, long_context=False, inp=1000):
        table = dict(prices, models={'demo': {'standard': rate, 'long_context': long_context}})
        return meter.cost(table, 'demo', 'default', inp, cached, writes, 100)
    rate = dict(input=1, output=2)
    assert price(rate) == 1.2
    assert price(rate, cached=400) is None
    assert price(rate, writes=100) is None
    assert price(dict(rate, cached_input=0, cache_write=0), cached=400, writes=100) == .7
    assert price(rate, long_context=True, inp=272001) is None
    assert price(rate, long_context=True, inp=272000) == 272.2
    assert price(dict(rate, long=dict(input=2, output=3)), long_context=True, inp=272001) == 544.302
    assert meter.usage_row(dict(input_tokens=1000, output_tokens=100), now, '/demo', 'demo', None, prices)['usd'] is None
    print("PASS WSL pricing: missing cache and long-context rates, zero rates and threshold")

def aggregate_cases():
    # Read the actual parser and directory cache. Switch accounts without
    # reopening the files, then add distinct events and refresh twice.
    midnight = (now + meter.ZONE) // meter.DAY * meter.DAY - meter.ZONE
    second = ('demo-b', 'user-b', 'pro')
    fixtures = {}
    def add(days, response, who, dollars, folder='/demo'):
        key = 'rollout-' + str(len(fixtures)) + '.jsonl'
        at = datetime.fromtimestamp((midnight - days*meter.DAY) / 1000, timezone.utc).isoformat()
        meta = event('session_meta', id=key, cwd=folder, model='demo',
                     creator_account_id=who[0] if who else None, creator_user_id=who[1] if who else None)
        msg = dict(type='token_usage_record', timestamp=at, payload=dict(
            thread_id=key, response_id=response, usage=dict(
                input_tokens=dollars*1000, cached_input_tokens=0, output_tokens=0)))
        fixtures[home / ('archived_sessions' if days else 'sessions') / key] = (
            meta+'\n'+json.dumps(msg)+'\n').encode()
    add(0, 'r0', owner, 100)
    add(6, 'r6', owner, 20)
    add(7, 'r7', second, 30)
    add(29, 'r29', None, 40)
    add(30, 'r30', owner, 50)
    add(7, 'r7', owner, 30)
    def scan(who, folders=None):
        with patch.dict(namespace, login=lambda _: (who, 'masked' if who else None)):
            result = meter.report(home, prices, folders or [], now,
                                  {10080: (now, now+3600000, 25)}, who)
            assert not result['gaps'] and result['aggregate']
            assert not any(s in json.dumps(result) for s in (owner[0], second[0], '/demo', 'rollout-', 'r29'))
            return result
    opened = []
    def read(path, mode):
        opened.append(path)
        return io.BytesIO(fixtures[path])
    def totals(result):
        return [p['usd'] for p in result['periods']]
    with patch.object(Path, 'rglob', lambda root, _: [p for p in fixtures if p.parent == root]), \
            patch.object(Path, 'stat', return_value=SimpleNamespace(st_mtime=now/1000, st_ino=1, st_size=1, st_mtime_ns=1)), \
            patch.object(Path, 'open', read), patch.object(Path, 'is_symlink', return_value=False):
        a, b, offline = scan(owner), scan(second), scan(None)
        assert a['usageScope'] == b['usageScope'] == offline['usageScope']
        assert a['historyScope'] != b['historyScope'] and offline['historyScope'] is None
        for r in [a, b, offline]:
            assert totals(r) == [100, 120, 190] and [v['count'] for v in r['periods']] == [1, 2, 4]
        assert not offline['windows'] and a['windows'][0]['spent'] == 120 and not b['windows'][0]['spent']
        assert len(opened) == 6
        add(0, 'r1', second, 7, '/other')
        add(2, 'r2', None, 3, '/other')
        assert totals(scan(second)) == totals(scan(owner)) == [107, 130, 200]
        project = scan(second, ['/demo'])
        assert totals(project) == [100, 120, 190] and project['windows'][0]['spent'] == 7
        assert len(opened) == 8
    print('PASS WSL all accounts: same source after logout, cached refresh, duplicate, quota, workspace and day boundaries')


def quota_switch_cases():
    second = ('other-account', 'another-user', 'plus')
    short, week = now + 2*3600000, now + 4*meter.DAY
    live = {300: (now, short, 45), 10080: (now, week, 7)}
    usage = dict(input_tokens=1000, cached_input_tokens=400, output_tokens=100)
    def line(kind, at, **data):
        return json.dumps(dict(type=kind, payload=data,
                               timestamp=datetime.fromtimestamp(at/1000, timezone.utc).isoformat()))
    def response(i, delta=0, turn='turn', stamp=now-30000, pct=None, end=short):
        at = stamp+i*1000
        record = line('token_usage_record', at, response_id='r'+str(i), session_id='private-session',
                      thread_id='private-thread', turn_id=turn, usage=usage, model='demo')
        rate = dict(plan_type='plus', limit_id='codex',
                    primary=dict(window_minutes=300, used_percent=40+i if pct is None else pct, resets_at=end//1000+delta),
                    secondary=dict(window_minutes=10080, used_percent=6, resets_at=week//1000+delta))
        snap = line('event_msg', at+500, type='token_count', info=dict(last_token_usage=usage), rate_limits=rate)
        return [record, snap]

    meta = event('session_meta', id='private-thread', session_id='private-session', cwd='/demo',
                 creator_account_id=second[0], creator_user_id=second[1])
    auto = dict(at=now-5000, cwd='/other', model='codex-auto-review', tokens=15,
                input=10, cached=0, output=5, usd=None)
    def scan(lines, active=live, previous=(), who=owner, direct=False, folders=()):
        f = Mock()
        f.open.return_value = io.BytesIO(('\n'.join([meta]+lines)+'\n').encode())
        calls, _, gaps, _ = meter.parse_session(f, prices)
        assert not gaps
        # Reproduce a quota book with only unpriced review requests.
        own = [auto] * 36
        if direct:
            own.append(calls[0])
        with patch.dict(namespace, login=lambda _: (who, 'masked'),
                        records=lambda *_: (calls+([auto]*36), {}, 0, own)):
            result = meter.report(home, prices, folders, now, active, owner, lambda _: previous)
        for secret in ['private-thread', 'private-session', '/demo', 'other-account', '_proof']:
            assert secret not in json.dumps(result)
        return result

    first = response(0)
    def weekly(i, delta=0, turn='turn', used=6):
        record, snap = response(i, delta, turn)
        obj = json.loads(snap)
        rate = obj['payload']['rate_limits']
        rate['primary'] = rate.pop('secondary')
        rate['primary']['used_percent'] = used
        rate['secondary'] = None
        return [record, json.dumps(obj)]

    slot = dict(windowDurationMins=10080, resetsAt=week//1000, usedPercent=7)
    single = meter.online_windows(dict(primary=slot, secondary=None), now)
    assert single == meter.online_windows(dict(secondary=slot), now) == {10080: live[10080]}
    for bad in [dict(primary=slot, secondary=v) for v in [slot, {}, dict(windowDurationMins=300, usedPercent=999)]] + [
            dict(primary=dict(slot, usedPercent=v)) for v in [True, '5', -1, 101, float('nan'), float('inf')]] + [
            dict(primary=dict(slot, resetsAt=v)) for v in [True, -1, 1.5, now//1000, now//1000+604801]]:
        try:
            meter.online_windows(bad, now)
            raise AssertionError('accepted invalid window')
        except ValueError:
            pass
    series = weekly(0) + weekly(1, 1) + weekly(2) + weekly(2) + weekly(3, 3)
    one = scan(series, single)
    card, = one['windows']
    assert card['weeklyOnly'] and not card['paired'] and card['drift'] == 1
    assert card['spent'] == card['priced'] == card['inferred'] == 3 and card['unverified'] == 1
    assert card['reviews'] == 36 and one['periods'][0]['usd'] == 4
    assert scan(series, single, folders=['/other'])['windows'] == [card]
    assert scan(weekly(0), single, direct=True)['windows'][0]['inferred'] == 0
    assert not scan(weekly(0), single, who=second)['windows']
    assert not any(w['priced'] for w in scan(weekly(0), live)['windows'])
    assert not scan(weekly(0), {10080:(now-300001, week, 7)})['windows'][0]['priced']
    assert not scan(weekly(0), {10080:(now, week, 0)})['windows'][0]['priced']
    for lines in [first, weekly(0, 1), weekly(0, used=8), weekly(0, used=0),
                  [weekly(0)[0], weekly(0)[1].replace('plus', 'other')],
                  [weekly(0)[0], weekly(0)[1].replace('"secondary": null', '"secondary": {}')],
                  [weekly(0)[0], weekly(0)[1].replace('"info":', '"account_id":"other","info":')]]:
        assert not scan(lines, single)['windows'][0]['priced']
    for middle in [weekly(1, 1, 'other'), weekly(1, 1, used=4)]:
        assert scan(weekly(0)+middle+weekly(2), single)['windows'][0]['priced'] == 2
    print('PASS WSL weekly-only: shape, drift, owner, conflicts, duplicate, freshness and ledger isolation')
    full = first + response(1, 1) + response(2) + response(2)
    result = scan(full)
    assert result['periods'][0]['usd'] == 3 and result['daily'][0]['count'] == 39
    for w, used in zip(result['windows'], (45, 7)):
        assert w['inferred'] == w['priced'] == 3 and w['spent'] == 3 and w['drift'] == 1
        assert w['reviews'] == w['missing'] == 36 and w['inferredUsd'] == 3
        assert abs(w['capacity'] - 300/used) < 1e-9 and abs(w['left']-(300/used-3)) < 1e-9
    assert scan(full, folders=['/other'])['windows'] == result['windows']
    overlap = scan(first+response(1)+response(2), direct=True)
    assert overlap['windows'][0]['spent'] == 3 and overlap['windows'][0]['inferred'] == 2
    returned = scan(response(0, 10), direct=True)
    assert returned['periods'][0]['usd'] == 1 and all(not w['priced'] for w in returned['windows'])
    assert not scan(full, who=second)['windows']
    for bad in [response(0, 1), response(0, 2), response(0, pct=50),
                [first[0], first[1].replace('1000,', '1001,')],
                [first[0], first[1].replace('plus', 'pro')],
                [first[0], first[1].replace('codex', 'other')],
                [first[0], event('compacted'), first[1]],
                [first[0], event('event_msg', type='task_complete'), first[1]],
                [first[0], event('turn_context', turn_id='other'), first[1]],
                [first[0], first[1].replace('"info":', '"account_id":"other", "info":')],
                [first[0], first[1].replace('"info":', '"turn_id":"other", "info":')],
                [first[0].replace('"usage":', '"user_id":"other", "usage":'),first[1]],
                [first[0], first[1].replace(str(week//1000),str(week//1000+1))],
                [first[0], first[1].replace(str(short//1000),str(short//1000+1))]]:
        assert all(w['capacity'] is None and not w['priced'] for w in scan(bad)['windows'])
    for active in [{300: live[300]}, {10080: live[10080]},
                   {300: (now-29999, short, 45), 10080: (now-29999, week, 7)},
                   {300: (now-300001, short, 45), 10080: (now-300001, week, 7)},
                   {300: (now-1, short, 45), 10080: live[10080]}]:
        assert not any(w['inferred'] for w in scan(first, active)['windows'])
    for middle in [response(1, 1, turn='other'), response(1, 1, pct=39), response(1, 2)]:
        assert scan(first+middle+response(2))['windows'][0]['inferred'] == 2
    assert scan(first+response(1, 1))['windows'][0]['inferred'] == 1
    ended = short-18000000
    old = response(3, stamp=ended-60000, end=ended)
    assert [w['inferred'] for w in scan(old+first)['windows']] == [1,1]
    pairs = [dict(short=ended//1000, week=week//1000)]
    assert [w['inferred'] for w in scan(old+first, previous=pairs)['windows']] == [1,2]
    assert [w['inferred'] for w in scan(old+first, previous=pairs*2)['windows']] == [1,2]
    print('PASS WSL resumed quota: paired usage, drift, prior short period, duplicate, workspace, stale and conflict checks')

    for direct, resumed, used, total, left in [(10,5,50,30,15), (10,10,40,50,30),
                                               (10,5,0,None,None), (0,0,50,None,None)]:
        point = meter.quota([dict(auto,usd=direct)],300,(now,short,used),now,
                            verified={'response':(dict(auto,usd=resumed),short,False)})
        assert point['capacity'] == total and point['left'] == left
    print('PASS WSL direct + inferred arithmetic, zero percent and missing amount')

price_edges()
with patch.object(PurePosixPath, 'resolve', lambda p: p, create=True):
    assert not meter.separate_home(PurePosixPath('/mnt/d/shared'))
    assert meter.separate_home(PurePosixPath('/home/example/.codex'))
with patch.dict(namespace, os=fake_os):
    fork_cases()
    aggregate_cases()
    quota_switch_cases()
    assert parse("other", owner[1])[0] and parse(owner[0], "other")[0]
    assert parse(None, None)[0] and parse(None, None)[3] is None
    calls, samples, gaps, creator = parse(*owner)
    limits = {300: samples['plus', 300], (300, now+600000): samples['plus', 300, now+600000]}
    assert not gaps and creator == owner[:2] and len(calls) == 1 and calls[0]["usd"] == 1
    calls.append(dict(calls[0], cwd="/other"))
    live = {10080: (now, now+3600000, 10)}
    with patch.dict(namespace, identity=lambda _: (owner, label), records=lambda *_: (calls, limits, 0, calls)):
        result = meter.report(home, prices, ["/demo"], now, live, owner)
        assert result["periods"][0]["tokens"] == 1100
        assert len(result['days']) == 30 and sum(d['tokens'] for d in result['days']) == 1100
        midnight = (now + meter.ZONE) // meter.DAY * meter.DAY - meter.ZONE
        offsets = [0, 6, 7, 29]
        dated = [dict(calls[0], at=midnight - n*meter.DAY) for n in offsets]
        with patch.dict(namespace, records=lambda *_: (dated, {}, 0, dated)):
            ranges = meter.report(home, prices, [], now, None, owner)
            assert [v['count'] for v in ranges['periods']] == [1, 2, 4]
            for n, value in zip((1, 7, 30), ranges['periods']):
                assert sum(d['tokens'] for d in ranges['days'][-n:]) == value['tokens']
        assert result["prior"][0]["spent"] == 2 and len(result["historyScope"]) == 64
        assert result["daily"][0]["tokens"] == 2200
        assert result["source"] == "wsl"
        short, week = result["windows"]
        assert short["capacity"] == 8 and short["left"] == 6 and short["spent"] == 2
        assert week["capacity"] == 20 and week["left"] == 18 and week["online"]
        latest = meter.report(home, prices, [], now, {300: (now-500, now+3600000, 13)}, owner)
        assert latest['windows'][0]['online'] and latest['windows'][0]['remaining'] == 87
        stale = meter.report(home, prices, [], now, {300: (now-300001, now+3600000, 13)}, owner)
        assert not stale['windows'][0]['online'] and stale['windows'][0]['remaining'] == 75
        expired = meter.report(home, prices, [], now, {300: (now-500, now-100, 13)}, owner)
        assert not expired['windows'][0]['online']
        calls.append(dict(calls[0], at=now+1000))
        filtered = meter.report(home, prices, [], now, live, owner)
        assert filtered['periods'][0]['count'] == 2 and filtered['daily'][0]['count'] == 2
        calls.pop()
        switched = meter.report(home, prices, [], now, live, ("other", "user"))
        assert len(switched["windows"]) == 1 and not switched["windows"][0]["online"]
        assert switched["periods"][0]["usd"] == 2
        assert not meter.quota(calls, 300, limits[300], now+300001)["fresh"]
        assert meter.quota(calls, 300, (now, now+60000, 0), now)["capacity"] is None
        assert owner[0] not in json.dumps(result) and "/demo" not in json.dumps(result)

        requests = [prices, {"folders": [], "quotaSeconds": 0},
                    {"folders": [], "quotaSeconds": 0, "forceQuota": True},
                    {"folders": [], "quotaSeconds": 120, "scheduled": True}]
        stdin = SimpleNamespace(buffer=io.BytesIO("\n".join(map(json.dumps, requests)).encode()))
        output = io.StringIO()
        fetch = Mock(side_effect=[live, OSError()])
        with patch.dict(namespace, sys=SimpleNamespace(stdin=stdin), time=SimpleNamespace(time=lambda: now/1000),
                        separate_home=lambda _: True, fetch_limits=fetch), patch("sys.stdout", output):
            meter.main()
        rows = [json.loads(line) for line in output.getvalue().splitlines()]
        assert fetch.call_count == 2 and len(rows) == 5 and rows[1]["updating"]
        assert rows[-1]["quotaFailed"] and rows[-1]["windows"][1]["left"] == 18
        pair = {300: (now, now+600000, 25), 10080: (now, now+3600000, 10)}
        requests = [prices, {"folders": [], "history": True, "forceQuota": True}, [],
                    {"folders": [], "history": True}, []]
        stdin = SimpleNamespace(buffer=io.BytesIO("\n".join(map(json.dumps, requests)).encode()))
        output = io.StringIO()
        with patch.dict(namespace, sys=SimpleNamespace(stdin=stdin), time=SimpleNamespace(time=lambda: now/1000),
                        separate_home=lambda _: True, fetch_limits=lambda *_: pair), patch("sys.stdout", output):
            meter.main()
        rows = [json.loads(line) for line in output.getvalue().splitlines()]
        assert len(rows) == 5 and rows[1] == rows[3] == {'quotaScope': result['historyScope']}
        assert all(r['windows'][0]['paired'] for r in (rows[2], rows[4]))
        assert rows[2]['windows'] == rows[4]['windows']
        print('PASS WSL private history lookup on manual query and cached refresh')
print("PASS WSL: account isolation, duplicate usage, workspace scope, quota estimates and offline fallback")
