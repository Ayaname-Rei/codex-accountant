"""Read Codex usage in the current WSL distribution. Only summaries go to VS Code."""
import base64
import hashlib
import io
import json
import os
import signal
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

try:
    from compression import zstd
except ImportError:
    zstd = None

DAY = 86400000
ZONE = 8 * 3600000
CACHE = {}


def separate_home(home):
    # Workspace paths may be on a Windows drive. Never import a mounted Windows ledger.
    for root in (home, home / 'sessions', home / 'archived_sessions', home / 'auth.json'):
        resolved = root.resolve()
        parts = resolved.parts
        if not root.is_absolute() or (len(parts) >= 3 and parts[1] == 'mnt'
                                      and len(parts[2]) == 1 and parts[2].isalpha()):
            return False
    return True


def identity(home):
    auth = json.loads((home / 'auth.json').read_bytes())
    tokens = auth.get('tokens') or {}
    payload = tokens['id_token'].split('.')[1]
    claims = json.loads(base64.urlsafe_b64decode(payload + '==='))
    profile = claims['https://api.openai.com/auth']
    account = tokens.get('account_id') or profile['chatgpt_account_id']
    user = profile.get('chatgpt_user_id') or profile.get('user_id')
    if not account or not user:
        raise ValueError('missing account')
    email = claims.get('email') or ''
    name, _, domain = email.partition('@')
    display = (name[:2] + '***@' + domain + ' · ' if domain else '') + '账户尾号 ' + account[-6:]
    if profile.get('chatgpt_plan_type'):
        display += ' · ' + profile['chatgpt_plan_type'].upper()
    return (account, user, (profile.get('chatgpt_plan_type') or '').lower()), display


def cost(prices, model, tier, inp, cached, writes, out):
    rates = prices['models'].get(model, {})
    tier = {'priority': 'fast', 'default': 'standard', 'auto': 'standard'}.get(tier, tier)
    rate = rates.get(tier or 'standard')
    if not rate or inp + out == 0:
        return None
    if inp > prices['long_context_threshold'] and rates.get('long_context'):
        rate = rate.get('long')
    # Match the Windows meter. A missing price is different from a zero price.
    if (not rate or rate.get('input') is None or rate.get('output') is None
            or (cached and rate.get('cached_input') is None) or (writes and rate.get('cache_write') is None)):
        return None
    return ((inp - cached - writes) * rate['input'] + cached * (rate.get('cached_input') or 0)
            + writes * (rate.get('cache_write') or 0) + out * rate['output']) / prices['unit_tokens']


def usage_row(usage, at, cwd, model, tier, prices):
    inp, out = usage['input_tokens'], usage['output_tokens']
    cached = usage.get('cached_input_tokens', 0)
    writes = usage.get('cache_write_input_tokens', 0)
    count = usage.get('total_tokens', inp + out)
    if not all(type(v) is int and 0 <= v <= 100_000_000_000 for v in (inp, out, cached, writes, count)):
        raise ValueError('invalid token count')
    if count == 0 or inp + out == 0 or cached + writes > inp:
        raise ValueError('invalid token split')
    usd = cost(prices, model, tier, inp, cached, writes, out) if 'cached_input_tokens' in usage else None
    return dict(at=at, cwd=cwd, model=model, tokens=count, input=inp, cached=cached, output=out, usd=usd)


def session_stream(path):
    if path.suffix != '.zst':
        return path.open('rb')
    if not zstd:
        raise OSError('no native archive reader')
    with path.open('rb') as source:
        raw = source.read(32 * 1024**2 + 1)
    if len(raw) > 32 * 1024**2:
        raise OSError('large archive')
    try:
        decoder = zstd.ZstdDecompressor(options={zstd.DecompressionParameter.window_log_max: 27})
        data = decoder.decompress(raw, max_length=128 * 1024**2 + 1)
    except zstd.ZstdError as exc:
        raise OSError('invalid archive') from exc
    if not decoder.eof or decoder.unused_data or len(data) > 128 * 1024**2 or not data.endswith(b'\n'):
        raise OSError('incomplete archive')
    return io.BytesIO(data)


