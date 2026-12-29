"""Signal observations are temporary, per observer and isolated by session."""
import asyncio
from dataclasses import replace
from types import SimpleNamespace

import pytest

from tswmp import protocol as P
from tswmp import client, server


GREEN = P.Signal("AB" * 16, "12" * 16, "Asp_Hp1_C", 0, 0, 0)
RED = replace(GREEN, aspect="Asp_Hp0_C", occupation=2, count=11)
UNKNOWN = replace(RED, route=-1, occupation=-1, count=-1)


def test_signal_wire():
    rows = [replace(GREEN, guid=f"{i + 1:032X}") for i in range(P.SIGNAL_LIMIT)]
    payload = P.pack_signals(42, rows)
    assert P.unpack_signals(payload) == (42, {r.key: r for r in rows})
    packet = P.build(P.PType.SIGNALS, P.SIGNAL_SOURCE.pack(12, 7, 250) + payload, 11, 33)
    assert len(packet) <= P.MAX_PACKET
    assert P.unpack_signals(P.pack_signals(2, [UNKNOWN]))[1][RED.key] == UNKNOWN
    for batch in ([RED, GREEN], rows + [RED], [replace(RED, aspect="")],
                  [replace(GREEN, ribbon="0"*32)], [replace(RED, count=-1)],
                  [replace(RED, occupation=3)], [replace(GREEN, route=-1)]):
        with pytest.raises(ValueError):
            P.pack_signals(1, batch)
    for broken in (payload[:-1], payload + b"0", b"", payload[:5] + payload[5:5+P.SIGNAL_ROW.size]*len(rows)):
        with pytest.raises(ValueError):
            P.unpack_signals(broken)


@pytest.mark.asyncio
async def test_observers_on_loopback(monkeypatch):
    now = 1234.
    clock = SimpleNamespace(monotonic=lambda: now)
    for module in (server, client):
        monkeypatch.setattr(module, "time", clock)
    s = server.TswServer()
    tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(lambda:s, local_addr=("127.0.0.1", 0))
    addr = tr.get_extra_info("sockname")
    a, b, c = peers = [client.Client() for _ in range(3)]
    try:
        for p, room in zip(peers, ["room", "room", "other"]):
            await p.join(addr, P.Hello("driver", room, "Osten", "test"))
        a.send_signals([RED])
        await asyncio.sleep(.05)
        b.send_signals([GREEN])
        c.send_signals([])
        await asyncio.sleep(.05)
        assert b.recent_signals() == {a.pid:{RED.key:RED}, b.pid:{GREEN.key:GREEN}}
        assert a.pid not in c.recent_signals()
        assert b.recent_signals(current=True) == b.recent_signals()
        # Only the remote reply arrives for a new request. An old local echo is
        # still cached, but it cannot be used as the other half of a comparison.
        b.signal_query += 1
        header = P.SIGNAL_SOURCE.pack(b.signal_query, a.pid, 0)
        b.datagram_received(P.build(P.PType.SIGNALS, header + P.pack_signals(1, [RED]), b.pid, b.token), addr)
        assert b.recent_signals(current=True) == {a.pid:{RED.key:RED}}
        assert b.pid in b.recent_signals()
        stale = P.SIGNAL_SOURCE.pack(b.signal_query, b.pid, 0) + P.pack_signals(b.signal_query-1, [GREEN])
        b.datagram_received(P.build(P.PType.SIGNALS, stale, b.pid, b.token), addr)
        assert b.pid not in b.recent_signals(current=True)
        # Invalid traffic or a delayed older seq cannot overwrite the red sample.
        for seq, tok in [(2, a.token ^ 1), (0, a.token), (1, a.token)]:
            now += .25
            a.transport.sendto(P.build(P.PType.SIGNAL_REPORT, P.pack_signals(seq, [GREEN]), a.pid, tok))
            await asyncio.sleep(.03)
        b.send_signals([])
        await asyncio.sleep(.05)
        assert b.recent_signals()[a.pid] == {RED.key:RED}
        now += P.SIGNAL_TTL - .75
        assert a.pid not in b.recent_signals()
        b.send_signals([])
        await asyncio.sleep(.05)
        assert a.pid not in b.recent_signals()
        old = P.SIGNAL_SOURCE.pack(b.signal_query-1, a.pid, 0)
        b.datagram_received(P.build(P.PType.SIGNALS, old+P.pack_signals(3, [GREEN]), b.pid, b.token),addr)
        assert a.pid not in b.recent_signals()
        now += .25
        a.send_signals([UNKNOWN])
        await asyncio.sleep(.05)
        b.send_signals([])
        await asyncio.sleep(.05)
        assert b.recent_signals()[a.pid] == {RED.key:UNKNOWN}
        a.bye()
        await asyncio.sleep(.05)
        assert a.pid not in b.recent_signals()
    finally:
        for p in peers:
            if p.transport:
                p.transport.close()
        tr.close()
