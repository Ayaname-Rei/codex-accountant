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
from collections import namedtuple
from datetime import datetime, timezone
from pathlib import Path

try:
    from compression import zstd
except ImportError:
    zstd = None

DAY = 86400000
ZONE = 8 * 3600000
CACHE = {}
TOKEN_FIELDS = ('input_tokens', 'cached_input_tokens', 'cache_write_input_tokens',
                'output_tokens', 'reasoning_output_tokens', 'total_tokens')
IDENTIFIERS = (('account_id', 0), ('chatgpt_account_id', 0), ('creator_account_id', 0),
               ('user_id', 1), ('chatgpt_user_id', 1), ('creator_user_id', 1))
Evidence = namedtuple('Evidence', 'stamp plan slots claims group')
Candidate = namedtuple('Candidate', 'order row stamp short week short_used week_used exact')


def linux_path(root):
    parts = root.resolve().parts
    return root.is_absolute() and not (len(parts) >= 3 and parts[1] == 'mnt'
                                       and len(parts[2]) == 1 and parts[2].isalpha())


def separate_home(home):
    # Workspace paths may be on a Windows drive. Never import a mounted Windows ledger.
    return all(linux_path(root) for root in (home, home / 'sessions', home / 'archived_sessions'))


def identity(home):
    if not linux_path(home / 'auth.json'):
        raise ValueError('shared login')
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


def paired_usage(pending, data, at):
    """Bind only the next matching snapshot, retaining no event text."""
    row, response, group = pending
    info = data.get('info') or {}
    last, rate = info.get('last_token_usage'), data.get('rate_limits') or {}
    if (not isinstance(last, dict) or not 0 <= at - row['at'] < 300*60000 or
            not isinstance(rate, dict) or rate.get('limit_id') != 'codex'):
        return
    for key in TOKEN_FIELDS:
        value = last.get(key)
        other = response['usage'].get(key)
        if value != other or (value is not None and (type(value) is not int or type(other) is not int or value < 0)):
            return
    claims = []
    for part in (response, response['usage'], data, info, last, rate):
        for key in ('thread_id', 'session_id', 'turn_id', 'response_id'):
            if key in part and part[key] != response.get(key):
                return
        claims.extend((i, part[k]) for k, i in IDENTIFIERS if k in part)
    slots = {}
    for w in (rate.get('primary'), rate.get('secondary')):
        if w is None:
            continue
        if not isinstance(w, dict):
            return
        minutes = w.get('window_minutes') or w.get('window_duration_mins')
        reset, used = w.get('resets_at'), w.get('used_percent')
        if (minutes not in (300, 10080) or minutes in slots or type(reset) is not int
                or type(used) not in (int, float) or not 0 <= used <= 100
                or not reset*1000 - minutes*60000 <= row['at'] < reset*1000):
            return
        slots[minutes] = (reset*1000, used)
    if 10080 in slots:
        row['_proof'] = Evidence(at, (rate.get('plan_type') or '').lower(), slots, claims, group)


