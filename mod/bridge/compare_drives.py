"""How far was the copy from the friend's real train? Reads recordings made with bridge.py --record.

  python compare_drives.py guest.jsonl [host.jsonl]

The first file is from the PC that watched the copy. It is enough for the distances: it holds the
friend's positions with the friend's time stamps and the copy's own positions. The second one, from
the PC that drove, adds lost states and the delay of the cab controls.

Clocks: the fastest state within +-15 s stands for the trip without waiting, half the fastest
ping is taken off for the trip itself. What is left uncertain is that half ping times the speed.
Distances use latitude/longitude, not the odometer: that one ignores creeping below 0.05 m/s.
"""
import bisect
import json
import math
import re
import statistics
import sys
from pathlib import Path

from bridge import flat

# km/h from, to, allowed p95 and maximum in m. From the runs on one PC (notes 16 and 25), rounded up.
BANDS = ((0, 0.2, 0.10, 0.50), (0.2, 25, 1.0, 2.0), (25, 60, 1.5, 3.0), (60, 105, 2.5, 4.5), (105, 200, 3.5, 6.0))
EVENTS = re.compile(r'STOPPED|HOLD|READY|reconnect|connected|joined|joining|following|at rest|correcting|WARNING|'
                    r'driving seat|changed|controller lost|jumped|copy failed|let go')


def load(path):
    head, rows = None, {}
    for line in Path(path).read_text('utf-8').splitlines():
        try:
            kind, at, *rest = json.loads(line)
        except ValueError:
            continue  # the bridge was ended in the middle of a line
        if kind == 'head':
            head = rest[0]
        else:
            rows.setdefault(kind, []).append((at, *rest))
    if not head:
        raise SystemExit(f'{path}: not a drive recording')
    return head, rows


def rolling_min(points, window=15000.0):
    """points: sorted (time, value). Returns f(time) = the smallest value within +-window."""
    times = [t for t, _ in points]
    values = [v for _, v in points]

    def at(t):
        lo, hi = bisect.bisect_left(times, t - window), bisect.bisect_right(times, t + window)
        return min(values[lo:hi], default=None)
    return at


def compare(rows):
    """One row per reading of a copy: pid, time, driver's speed, along (+ = copy is ahead), side, half ping."""
    ping = rolling_min([(t, v) for t, v in rows.get('rtt', [])], 30000.0)
    result, heading = [], {}
    by_pid = {}
    for at, pid, seq, sent, travelled, lat, lon, v in rows.get('rx', []):
        by_pid.setdefault(pid, []).append((sent, at, lat, lon, v))
    offsets = {pid: rolling_min([(at, at - sent) for sent, at, *_ in states]) for pid, states in by_pid.items()}
    for states in by_pid.values():
        states.sort()
    for at, pid, tag, vehicle, lat, lon, v, shift in rows.get('copy', []):
        states = by_pid.get(pid)
        offset = offsets[pid](at) if states else None
        if offset is None:
            continue
        half = (ping(at) or 0.0) / 2
        when = at - (offset - half)  # this moment on the driver's clock
        i = bisect.bisect_right(states, (when,))
        if not 0 < i < len(states):
            continue
        (t0, _, lat0, lon0, v0), (t1, _, lat1, lon1, v1) = states[i - 1], states[i]
        if not 0 < t1 - t0 <= 600:
            continue
        part = (when - t0) / (t1 - t0)
        there = lat0 + (lat1 - lat0) * part, lon0 + (lon1 - lon0) * part
        speed = v0 + (v1 - v0) * part
        # Direction of travel from states about a metre or more apart, kept while standing.
        j = max(0, i - 5)
        east, north = flat(states[j][2:4], states[i][2:4])
        length = math.hypot(east, north)
        if length > 0.5:
            heading[pid] = east / length, north / length
        east, north = flat(there, (lat, lon))
        if pid in heading:
            hx, hy = heading[pid]
            along, side = east * hx + north * hy, abs(east * hy - north * hx)
        else:
            along, side = math.hypot(east, north), 0.0
        result.append((pid, at, speed, along, side, half))
    return result


def share(values, q):
    values = sorted(values)
    return values[min(len(values) - 1, math.ceil(q * len(values)) - 1)]


