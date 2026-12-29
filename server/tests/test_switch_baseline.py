import pytest

from tswmp import protocol as P


def test_comparison_fits_one_datagram_and_cannot_write_overrides():
    for n in (1, 494, P.MAX_SWITCHES):
        states = bytes(i % 4 for i in range(n))
        room = 'r' * P.MAX_STR
        packet = P.compare_request(room, 9, 42, 17, P.EMPTY, P.EMPTY, True, states)
        assert len(packet) <= P.MAX_PACKET
        watch, vector = P.unpack_compare(P.parse(packet).payload)
        assert watch[:4] == (room, 9, 42, 17)
        assert not watch[-1] and vector == (True, states)
        for data in (packet[:-1], packet + b'x'):
            with pytest.raises(ValueError):
                P.unpack_compare(P.parse(data).payload)
    for states in ([], [4], [1] * (P.MAX_SWITCHES + 1)):
        with pytest.raises(ValueError):
            P.compare_request('r', 9, 1, 3, P.EMPTY, P.EMPTY, False, states)
    valid = P.compare_request('r', 1, 1, 2, P.EMPTY, P.EMPTY, False, [2])
    with pytest.raises(ValueError):
        P.unpack_compare(P.parse(valid[:-1] + b'\xf2').payload)


def test_plan_is_bounded_and_always_hold():
    row = {'01' * 16: 2}
    status = P.SwitchStatus(P.SwitchResult.MISMATCH, 0, 2)
    packet = P.pack_plan(status, 3, 4, row)
    assert P.unpack_plan(P.parse(packet).payload) == (3, 4, status, row)
    ready = P.SwitchStatus(P.SwitchResult.APPLIED, 2, 2, 500)
    for invalid in (packet[:-1], packet + packet[-P.ALIGN.size:], packet[:-1] + b'\x04',
                    P.build(P.PType.SWITCH_PLAN, ready.pack(3, 4) + packet[-P.ALIGN.size:])):
        with pytest.raises(ValueError):
            P.unpack_plan(P.parse(invalid).payload)
    with pytest.raises(ValueError):
        P.pack_plan(ready, 1, 2, row)