def parse_session(path, prices):
    calls, exact, limits = [], [], {}
    thread = session = creator = parent = None
    fork = has_explicit = False
    seen = set()
    model, tier, cwd, previous = '未知', None, None, None
    gaps = 0
    start_ordinal = 0
    pending = None
    file_group, group = object(), 0
    with session_stream(path) as stream:
        for ordinal, raw in enumerate(stream):
            # Subagent files may begin with a copy of their parent's token counters.
            if ordinal < start_ordinal:
                continue
            # Skip messages, generated text and tool results.
            if (b'"compacted"' in raw[:160] or (b'"event_msg"' in raw[:100] and any(
                    key in raw[:300] for key in (b'"task_started"', b'"task_complete"', b'"turn_aborted"')))):
                pending = None
                group += 1
                continue
            if not any(key in raw[:160] for key in (b'"session_meta"', b'"turn_context"', b'"event_msg"', b'"token_usage_record"')):
                continue
            if b'"event_msg"' in raw[:100] and not any(
                    key in raw[:300] for key in (b'"token_count"', b'"thread_settings_applied"')):
                continue
            before, pending = pending, None
            if b'"token_usage_record"' not in raw[:160] and b'"token_count"' not in raw[:300]:
                group += 1
            try:
                event = json.loads(raw)
                kind, data = event['type'], event['payload']
                if cwd is None and (ordinal != 0 or kind != 'session_meta'):
                    return [], {}, 1, None
                if kind == 'session_meta':
                    ids = data.get('creator_account_id'), data.get('creator_user_id')
                    if cwd is not None:
                        # A spawned thread may replay its parent's header before
                        # its first response. Only exempt that declared parent.
                        if parent and not exact and data.get('id') == parent:
                            continue
                        if ids != creator:
                            creator = None
                        continue
                    creator = ids if all(ids) else None
                    thread, session = data.get('id'), data.get('session_id')
                    fork = bool(data.get('forked_from_id') or data.get('parent_thread_id'))
                    source = data.get('source')
                    sub = source.get('subagent') if isinstance(source, dict) else None
                    spawn = sub.get('thread_spawn') if isinstance(sub, dict) else None
                    link = data.get('parent_thread_id')
                    if (isinstance(link, str) and link and thread and link != thread and session
                            and isinstance(spawn, dict) and spawn.get('parent_thread_id') == link
                            and data.get('forked_from_id') in (None, link)):
                        parent = link
                    start_ordinal = int(data.get('subagent_history_start_ordinal') or 0)
                    cwd = os.path.normpath(data['cwd']) if data.get('cwd') else ''
                    model = data.get('model') or model
                    continue
                if parent and not exact and (kind == 'token_usage_record' and data.get('thread_id') == parent or
                                             kind == 'event_msg' and data.get('type') == 'token_count'):
                    continue
                # A mixed or anonymous file is still local usage. Never use it
                # to extrapolate a particular subscription's quota.
                if creator:
                    info = data.get('info') or {}
                    for part in (data, data.get('usage'), info, info.get('last_token_usage'), data.get('rate_limits')):
                        if isinstance(part, dict) and any(part.get(k) and part[k] != creator[i] for k, i in IDENTIFIERS):
                            creator = None
                            break
                if kind == 'event_msg' and data.get('type') == 'thread_settings_applied':
                    settings = data.get('thread_settings') or data.get('settings') or {}
                    tier = data.get('service_tier', settings.get('service_tier', tier))
                    model = settings.get('model') or model
                elif kind == 'turn_context':
                    model = data.get('model') or model
                    tier = data.get('service_tier') or tier
                elif kind == 'token_usage_record':
                    has_explicit = True
                    group += 1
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
                    if (session and data.get('session_id') == session and
                            isinstance(data.get('turn_id'), str) and data['turn_id']):
                        pending = row, data, (file_group, data['turn_id'], group)
                        row['_turn'] = (file_group, data['turn_id'])
                elif kind == 'event_msg' and data.get('type') == 'token_count' and cwd is not None:
                    # A fork may replay thousands of parent snapshots with new timestamps.
                    # Without a boundary, only trust quota after the first owned response.
                    if fork and not start_ordinal and not exact:
                        continue
                    at = int(datetime.fromisoformat(event['timestamp'].replace('Z', '+00:00')).timestamp() * 1000)
                    if before:
                        paired_usage(before, data, at)
                    rate = data.get('rate_limits') or {}
                    plan = (rate.get('plan_type') or '').lower()
                    if creator and rate.get('limit_id') in (None, 'codex'):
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
                                for key in ([(plan, minutes), (plan, minutes, reset)] if plan else [(plan, minutes)]):
                                    if key not in limits or at >= limits[key][0]:
                                        limits[key] = (at, reset, used)
                    info = data.get('info') or {}
                    last = info.get('last_token_usage')
                    total = (info.get('total_token_usage') or {}).get('total_tokens')
                    # A quota update often repeats the preceding usage snapshot.
                    if has_explicit or not last or (total is not None and total == previous):
                        continue
                    previous = total
                    row = usage_row(last, at, cwd, model, tier, prices)
                    if isinstance(thread, str) and thread and (total is None or type(total) is int):
                        row['_snapshot'] = (thread, at, total, row['input'], row['cached'], row['output'])
                    calls.append(row)
            except (ValueError, KeyError, AttributeError, TypeError, OverflowError):
                gaps += 1
                if cwd is None:
                    break
    return exact if has_explicit else calls, limits, gaps + int(cwd is None), creator


def records(home, owner, prices, start):
    calls, owned, limits, live = [], [], {}, set()
    seen, quota_seen = set(), set()
    gaps = 0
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
                key = (stat.st_ino, stat.st_size, stat.st_mtime_ns)
                # Never cache a file that is still being written in this clock tick.
                if path not in CACHE or CACHE[path][0] != key or time.time_ns() - stat.st_mtime_ns < 1_000_000_000:
                    CACHE[path] = key, parse_session(path, prices)
                items, windows, missing, creator = CACHE[path][1]
                gaps += missing
                mine = owner is not None and creator == owner[:2]
                for c in items:
                    if c['at'] < start:
                        continue
                    response = c.get('_response') or c.get('_snapshot')
                    if not response or response not in seen:
                        calls.append(c)
                        seen.add(response)
                    if mine and (not response or response not in quota_seen):
                        owned.append(c)
                        quota_seen.add(response)
                if mine:
                    for (plan, minutes, *cycle), snapshot in windows.items():
                        if (plan and owner[2] and plan != owner[2]) or (cycle and not owner[2]):
                            continue
                        slot = (minutes, cycle[0]) if cycle else minutes
                        if slot not in limits or snapshot[0] > limits[slot][0]:
                            limits[slot] = snapshot
            except OSError:
                gaps += 1
    for path in CACHE.keys() - live:
        del CACHE[path]
    return sorted(calls, key=lambda c: c['at'], reverse=True), limits, gaps, owned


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
    if (raw.get('accountId') != owner[0] or raw.get('userId') not in (None, owner[1])
            or identity(home)[0] != owner):
        raise ValueError('account mismatch')
    limits = (raw.get('rateLimitsByLimitId') or {}).get('codex') or raw['rateLimits']
    if (limits.get('limitId') not in ('codex', None) or
            (owner[2] and limits.get('planType') and limits['planType'].lower() != owner[2])):
        raise ValueError('wrong quota')
    return online_windows(limits, int(time.time() * 1000))