def table(samples):
    lines, good = [], True
    for low, high, p95, worst in BANDS:
        part = [s for s in samples if low <= abs(s[2]) * 3.6 < high]
        if not part:
            continue
        gaps = [abs(s[3]) for s in part]
        ok = share(gaps, .95) <= p95 and max(gaps) <= worst
        good &= ok
        unsure = max(abs(s[2]) * s[5] / 1000 for s in part)
        name = 'standing' if high < 1 else f'{low:g}-{high:g} km/h'
        lines.append(f'{name:>12} {len(part):6} {statistics.median(gaps):8.3f} {share(gaps, .95):8.3f} {max(gaps):8.3f} '
                     f'{statistics.median(s[3] for s in part):+8.3f} {share([s[4] for s in part], .95):8.3f} {unsure:7.3f}  '
                     f'{"ok" if ok else f"OVER ({p95:g}/{worst:g})"}')
    return lines, good


def cab_delay(driver, watcher, rows_offset):
    """ms from noticing a change on one PC to applying it on the other: driver's frames, then doors and lights."""
    delays, starts = [], {}
    def add(at, times):
        offset = rows_offset(at)
        before = [at - offset - t for t in times if -50 <= at - offset - t < 3000] if offset is not None else []
        if before:
            delays.append(min(before))
    for at, pid, values, matched in watcher.get('cab_rx', []):
        used = tuple(i for i, v in enumerate(values) if v != 65535)  # only what this frame applied
        if used not in starts:
            starts[used], last = {}, None
            for t, net, full in driver.get('cab_tx', []):
                part = tuple(full[i] for i in used)
                if part != last:
                    starts[used].setdefault(part, []).append(t)
                last = part
        add(at, starts[used].get(tuple(values[i] for i in used), []))
    for at, net, changes, *_ in watcher.get('door_rx', []):
        for i, v in changes.items():
            add(at, [t for t, n, sent in driver.get('door_tx', []) if n == net and sent.get(i) == v])
    return delays


def main(argv):
    if not 1 <= len(argv) <= 2:
        raise SystemExit(__doc__)
    head, rows = load(argv[0])
    print(f"watched on: {head['name']} ({head['role']}), {head['local']}, {head['room']}")
    other_head, other = load(argv[1]) if len(argv) == 2 else (None, None)
    if other_head:
        print(f"driven on:  {other_head['name']} ({other_head['role']}), {other_head['local']}")
        shared = head['build'].keys() & other_head['build'].keys()
        differ = sorted(k for k in shared if head['build'][k] != other_head['build'][k])
        print('builds: ' + (f'DIFFERENT {differ}' if differ else f'the same ({len(shared)} files)'))
    pings = [v for _, v in rows.get('rtt', [])]
    if pings:
        print(f'ping: fastest {min(pings):.1f} ms, median {statistics.median(pings):.1f}, 95% {share(pings, .95):.1f}')
    samples = compare(rows)
    if not samples:
        print('no reading of a followed copy in this recording')
    good = bool(samples)
    for pid in sorted({s[0] for s in samples}):
        mine = [s for s in samples if s[0] == pid]
        tags = {r[2] for r in rows['copy'] if r[1] == pid}
        print(f"\nplayer {pid}, {', '.join(sorted(map(str, tags)))}: {len(mine)} readings, "
              f'top speed {max(abs(s[2]) for s in mine) * 3.6:.0f} km/h')
        print(f'{"":>12} {"count":>6} {"median":>8} {"95%":>8} {"max":>8} {"ahead":>8} {"side95":>8} {"clock+-":>7}  metres')
        lines, ok = table(mine)
        good &= ok
        print('\n'.join(lines))
        worst = max(mine, key=lambda s: abs(s[3]))
        print(f'  worst {worst[3]:+.2f} m at {abs(worst[2]) * 3.6:.0f} km/h, {(worst[1] - mine[0][1]) / 1000:.1f} s after the first')
        got = [(r[0], r[2]) for r in rows['rx'] if r[1] == pid]
        waits = [b[0] - a[0] for a, b in zip(got, got[1:])]
        span = got[-1][1] - got[0][1] + 1
        print(f'  states: {len(got)} of {span} arrived, longest silence {max(waits, default=0):.0f} ms')
        if other:
            clock = rolling_min([(r[0], r[0] - r[3]) for r in rows['rx'] if r[1] == pid])
            half = (min(pings) if pings else 0) / 2
            delays = cab_delay(other, rows, lambda t: None if clock(t) is None else clock(t) - half)
            if delays:
                print(f'  cab controls: {len(delays)} changes, median {statistics.median(delays):.0f} ms, '
                      f'95% {share(delays, .95):.0f} ms')
    print('\nevents on the watching PC')
    for _, text in rows.get('say', []):
        if EVENTS.search(text):
            print('  ' + text)
    print('\nRESULT: ' + ('within the limits' if good else 'NOT within the limits, see OVER or missing readings above'))
    return 0 if good else 1


if __name__ == '__main__':
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    sys.exit(main(sys.argv[1:]))