def parse_session(path, owner, prices):
    calls, exact, limits = [], [], {}
    thread = session = None
    fork = has_explicit = False
    seen = set()
    model, tier, cwd, previous = '未知', None, None, None
    gaps = 0
    start_ordinal = 0
    with session_stream(path) as stream:
        for ordinal, raw in enumerate(stream):
            # Subagent files may begin with a copy of their parent's token counters.
            if ordinal < start_ordinal:
                continue
            # Skip messages, generated text and tool results.
            if not any(key in raw[:160] for key in (b'"session_meta"', b'"turn_context"', b'"event_msg"', b'"token_usage_record"')):
                continue
            if b'"event_msg"' in raw[:100] and not any(
                    key in raw[:300] for key in (b'"token_count"', b'"thread_settings_applied"')):
                continue
            try:
                event = json.loads(raw)
                kind, data = event['type'], event['payload']
                if cwd is None and (ordinal != 0 or kind != 'session_meta'):
                    return [], {}, 0, 1
                if kind != 'session_meta' and any(data.get(k) and data[k] != owner[i] for k, i in (
                        ('account_id', 0), ('chatgpt_account_id', 0), ('creator_account_id', 0),
                        ('user_id', 1), ('creator_user_id', 1))):
                    # The surrounding snapshots do not prove ownership after an identity conflict.
                    return [], {}, 0, 1
                if kind == 'session_meta':
                    ids = data.get('creator_account_id'), data.get('creator_user_id')
                    if not all(ids):
                        return [], {}, 0, 1
                    if ids != owner[:2]:
                        return [], {}, 0, 0
                    if cwd is not None:
                        continue
                    thread, session = data.get('id'), data.get('session_id')
                    fork = bool(data.get('forked_from_id') or data.get('parent_thread_id'))
                    start_ordinal = int(data.get('subagent_history_start_ordinal') or 0)
                    cwd = os.path.normpath(data['cwd'])
                    model = data.get('model') or model
                elif kind == 'event_msg' and data.get('type') == 'thread_settings_applied':
                    settings = data.get('thread_settings') or data.get('settings') or {}
                    tier = data.get('service_tier', settings.get('service_tier', tier))
                    model = settings.get('model') or model
                elif kind == 'turn_context':
                    model = data.get('model') or model
                    tier = data.get('service_tier') or tier
                elif kind == 'token_usage_record':
                    has_explicit = True
                    if not thread or data.get('thread_id') != thread:
                        continue
                    if session and data.get('session_id') and data['session_id'] != session:
                        continue
                    response = data.get('response_id')
                    if not isinstance(response, str) or not response:
                        gaps += 1
                        continue
                    if response in seen:
                        continue
                    at = int(datetime.fromisoformat(event['timestamp'].replace('Z', '+00:00')).timestamp() * 1000)
                    row = usage_row(data['usage'], at, cwd, data.get('model') or model,
                                    data.get('service_tier') or tier, prices)
                    seen.add(response)
                    row['_response'] = response
                    exact.append(row)
                elif kind == 'event_msg' and data.get('type') == 'token_count' and cwd:
                    # A fork may replay thousands of parent snapshots with new timestamps.
                    # Without a boundary, only trust quota after the first owned response.
                    if fork and not start_ordinal and not exact:
                        continue
                    at = int(datetime.fromisoformat(event['timestamp'].replace('Z', '+00:00')).timestamp() * 1000)
                    rate = data.get('rate_limits') or {}
                    plan = (rate.get('plan_type') or '').lower()
                    if rate.get('limit_id') in (None, 'codex') and (not plan or not owner[2] or plan == owner[2]):
                        for window in (rate.get('primary'), rate.get('secondary')):
                            if not window:
                                continue
                            minutes = window.get('window_minutes') or window.get('window_duration_mins')
                            if minutes not in (300, 10080):
                                continue
                            if window.get('resets_at') and window.get('used_percent') is not None:
                                reset, used = int(window['resets_at']) * 1000, float(window['used_percent'])
                                if not (reset - minutes*60000 <= at < reset and 0 <= used <= 100):
                                    continue
                                for key in ([minutes, (minutes, reset)] if plan and plan == owner[2] else [minutes]):
                                    if key not in limits or at >= limits[key][0]:
                                        limits[key] = (at, reset, used)
                    info = data.get('info') or {}
                    last = info.get('last_token_usage')
                    total = (info.get('total_token_usage') or {}).get('total_tokens')
                    # A quota update often repeats the preceding usage snapshot.
                    if has_explicit or not last or (total is not None and total == previous):
                        continue
                    previous = total
                    calls.append(usage_row(last, at, cwd, model, tier, prices))
            except (ValueError, KeyError, AttributeError, TypeError, OverflowError):
                gaps += 1
                if cwd is None:
                    break
    return exact if has_explicit else calls, limits, gaps, int(cwd is None)