def online_windows(limits, at):
    # A malformed second slot must never downgrade a dual read to weekly-only.
    results = {}
    for window in (limits.get('primary'), limits.get('secondary')):
        if window is None:
            continue
        if not isinstance(window, dict) or window.get('windowDurationMins') not in (300, 10080):
            raise ValueError('invalid quota duration')
        minutes = window['windowDurationMins']
        if minutes in results:
            raise ValueError('ambiguous quota')
        used = window.get('usedPercent')
        reset = window.get('resetsAt')
        if reset is None and used == 0:
            reset = 0
        if (type(used) not in (float, int) or not 0 <= used <= 100 or type(reset) is not int
                or not (at < reset*1000 <= at+minutes*60000 or (reset == 0 and used == 0))):
            raise ValueError('invalid quota window')
        results[minutes] = (at, reset*1000, used)
    if not results:
        raise ValueError('missing quota')
    return results


def verified_responses(calls, owned, owner, live, previous):
    """Verify resumed responses without transferring any usage to another ledger."""
    week_at, week, week_used = live[10080]
    weekly = 300 not in live
    at, short, short_used = live.get(300, (week_at, 0, 0))
    if not owner[2] or at != week_at or not week or not week_used:
        return {}
    resets = {short} if short and short_used else set()
    for pair in previous:
        end = pair['short']*1000
        if pair['week']*1000 == week and (end <= (short - 18000000 if short else at)
                                         or (short and abs(end-short) <= 1000)):
            resets.add(end)
    if not weekly and not resets:
        return {}
    direct = {r.get('_response') for r in owned}
    included, groups = {}, {}
    for row in calls:
        proof = row.get('_proof')
        if (not proof or row['_response'] in direct or row['usd'] is None
                or not week-7*DAY <= row['at'] <= at):
            continue
        stamp, plan, slots, claims, (file, turn, order) = proof
        if weekly != (300 not in slots):
            continue
        end, used = slots.get(300, (0, 0))
        until, pct = slots[10080]
        if (stamp > at or plan != owner[2] or any(value != owner[i] for i, value in claims)
                or pct > week_used or (short and abs(end-short) <= 1000 and used > short_used)):
            continue
        if weekly and not pct:
            continue
        exact = until == week and (weekly or end in resets)
        if exact:
            included[row['_response']] = (row, end, False)
        groups.setdefault((file, turn), []).append(Candidate(order, row, stamp, end, until, used, pct, exact))
    # A one-second countdown drift requires exact anchors in the same turn.
    for group in groups.values():
        left, chain = None, []
        for item in sorted(group, key=lambda e: e.order):
            if left is not None:
                prev = chain[-1]
                if (item.order != prev.order+1 or item.row['at'] < prev.stamp
                        or abs(item.short-left.short) > 1000 or abs(item.week-left.week) > 1000
                        or not 0 <= item.short_used-prev.short_used <= 1
                        or not 0 <= item.week_used-prev.week_used <= 1):
                    left = None
                elif item.exact and item.short == left.short and item.week == left.week:
                    for middle in chain[1:]:
                        included[middle.row['_response']] = (middle.row, left.short, True)
                else:
                    chain.append(item)
            if item.exact:
                left, chain = item, [item]
    return included


