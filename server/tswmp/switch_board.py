"""Per-room switch confirmations. A silent game stays required until the host restarts."""
from collections import deque
from dataclasses import dataclass, field
import secrets

from . import protocol as P

R = P.SwitchResult


@dataclass
class Reading:
    address: tuple | None = None
    challenge: int = 0
    issued: float = 0.
    conflict_until: float = 0.
    recent: deque = field(default_factory=lambda: deque(maxlen=16))
    result: R = R.WAIT
    until: float = 0.
    layout: bytes = P.EMPTY
    issue: bytes = P.EMPTY
    comparison: tuple[bool, bytes] | None = None
    pair_until: float = 0.


class SwitchBoard:
    def __init__(self, capacity, minimum=1):
        self.capacity, self.minimum = capacity, minimum
        self.nodes = {}
        self.fingerprint = None
        self.overflow = False
        self.host = self.host_ids = None

    def bind_host(self, node, read_ids):
        """Only the embedded server knows which game belongs to the host."""
        self.host, self.host_ids = node, read_ids
        self.require(node)  # a guest arriving first cannot become the reference

    def require(self, node):
        if node not in self.nodes:
            if len(self.nodes) >= self.capacity:
                self.overflow = True
                return None
            self.nodes[node] = Reading()
        return self.nodes[node]

    def changed(self, recipient=None):
        # A plan carries its own fresh ticket. All earlier challenges, including
        # observations still in flight from other PCs, must be invalidated.
        self.fingerprint = None
        for node, row in self.nodes.items():
            if node != recipient:
                row.challenge = 0
            row.result, row.issue = R.WAIT, P.EMPTY
            row.comparison, row.pair_until = None, 0.

    def begin(self, node, address, query, now):
        """Ignore exact duplicates before applying any writes or issuing another challenge."""
        row = self.require(node)
        if row is None or (address, query) in row.recent:
            return False
        row.recent.append((address, query))
        if row.address and row.address != address:
            if now - row.issued < P.SWITCH_TTL:
                row.conflict_until = now + P.SWITCH_TTL
                row.challenge, row.result = 0, R.DUPLICATE
                return False
            row.conflict_until = 0.  # same installation, old endpoint has expired
        return True

    def observe(self, node, address, now, switches, challenge, result, proof, layout, issue, comparison=None):
        row = self.nodes[node]
        if self.fingerprint is None:
            self.fingerprint = P.switch_digest(switches)
        # One-use challenge bounds the age from BEFORE the game read. A duplicate
        # or late response can at worst cause another poll, never renew an old OK.
        valid = (row.address == address and challenge and challenge == row.challenge
                 and 0 <= now - row.issued < P.SWITCH_TTL)
        row.result = result if valid else R.WAIT
        row.issue = issue if valid else P.EMPTY
        if row.result == R.APPLIED and (proof != self.fingerprint or layout == P.EMPTY):
            row.result = R.MISMATCH
        if row.result != R.APPLIED or row.conflict_until > now:
            comparison = None
        # Both reads must be recent, from this endpoint, and match exactly.
        row.pair_until = row.until if (comparison and comparison == row.comparison
                                       and layout == row.layout) else 0.
        row.comparison = comparison
        row.until = row.issued + P.SWITCH_TTL
        row.layout = layout
        row.challenge, row.issued, row.address = secrets.randbits(64) or 1, now, address
        return row.challenge

    def alignment(self, node, now, switches, players):
        """Return an ephemeral plan for one joining game. Never mutate room revisions."""
        host = self.nodes.get(self.host)
        peer = self.nodes[node]
        if (not host or host is peer or not host.address or host.address[0] != '127.0.0.1'
                or not peer.comparison or not peer.comparison[0] or self.overflow
                or len(self.nodes) < self.minimum or host.layout == peer.layout):
            return {}
        for p in players:
            if p.switch_peer is None:
                return {}
            if p.formation == 'spectator|none' or (p.switch_peer == 0 and not p.replay_started):
                continue
            if (p.last_seq < 0 or not 0 <= now - p.state_at < P.LIVE_TTL
                    or abs(p.state.speed) >= .02 or now - p.motion_at < P.SWITCH_TTL):
                return {}
        ids = self.host_ids()
        if not ids or len(ids) != len(set(ids)) or ids != sorted(ids):
            return {}
        for row in self.nodes.values():
            if (row.result != R.APPLIED or row.conflict_until > now or not row.comparison
                    or now + .8 >= row.pair_until or len(row.comparison[1]) != len(ids)):
                return {}
            joining, states = row.comparison
            if not joining and row.layout != host.layout:
                return {}  # established peers disagree; no automatic winner
            actual = dict(zip(ids, states))
            if (P.switch_digest({g: (s, 0) for g, s in actual.items()}) != row.layout
                    or any(actual.get(g) != s for g, (s, _) in switches.items())):
                return {}
        plan = {}
        for guid, desired, actual in zip(ids, host.comparison[1], peer.comparison[1]):
            if desired != actual:
                plan[guid] = desired
                if len(plan) == P.MAX_ALIGN:
                    break
        return plan

    def status(self, now, players=()):
        # Replays have no physical game. Older bridges cannot attest to a read.
        legacy = sum(p.switch_peer is None for p in players)
        required = max(self.minimum, len(self.nodes) + legacy)
        ready, layouts, expiry = 0, set(), now + P.SWITCH_TTL
        reason, issue = R.MISSING, P.EMPTY
        for row in self.nodes.values():
            if not row.address or now - row.issued >= P.SWITCH_TTL:
                reason, issue = R.STALE, P.EMPTY
            elif row.conflict_until > now:
                reason, issue = R.DUPLICATE, P.EMPTY
            elif row.result != R.APPLIED:
                reason, issue = row.result, row.issue
            elif row.until <= now:
                reason, issue = R.STALE, P.EMPTY
            else:
                ready += 1
                layouts.add(row.layout)
                expiry = min(expiry, row.until)
        if legacy:
            reason = R.LEGACY
        if self.overflow:
            reason = R.DUPLICATE
        if len(layouts) > 1:
            return P.SwitchStatus(R.MISMATCH, 0, required)
        if ready < required or self.overflow:
            return P.SwitchStatus(reason, ready, required, issue=issue)
        lease = int((expiry - now)*1000)
        if lease <= 0:
            return P.SwitchStatus(R.STALE, 0, required)
        return P.SwitchStatus(R.APPLIED, ready, required, lease)
