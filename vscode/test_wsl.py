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

# Simulate Linux paths and process inputs even when the package is built on Windows.
fake_os = SimpleNamespace(path=posixpath, getenv=lambda key: "Demo", environ={"CODEX_HOME": "synthetic"})
namespace = meter.report.__globals__
with patch.object(PurePosixPath, 'resolve', lambda p: p, create=True):
    assert not meter.separate_home(PurePosixPath('/mnt/d/shared'))
    assert meter.separate_home(PurePosixPath('/home/example/.codex'))
with patch.dict(namespace, os=fake_os):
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
        assert result["prior"][0]["spent"] == 2 and len(result["historyScope"]) == 64
        assert result["daily"][0]["tokens"] == 2200
        assert result["source"] == "wsl"
        short, week = result["windows"]
        assert short["capacity"] == 8 and short["left"] == 6 and short["spent"] == 2
        assert week["capacity"] == 20 and week["left"] == 18 and week["online"]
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
