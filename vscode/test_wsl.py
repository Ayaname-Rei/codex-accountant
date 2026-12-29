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
with patch.object(Path, "read_bytes", return_value=json.dumps({"tokens": {"id_token": "x."+payload+".x"}}).encode()):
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
    return meter.parse_session(path, owner, prices)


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
        return meter.parse_session(path, owner, prices)

    replay = [meta] + [snap(i) for i in range(1, 942)]
    copied = exact('parent-r', thread_id='parent')
    own = exact('r1')
    result = read(replay + [copied, own, own, exact('r2'), exact('session2', session_id='other')])
    assert not read([meta, own, exact('foreign', account_id='other'), snap(1)])[0]
    assert not read([meta, own, exact('wrong', user_id='other-user')])[0]
    assert len(result[0]) == 2 and not result[1] and not result[2]
    assert meter.charges(result[0])['usd'] == 2
    with patch.dict(rates, fast={'input': 2, 'cached_input': 1, 'output': 4}):
        fast = event('event_msg', type='thread_settings_applied', thread_settings={'service_tier':'priority'})
        normal = event('event_msg', type='thread_settings_applied', settings={'service_tier':'standard'})
        rows = read([meta, fast, own, snap(1), normal, exact('r2')])[0]
        assert [r['usd'] for r in rows] == [2, 1]
    assert read(replay)[0] == []
    assert not read([meta, copied, snap(1)])[0]
    assert not read([meta.replace(owner[0], 'other-account'), own])[0]
    local = read([meta, own, snap(1), snap(2), exact('r2')])
    assert len(local[0]) == 2 and local[1][300][2] == 25
    main = event('session_meta', id='child', creator_account_id=owner[0], creator_user_id=owner[1],
                 cwd='/demo', model='demo')
    assert len(read([main, snap(1), own, snap(2), exact('r2')])[0]) == 2
    assert len(read([main, snap(1), snap(1), snap(2)])[0]) == 2
    if meter.zstd:
        path = Mock(suffix='.zst')
        raw = ('\n'.join([main, own, own, exact('r2')]) + '\n').encode()
        data = meter.zstd.compress(raw)
        path.open.side_effect = lambda *_: io.BytesIO(data)
        assert len(meter.parse_session(path, owner, prices)[0]) == 2
        assert not meter.parse_session(path, ('other', owner[1], 'plus'), prices)[0]
        for damaged in (data[:-1], data+data, meter.zstd.compress(raw[:-1]), b'invalid'):
            path.open.return_value = io.BytesIO(damaged)
            path.open.side_effect = None
            try:
                meter.parse_session(path, owner, prices)
                raise AssertionError('invalid archive accepted')
            except OSError:
                pass
        print('PASS WSL compressed sessions: owner, duplicate, damaged and incomplete frames')
    with patch.object(Path, 'rglob', return_value=[Path('fixture.jsonl')]), \
            patch.object(Path, 'stat', return_value=SimpleNamespace(st_mtime=1, st_ino=1, st_size=1, st_mtime_ns=1)), \
            patch.object(Path, 'is_symlink', return_value=False), patch.dict(namespace, parse_session=lambda *_: local):
        merged, _, _, _ = meter.records(home, owner, prices, 0)
        assert len(merged) == 2
        assert 'r1' not in json.dumps(meter.period(merged))
    print('PASS WSL fork replay, owner filtering, explicit usage, duplicate responses and legacy snapshots')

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

price_edges()
with patch.object(PurePosixPath, 'resolve', lambda p: p, create=True):
    assert not meter.separate_home(PurePosixPath('/mnt/d/shared'))
    assert meter.separate_home(PurePosixPath('/home/example/.codex'))
with patch.dict(namespace, os=fake_os):
    fork_cases()
    assert not parse("other", owner[1])[0] and not parse(owner[0], "other")[0]
    assert parse(None, None)[3] == 1
    assert not parse(*owner[:2], 'pro')[1]
    calls, limits, gaps, unknown = parse(*owner)
    assert not gaps and not unknown and len(calls) == 1 and calls[0]["usd"] == 1
    calls.append(dict(calls[0], cwd="/other"))
    live = {10080: (now, now+3600000, 10)}
    with patch.dict(namespace, identity=lambda _: (owner, label), records=lambda *_: (calls, limits, 0, 0)):
        result = meter.report(home, prices, ["/demo"], now, live, owner)
        assert result["periods"][0]["tokens"] == 1100
        assert len(result['days']) == 30 and sum(d['tokens'] for d in result['days']) == 1100
        midnight = (now + meter.ZONE) // meter.DAY * meter.DAY - meter.ZONE
        offsets = [0, 6, 7, 29]
        dated = [dict(calls[0], at=midnight - n*meter.DAY) for n in offsets]
        with patch.dict(namespace, records=lambda *_: (dated, {}, 0, 0)):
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
        assert meter.report(home, prices, [], now, live, ("other", "user")).get("error")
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
print("PASS WSL: account isolation, duplicate usage, workspace scope, quota estimates and offline fallback")
