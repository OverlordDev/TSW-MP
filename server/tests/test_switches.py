import struct

from tswmp import protocol as P
from tswmp.server import TswServer

GUID = "AB" * 16
ADDR = ("127.0.0.1", 12345)


class Sink:
    def __init__(self):
        self.packets = []

    def sendto(self, data, addr):
        assert len(data) <= P.MAX_PACKET and addr == ADDR
        self.packets.append(P.parse(data))


def request(server, changes, room="coop"):
    server.transport = Sink()
    server.datagram_received(P.switch_request(room, 123, changes), ADDR)
    result = {}
    for i, packet in enumerate(server.transport.packets):
        assert packet.ptype == P.PType.SWITCHES
        query, index, total, rows = P.unpack_switches(packet.payload)
        assert (query, index, total) == (123, i, len(server.transport.packets))
        result.update(rows)
    assert server.transport.packets
    return result


def test_room_restart_and_reordered_writes(tmp_path):
    store = tmp_path / "server-trains.json"
    store.write_text("{}")
    srv = TswServer(store=store)
    assert request(srv, {}) == {}
    assert request(srv, {GUID: (1, 0)}) == {GUID: (1, 1)}
    assert request(srv, {GUID: (1, 0)}) == {GUID: (1, 1)}
    assert request(srv, {GUID: (0, 1)}) == {GUID: (0, 2)}
    assert request(srv, {GUID: (1, 0)}) == {GUID: (0, 2)}
    assert request(srv, {}, "coop-osten") == {}
    assert store.read_text() == "{}"
    assert (tmp_path / "server-switches.json").exists()
    assert request(TswServer(store=store), {}) == {GUID: (0, 2)}


def test_large_snapshot_and_room_limit(monkeypatch):
    monkeypatch.setattr(P, "MAX_SWITCHES", 494)
    srv = TswServer()
    rows = [(f"{n:032X}", (n % 4, 0)) for n in range(494)]
    for i in range(0, 494, P.SWITCH_BATCH):
        request(srv, dict(rows[i:i+P.SWITCH_BATCH]))
    snapshot = request(srv, {GUID: (1, 0)})
    assert snapshot == {key: (value, 1) for key, (value, _) in rows}
    assert len(srv.transport.packets) > 1
    assert request(srv, {rows[0][0]: (1, 1)})[rows[0][0]] == (1, 2)


def test_reject_invalid_switch_packets():
    srv = TswServer()
    srv.transport = Sink()
    valid = P.switch_request("s", 42, {GUID: (1, 0)})
    for data in (P.switch_request("s", 42, {GUID: (4, 0)}), valid[:-1], valid + valid[-P.SWITCH.size:],
                 P.build(P.PType.SWITCH_PUT, P.pack_str("s") + struct.pack("<Q", 42))):
        srv.datagram_received(data, ADDR)
        assert srv.transport.packets.pop().ptype == P.PType.ERROR
        assert not srv.switches
