"""Deterministic time and packet ordering for the switch readback handshake."""
import pytest

from tswmp import protocol as P
from tswmp.server import TswServer
from tswmp.switch_board import SwitchBoard

R = P.SwitchResult
ROOM = 'coop-osten'
ADDRESS = ('127.0.0.1', 34567)
OTHER = ('127.0.0.1', 34568)
GUID = '12' * 16
LAYOUT = P.switch_digest({GUID: (0, 0)})


def report(board, now, query, challenge, switches=None, address=ADDRESS, proof=None):
    if not board.begin(1, address, query, now):
        return None
    rows = switches or {}
    return board.observe(1, address, now, rows, challenge, R.APPLIED,
                         proof or P.switch_digest(rows), LAYOUT, P.EMPTY)


def test_duplicate_and_expired_reads_cannot_renew_ready():
    b = SwitchBoard(8)
    key = report(b, 10, 1, 0)
    assert not b.status(10).ready
    next_key = report(b, 11, 2, key)
    assert b.status(11).lease_ms == 3000
    assert report(b, 13, 2, key) is None
    assert b.status(13).lease_ms == 1000
    assert b.status(14).result == R.STALE
    fresh = report(b, 15, 3, next_key)
    assert not b.status(15).ready
    report(b, 15.5, 4, fresh)
    assert b.status(15.5).ready
    report(b, 16, 5, fresh)
    assert not b.status(16).ready


def test_old_challenge_after_change_and_return_to_same_position():
    b = SwitchBoard(8)
    before = {GUID: (0, 1)}
    after = {GUID: (0, 3)}
    key = report(b, 1, 1, 0, before)
    old = report(b, 2, 2, key, before)
    assert b.status(2).ready
    b.changed()
    b.changed()
    assert not b.status(2).ready
    # Even a correct digest is insufficient with an earlier challenge.
    new = report(b, 2.1, 3, old, after)
    assert b.status(2.1).result == R.WAIT
    fresh = report(b, 2.2, 4, new, after, proof=P.switch_digest(before))
    assert b.status(2.2).result == R.MISMATCH
    report(b, 2.3, 5, fresh, after)
    assert b.status(2.3).ready


def test_reconnect_and_cloned_installation():
    b = SwitchBoard(8)
    key = report(b, 1, 1, 0)
    old = report(b, 2, 2, key)
    assert b.status(2).ready
    assert report(b, 3, 3, 0, address=OTHER) is None
    assert b.status(3).result == R.DUPLICATE
    key = report(b, 3.1, 4, old)
    report(b, 3.2, 5, key)
    assert b.status(3.2).result == R.DUPLICATE
    key = report(b, 8, 6, 0, address=OTHER)
    assert not b.status(8).ready
    report(b, 9, 7, key, address=OTHER)
    assert b.status(9).ready and b.status(9).required == 1


def test_legacy_put_invalidates_readings_and_stale_retry_does_not():
    s = TswServer()
    b = s._board(ROOM)
    key = report(b, 1, 1, 0)
    report(b, 2, 2, key)
    assert b.status(2).ready
    packet = P.switch_request(ROOM, 19, {GUID: (0, 0)})
    s.datagram_received(packet, OTHER)
    assert not b.status(2).ready
    key = report(b, 3, 3, 0, s.switches[ROOM])
    report(b, 4, 4, key, s.switches[ROOM])
    assert b.status(4).ready
    s.datagram_received(packet, OTHER)
    assert b.status(4).ready


def test_packet_limits_and_inconsistent_status():
    room = 'r' * P.MAX_STR
    batch = {f'{i:032X}': (i % 4, 1) for i in range(P.WATCH_BATCH)}
    def encode(node, result):
        return P.watch_request(room, node, 1, 0, result, P.EMPTY, P.EMPTY, P.EMPTY, batch)
    packet = encode(6, R.WAIT)
    assert len(packet) <= P.MAX_PACKET
    assert P.unpack_watch(P.parse(packet).payload)[-1] == batch
    for invalid in [encode(0, R.WAIT), encode(1, R.STALE), packet[:-1]]:
        with pytest.raises(ValueError):
            P.unpack_watch(P.parse(invalid).payload)
    batch[GUID] = (1, 1)
    with pytest.raises(ValueError):
        encode(1, R.WAIT)
    for status in [P.SwitchStatus(R.APPLIED, 1, 2, 1), P.SwitchStatus(R.WAIT, 1, 1, 10),
                   P.SwitchStatus(R.APPLIED, 1, 1, 0), P.SwitchStatus(R.APPLIED, 1, 1, 4001)]:
        with pytest.raises(ValueError):
            P.unpack_status(status.pack(42, 1))