def quota(calls, minutes, snapshot, now, online=False, max_age=300000, verified=None):
    at, reset, used = snapshot
    fresh = 0 <= now - at <= max_age and (reset > now or (not reset and used == 0))
    start = reset - minutes * 60000
    # The creator can sign back in after another account used the same file.
    # Positive evidence for a different reset must not inflate their quota.
    direct = [c for c in calls if reset and start <= c['at'] <= at and
              (not c.get('_proof') or (minutes in c['_proof'].slots and
                                       abs(c['_proof'].slots[minutes][0]-reset) <= 1000))]
    extra = [(row, drift) for row, end, drift in (verified or {}).values()
             if reset and start <= row['at'] <= at and (minutes == 10080 or abs(end-reset) <= 1000)]
    summary = charges(direct + [row for row, _ in extra])
    spent = summary['usd']
    remaining = max(0, min(100, 100 - used))
    capacity = spent * 100 / used if fresh and 0 < used <= 100 and spent else None
    return dict(minutes=minutes, at=at, reset=reset, remaining=remaining, fresh=fresh,
                online=online, spent=spent, used=used, capacity=capacity,
                inferred=len(extra), inferredUsd=sum(row['usd'] for row, _ in extra),
                drift=sum(drift for _, drift in extra), driftUsd=sum(row['usd'] for row, drift in extra if drift),
                reviews=sum(c['model'] == 'codex-auto-review' and c['usd'] is None for c in direct),
                left=capacity * remaining / 100 if capacity else None,
                priced=summary['priced'], missing=summary['count'] - summary['priced'])


def login(home):
    try:
        return identity(home)
    except (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError, RuntimeError):
        return None, None


def report(home, prices, folders, now, live=None, expected=None, lookup=None):
    owner, display = login(home)
    if not owner or owner != expected:
        live = None
    today = (now + ZONE) // DAY * DAY - ZONE
    start = today - 29 * DAY
    calls, samples, gaps, owned = records(home, owner, prices, start)
    calls = [c for c in calls if c['at'] <= now]
    limits = {m: s for m, s in samples.items() if isinstance(m, int) and s[0] <= now}
    prior = []
    cycles = [(m[0], s) for m, s in samples.items() if isinstance(m, tuple) and s[0] <= now
              and s[1] - m[0]*60000 >= start and s[2] > 0]
    for m, sample in sorted(cycles, key=lambda item: item[1][0], reverse=True)[:180]:
        point = quota(owned, m, sample, sample[0])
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
    scope = hashlib.sha256(json.dumps(['responses-v2', str(home), owner]).encode()).hexdigest() if owner and owner[2] else None
    paired = bool(scope and online == {300, 10080} and limits[300][0] == limits[10080][0]
                  and now-limits[300][0] <= 300000 and limits[10080][1] > now
                  and (limits[300][1] > now or (not limits[300][1] and not limits[300][2])))
    weekly = bool(scope and online == {10080} and set(live or {}) == {10080}
                  and (300 not in limits or limits[300][1] <= now)
                  and now-limits[10080][0] <= 300000 and limits[10080][1] > now)
    if weekly:
        limits.pop(300, None)
    previous = lookup(scope) if paired and lookup else []
    verified = verified_responses(calls, owned, owner, limits, previous) if paired or weekly else {}
    current = [c for c in owned if not c.get('_proof') or not c['_proof'].plan or
               (owner and (not owner[2] or c['_proof'].plan == owner[2]))]
    windows = [dict(quota(current, m, limits[m], now, m in online, verified=verified), paired=paired, weeklyOnly=weekly)
               for m in sorted(limits)]
    if verified:
        turns = {r['_turn'] for r, _, _ in verified.values()}
        counted = set(verified) | {r.get('_response') for r in owned}
        for w in windows:
            skipped = [r for r in calls if r.get('_turn') in turns and r.get('_response') not in counted
                       and r['usd'] is not None and w['reset']-w['minutes']*60000 <= r['at'] <= w['at']]
            w['unverified'] = len(skipped)
            w['pending'] = sum(1 for r in skipped if r.get('_proof') and r['_proof'].stamp > w['at'])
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
    usage_scope = hashlib.sha256(str(home).encode()).hexdigest()
    return dict(available=True, source='wsl', account=display, aggregate=True, usageScope=usage_scope,
                historyScope=scope, prior=prior, daily=daily,
                workspace=bool(folders), periods=periods, windows=windows, days=days, at=now,
                last=calls[0]['at'] if calls else None, gaps=gaps)


def previous_pairs(scope):
    # Only numeric pairs for this exact account, plan, home and distribution.
    print(json.dumps({'quotaScope': scope}), flush=True)
    return json.loads(sys.stdin.buffer.readline())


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
            owner = login(home)[0]
            changed = owner != previous_owner
            if changed:
                previous_owner, live, failed = owner, {}, False
            interval = request.get('quotaSeconds', 0)
            lookup = previous_pairs if request.get('history') else None
            result = report(home, prices, request['folders'], now, live, owner, lookup)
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
                result = report(home, prices, request['folders'], int(time.time()*1000), live, owner, lookup)
            result['quotaFailed'] = failed
            result['quotaSeconds'] = interval
        except OSError:
            result = {'error': '无法访问当前 WSL 的 Codex 会话目录，请检查 ~/.codex/sessions。'}
        except Exception:
            result = {'error': '无法解析当前 WSL 的用量，请检查 Codex 计量记录。'}
        print(json.dumps(result, allow_nan=False), flush=True)


if __name__ == '__main__':
    main()
