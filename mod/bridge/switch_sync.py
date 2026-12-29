"""Room junctions. One read of the GUIDs per level, then one compact sample per poll."""
import asyncio
import random
import re
import time

from tswmp import protocol as P


class SwitchSync:
    def __init__(self, room, mod, say, node=None):
        self.node = node or random.getrandbits(64) or 1
        self.challenge, self.until = 0, 0.
        self.display = self.timer = None
        self.room, self.mod, self.say = room, mod, say
        self.ids = None
        self.seen = {}        # last stable game position, including local defaults
        self.server = {}      # latest *complete* snapshot of server overrides
        self.pending = {}     # local changes until the server answers
        self.applying = {}    # desired on this PC, never echoed as a player change
        self.blocked = set()
        self.query = None
        self.retry_ids = 0
        self.joining = True
        self.compare = self.quiet = False
        self.plan = {}
        self.last_refusal = None

    def receive(self, payload):
        query, index, total, rows = P.unpack_switches(payload)
        if self.query != query or self.arrived.is_set():
            return
        if self.total is not None and self.total != total:
            return
        self.total = total
        self.parts[index] = rows
        if len(self.parts) == total and self.verdict is not None:
            self.arrived.set()

    def receive_status(self, payload, alignment=False):
        if alignment:
            query, challenge, status, plan = P.unpack_plan(payload)
        else:
            query, challenge, status = P.unpack_status(payload)
            plan = {}
        if query != self.query or self.verdict is not None:
            return
        self.verdict = challenge, status, plan
        if self.total == len(self.parts):
            self.arrived.set()

    @property
    def ready(self):
        return time.monotonic() < self.until

    def show(self, text, until=0.):
        self.until = until
        if self.timer:
            self.timer.cancel()
            self.timer = None
        if until:
            self.timer = asyncio.get_running_loop().call_later(
                max(0., until-time.monotonic()), self.show, 'HOLD STALE')
        if text != self.display:
            self.say('switches: ' + text)
            self.display = text

    def proof(self, stable):
        # Readback only. Even a successful jset must wait for the next jstates.
        R = P.SwitchResult
        def problem(result, guid=None):
            return result, P.EMPTY, P.EMPTY, bytes.fromhex(guid) if guid else P.EMPTY
        if stable is None or not self.ids:
            return problem(R.UNKNOWN)
        for guid, (target, _) in self.server.items():
            if guid not in stable:
                return problem(R.UNKNOWN, guid)
            if stable[guid] != target:
                return problem(R.BLOCKED if guid in self.blocked else R.WAIT, guid)
        if len(stable) != len(self.ids):
            return problem(R.UNKNOWN, next(g for g in self.ids if g not in stable))
        if self.pending or not self.challenge:
            return problem(R.WAIT)
        actual = {g: (stable[g], rev) for g, (_, rev) in self.server.items()}
        layout = {g: (s, 0) for g, s in stable.items()}
        return R.APPLIED, P.switch_digest(actual), P.switch_digest(layout), P.EMPTY

    async def exchange(self, transport, stable, stopped=False):
        # The verdict and every part of the snapshot must belong to this poll.
        # Do not publish a queued position while the lever is moving again.
        batch = {g: pair for g, pair in self.pending.items() if stable and stable.get(g) == pair[0]}
        batch = dict(list(batch.items())[:P.WATCH_BATCH])
        self.parts, self.total, self.arrived = {}, None, asyncio.Event()
        self.verdict = None
        self.plan = {}
        self.query = random.getrandbits(64)
        result, proof, layout, issue = self.proof(stable)
        challenge, self.challenge = self.challenge, 0
        if result != P.SwitchResult.APPLIED and self.ready:
            self.show('HOLD ' + result.name)
        comparing = stopped and result == P.SwitchResult.APPLIED
        if comparing:
            request = P.compare_request(self.room, self.node, self.query, challenge, proof, layout,
                                        self.joining, [stable[g] for g in self.ids])
        else:
            request = P.watch_request(self.room, self.node, self.query, challenge,
                                      result, proof, layout, issue, batch)
        sent = time.monotonic()
        try:
            transport.sendto(request)
            await asyncio.wait_for(self.arrived.wait(), 0.45)
        except asyncio.TimeoutError:
            self.show('HOLD missing or incomplete server reply')
            return False
        finally:
            self.query = None
        received = {guid: pair for part in self.parts.values() for guid, pair in part.items()}
        if len(received) > P.MAX_SWITCHES or len(received) != sum(map(len, self.parts.values())):
            self.show('HOLD invalid switch snapshot')
            return False
        self.challenge, status, plan = self.verdict
        for guid in batch:
            self.pending.pop(guid)
        self.server = received
        self.compare = self.room == 'coop-osten' and status.result == P.SwitchResult.MISMATCH
        if (plan and comparing and self.joining and self.compare and P.switch_digest(received) == proof
                and time.monotonic() - sent < .45
                and all(g in stable and stable[g] != s and g not in received for g, s in plan.items())):
            self.plan = plan
        if not status.ready:
            self.show(status.describe())
        elif (not self.challenge or result != P.SwitchResult.APPLIED or
              P.switch_digest(received) != proof or sent + status.lease_ms / 1000 <= time.monotonic()):
            self.show('HOLD unconfirmed switch snapshot')
        else:
            self.joining = self.quiet = False
            self.show(status.describe(), sent + status.lease_ms / 1000)
        return True

    async def read(self, verb, session):
        prefix = verb + ': '
        line = await self.mod.ask(f'{verb} {session}', prefix)
        if not line or 'error: ' in line or prefix not in line:
            if line and 'refresh jids' in line:
                self.ids = None
            return None
        return line.split(prefix, 1)[1].strip()

    async def poll(self, transport, session):
        if self.ids is None:
            if time.monotonic() < self.retry_ids:
                return
            response = await self.read('jids', session)
            if not response or response == '-':
                self.retry_ids = time.monotonic() + 5
                if self.room == 'coop-osten' or self.challenge:
                    await self.exchange(transport, None)
                return
            ids = response.split(',')
            if (ids != sorted(set(ids)) or len(ids) > P.MAX_SWITCHES or
                    any(not re.fullmatch('[0-9A-F]{32}', g) for g in ids)):
                await self.exchange(transport, None)
                return
            self.ids = ids
            self.say(f'switches: tracking {len(ids)} junctions in {self.room}')
        # A stationary sample authorizes at most one Lua call, in this poll.
        # Old mods return just the positions and never receive a new command.
        token = f'{random.getrandbits(64):016X}' if self.compare else None
        sample = await self.read('jstates', f'{session} {token}' if token else session)
        stopped = False
        if token and sample and sample.endswith((' stopped', ' busy')):
            sample, motion = sample.split(' ', 1)
            stopped = motion == 'stopped'
            if self.joining:
                self.quiet = True
        if sample is None or len(sample) != len(self.ids) or not re.fullmatch('[0-3x]+', sample):
            if sample is not None:
                self.ids = None
            await self.exchange(transport, None)
            return

        stable = {}
        for guid, value in zip(self.ids, sample):
            if value == 'x':  # mid-transition is never a position to send
                continue
            actual = stable[guid] = int(value)
            previous = self.seen.get(guid)
            self.seen[guid] = actual
            # First reading only establishes the local baseline. A refused command
            # or an intermediate state while applying it must not reverse the server.
            if not self.quiet and previous is not None and actual != previous and guid not in self.applying:
                _, revision = self.server.get(guid, (None, 0))
                self.pending[guid] = actual, revision

        before = self.server
        if not await self.exchange(transport, stable, stopped):
            return
        if self.plan:
            # Never queue a retry or feed this back as a local throw. On loss or
            # refusal the next poll has to obtain a completely new plan.
            args = ' '.join(f'{g} {s}' for g, s in self.plan.items())
            line = await self.mod.ask(f'jalign {session} {token} {args}', 'jalign: ')
            if line and 'jalign: ' in line and 'error: ' not in line:
                self.say(f'switches: baseline requested {args}, waiting for readback')
                self.last_refusal = None
            else:
                refusal = line.split('error: ')[-1] if line else 'no reply'
                if refusal != self.last_refusal:
                    self.say(f'switches: baseline deferred ({refusal})')
                    self.last_refusal = refusal
            return
        for guid in list(self.applying):
            if guid not in self.server or stable.get(guid) == self.server[guid][0]:
                del self.applying[guid]
                self.blocked.discard(guid)
        for guid, (wanted, _) in self.server.items():
            # An x on an unchanged, confirmed revision can be the start of a
            # local throw. Only a newly received revision takes priority then.
            if guid not in stable and before.get(guid) == self.server[guid]:
                continue
            if guid not in self.pending and stable.get(guid) != wanted:
                self.applying[guid] = wanted

        # Bound game-thread work. Rotate blocked requests behind other switches.
        attempts = 0
        for guid, wanted in list(self.applying.items()):
            if guid not in stable:
                continue
            self.applying[guid] = self.applying.pop(guid)
            line = await self.mod.ask(f'jset {session} {guid} {wanted}', 'jset: ')
            if not line or 'error: ' in line or 'jset: ' not in line:
                if guid not in self.blocked:
                    self.say(f'switch {guid} -> {wanted} deferred, will retry ({line or "no reply"})')
                    self.blocked.add(guid)
            else:
                self.blocked.discard(guid)
            attempts += 1
            if not line or attempts >= 3:
                break