def records(home, owner, prices, start):
    calls, limits, live = [], {}, set()
    seen = set()
    gaps = unknown = 0
    for folder in ('sessions', 'archived_sessions'):
        for path in (home / folder).rglob('rollout-*.jsonl*'):
            try:
                stat = path.stat()
                if stat.st_mtime * 1000 < start or path.is_symlink():
                    continue
                if path.name.endswith('.jsonl.zst'):
                    if path.with_suffix('').exists():
                        continue
                elif path.suffix != '.jsonl':
                    gaps += 1
                    continue
                live.add(path)
                key = (owner, stat.st_ino, stat.st_size, stat.st_mtime_ns)
                # Never cache a file that is still being written in this clock tick.
                if path not in CACHE or CACHE[path][0] != key or time.time_ns() - stat.st_mtime_ns < 1_000_000_000:
                    CACHE[path] = key, parse_session(path, owner, prices)
                items, windows, missing, unattributed = CACHE[path][1]
                gaps += missing
                unknown += unattributed
                for c in items:
                    if c['at'] < start:
                        continue
                    response = c.get('_response')
                    if response:
                        if response in seen:
                            continue
                        seen.add(response)
                    calls.append(c)
                for minutes, snapshot in windows.items():
                    if minutes not in limits or snapshot[0] > limits[minutes][0]:
                        limits[minutes] = snapshot
            except OSError:
                gaps += 1
    for path in CACHE.keys() - live:
        del CACHE[path]
    return sorted(calls, key=lambda c: c['at'], reverse=True), limits, gaps, unknown


def charges(calls):
    amounts = [c['usd'] for c in calls if c['usd'] is not None]
    return dict(tokens=sum(c['tokens'] for c in calls), count=len(calls),
                priced=len(amounts), usd=sum(amounts) if amounts or not calls else None)


def period(calls):
    summary = charges(calls)
    for key in ('input', 'cached', 'output'):
        summary[key] = sum(c[key] for c in calls)
    groups = {}
    for c in calls:
        groups.setdefault(c['model'], []).append(c)
    summary['models'] = sorted([dict(name=name, **charges(group)) for name, group in groups.items()],
                               key=lambda m: m['tokens'], reverse=True)
    summary['calls'] = [dict(at=c['at'], model=c['model'], tokens=c['tokens'], usd=c['usd'],
                             status='已记录' if c['usd'] is not None else '未计价') for c in calls[:12]]
    return summary


def codex_binary():
    root = Path.home()
    arch = {'x86_64': 'x86_64', 'aarch64': 'aarch64'}[os.uname().machine]
    versions = list(root.glob('.vscode-server/extensions/openai.chatgpt-*/bin/linux-' + arch + '/codex'))
    versions.sort(key=lambda f: f.stat().st_mtime_ns, reverse=True)
    versions.extend(root.glob('.npm-global/lib/node_modules/@openai/codex/node_modules/@openai/'
                              'codex-linux-*/vendor/' + arch + '-*/bin/codex'))
    for binary in versions + [Path('/usr/local/bin/codex'), Path('/usr/bin/codex')]:
        if binary.is_file() and os.access(binary, os.X_OK):
            return binary
    raise FileNotFoundError('Codex')


def fetch_limits(home, owner):
    # Use Codex's own authentication and transport, never pass tokens in arguments.
    def timeout(*_):
        raise TimeoutError()

    def rpc(method, params, seq=None):
        msg = dict(method=method, params=params)
        if seq is not None:
            msg['id'] = seq
        proc.stdin.write((json.dumps(msg) + '\n').encode())
        proc.stdin.flush()
        if seq is None:
            return
        for raw in proc.stdout:
            reply = json.loads(raw)
            if reply.get('id') == seq and 'method' not in reply:
                return reply['result']
        raise EOFError()

    with subprocess.Popen([codex_binary(), 'app-server', '--stdio'], cwd=Path.home(),
                          env={**os.environ, 'CODEX_HOME': str(home)}, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as proc:
        previous = signal.signal(signal.SIGALRM, timeout)
        signal.alarm(20)
        try:
            rpc('initialize', dict(clientInfo=dict(name='codex_accountant', title='Codex Accountant',
                                                   version='0.4.2'), capabilities={}), 1)
            rpc('initialized', {})
            raw = rpc('account/rateLimits/read', {}, 2)
        finally:
            signal.alarm(0)
            signal.signal(signal.SIGALRM, previous)
            proc.stdin.close()
            try:
                proc.wait(timeout=1)
            except subprocess.TimeoutExpired:
                proc.kill()
    if raw.get('accountId') != owner[0] or identity(home)[0] != owner:
        raise ValueError('account mismatch')
    limits = (raw.get('rateLimitsByLimitId') or {}).get('codex') or raw['rateLimits']
    if limits.get('limitId') not in ('codex', None):
        raise ValueError('wrong quota')
    at = int(time.time() * 1000)
    results = {}
    for window in (limits.get('primary'), limits.get('secondary')):
        if not window or window.get('windowDurationMins') not in (300, 10080):
            continue
        used = float(window['usedPercent'])
        reset = int(window.get('resetsAt') or 0) * 1000
        if 0 <= used <= 100 and (reset > at or (not reset and used == 0)):
            results[window['windowDurationMins']] = (at, reset, used)
    if not results:
        raise ValueError('missing quota')
    return results


def quota(calls, minutes, snapshot, now, online=False, max_age=300000):
    at, reset, used = snapshot
    fresh = 0 <= now - at <= max_age and (reset > now or (not reset and used == 0))
    start = reset - minutes * 60000
    summary = charges([c for c in calls if reset and start <= c['at'] <= at])
    spent = summary['usd']
    remaining = max(0, min(100, 100 - used))
    capacity = spent * 100 / used if fresh and 0 < used <= 100 and spent else None
    return dict(minutes=minutes, at=at, reset=reset, remaining=remaining, fresh=fresh,
                online=online, spent=spent, used=used, capacity=capacity,
                left=capacity * remaining / 100 if capacity else None,
                priced=summary['priced'], missing=summary['count'] - summary['priced'])


def report(home, prices, folders, now, live=None, expected=None):
    try:
        owner, display = identity(home)
    except (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError):
        CACHE.clear()
        return {'error': '请在当前 WSL 中登录 Codex。此模式需要可识别的 ChatGPT 账户。'}
    if expected and owner != expected:
        return {'error': '账户已切换，请刷新以查看当前账户。'}
    today = (now + ZONE) // DAY * DAY - ZONE
    start = today - 29 * DAY
    calls, samples, gaps, unknown = records(home, owner, prices, start)
    calls = [c for c in calls if c['at'] <= now]
    limits = {m: s for m, s in samples.items() if isinstance(m, int) and s[0] <= now}
    prior = []
    cycles = [(m[0], s) for m, s in samples.items() if isinstance(m, tuple) and s[0] <= now
              and s[1] - m[0]*60000 >= start and s[2] > 0]
    for m, sample in sorted(cycles, key=lambda item: item[1][0], reverse=True)[:180]:
        point = quota(calls, m, sample, sample[0])
        if point['capacity']:
            prior.append(point)
    # Account-wide quota always uses all projects, including when viewing one folder.
    online = set()
    for minutes, snapshot in (live or {}).items():
        at, reset, used = snapshot
        if at > now or (reset and not reset - minutes*60000 <= at < reset):
            continue
        fresh = now - at <= 300000 and (reset > now or (not reset and used == 0))
        if fresh or minutes not in limits or at >= limits[minutes][0]:
            limits[minutes] = snapshot
            online.add(minutes)
    windows = [quota(calls, m, limits[m], now, m in online) for m in sorted(limits)]
    grouped = {}
    for call in calls:
        grouped.setdefault((call['at'] + ZONE) // DAY, []).append(call)
    daily = [dict(day=day, **charges(group)) for day, group in grouped.items()]
    if folders:
        roots = {os.path.normpath(f) for f in folders}
        calls = [c for c in calls if c['cwd'] in roots]
    periods = [period([c for c in calls if c['at'] >= today - (n-1) * DAY]) for n in (1, 7, 30)]
    days = []
    for n in range(29, -1, -1):
        start = today - n * DAY
        day = datetime.fromtimestamp((start + ZONE)/1000, timezone.utc).strftime('%m-%d')
        days.append(dict(day=day, tokens=sum(c['tokens'] for c in calls if start <= c['at'] < start + DAY)))
    warning = '已排除 %d 个无法确认所属账户的会话。' % unknown if unknown else ''
    # Never blend the old snapshot-based fork overcounts into corrected estimates.
    scope = hashlib.sha256(json.dumps(['responses-v2', str(home), owner]).encode()).hexdigest() if owner[2] else None
    return dict(available=True, source='wsl', account=display,
                historyScope=scope, prior=prior, daily=daily,
                workspace=bool(folders), periods=periods, windows=windows, days=days, at=now,
                last=calls[0]['at'] if calls else None, warning=warning, gaps=gaps)


def main():
    prices = json.loads(sys.stdin.buffer.readline())
    home = Path(os.environ.get('CODEX_HOME') or Path.home() / '.codex')
    previous_owner, live, failed = None, {}, False
    for line in sys.stdin.buffer:
        try:
            request = json.loads(line)
            if not separate_home(home):
                print(json.dumps({'error': 'WSL 计量需要独立的 Linux Codex 数据目录，请勿指向 Windows 挂载盘。'}), flush=True)
                continue
            now = int(time.time() * 1000)
            try:
                owner = identity(home)[0]
            except (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError):
                owner = None
            changed = owner != previous_owner
            if changed:
                previous_owner, live, failed = owner, {}, False
            interval = request.get('quotaSeconds', 0)
            result = report(home, prices, request['folders'], now, live, owner)
            due = interval and (changed or request.get("scheduled"))
            if owner and result.get('available') and (request.get('forceQuota') or due):
                # Render local totals immediately while Codex checks the account.
                print(json.dumps(dict(result, updating=True), allow_nan=False), flush=True)
                try:
                    live = fetch_limits(home, owner)
                    failed = False
                except (OSError, ValueError, KeyError, TypeError, AttributeError, EOFError,
                        IndexError, OverflowError, subprocess.SubprocessError):
                    failed = True
                result = report(home, prices, request['folders'], int(time.time()*1000), live, owner)
            result['quotaFailed'] = failed
            result['quotaSeconds'] = interval
        except OSError:
            result = {'error': '无法访问当前 WSL 的 Codex 会话目录，请检查 ~/.codex/sessions。'}
        except Exception:
            result = {'error': '无法解析当前 WSL 的用量，请检查 Codex 计量记录。'}
        print(json.dumps(result, allow_nan=False), flush=True)


if __name__ == '__main__':
    main()
