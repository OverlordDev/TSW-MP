"""Moving arrivals on the real UDP protocol, with deterministic clock expiry."""
import asyncio
from dataclasses import replace
from types import SimpleNamespace

import pytest
from tswmp import client, protocol as P, server

T = P.Train(17, 'br422', 'A'*32, .25, 1)
L = P.LiveStatus


def test_live_wire():
    fix = P.RailFix(T, 0xffffffff, -23.5)
    msg = P.LiveTrain(17, 7, 0, L.MOVING, fix)
    assert P.LiveTrain.unpack(memoryview(msg.pack(42))) == (42, msg)
    for bad in (replace(msg, status=L.PARKED), replace(msg, net=8), replace(msg, driver=0),
                replace(msg, fix=None), replace(msg, fix=replace(fix, distance=float('nan'))),
                replace(msg, fix=replace(fix, train=replace(T, ribbon='0'*32)))):
        with pytest.raises(ValueError):
            P.LiveTrain.unpack(memoryview(bad.pack(42)))


@pytest.mark.asyncio
async def test_live_join(monkeypatch):
    now = 110.
    monkeypatch.setattr(server, 'time', SimpleNamespace(monotonic=lambda: now))
    srv = server.TswServer()
    srv.trains['room'] = {17:T, 18:replace(T, net=18)}
    tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(lambda:srv, local_addr=('127.0.0.1', 0))
    peers = []
    async def join(tag, room='room'):
        p = client.Client()
        peers.append(p)
        await p.join(tr.get_extra_info('sockname'), P.Hello('test', room, 'Osten', tag))
        return p

    try:
        viewer = await join('spectator|none')
        other = await join('spectator|none', 'second')
        assert (await viewer.live_train(17)).status == L.PARKED
        assert (await other.live_train(17)).status == L.MISSING
        driver = await join('net:17|train')
        assert (await viewer.live_train(17)).status == L.WAIT
        driver.seq = 0xfffffffe
        driver.send_state(P.TrainState(pos=(4., 51., 7.), speed=-20.))
        await asyncio.sleep(.03)
        fix = P.RailFix(T, driver.seq, 4.)
        viewer.send_fix(fix)
        for bad in (replace(fix, train=replace(T, net=18)), replace(fix, train=replace(T, formation='br146')),
                    replace(fix, seq=0), replace(fix, distance=-100.)):
            driver.send_fix(bad)
        await asyncio.sleep(.03)
        assert (await viewer.live_train(17)).status == L.WAIT
        driver.send_fix(fix)
        await asyncio.sleep(.03)
        assert (await viewer.live_train(17)).status == L.HOLD
        monkeypatch.setattr(srv, 'switch_status', lambda room: SimpleNamespace(ready=True))
        assert (await viewer.live_train(17)).fix == fix
        driver.send_state(P.TrainState(pos=(2., 51., 7.), speed=-20.))
        new = replace(fix, seq=0, distance=2.)
        driver.send_fix(new)
        driver.send_fix(fix)
        await asyncio.sleep(.03)
        assert (await viewer.live_train(17)).fix == new
        dup = await join('net:17|train')
        assert (await viewer.live_train(17)).status == L.CONFLICT
        dup.bye()
        await asyncio.sleep(.03)
        now += P.LIVE_TTL+.01
        assert (await viewer.live_train(17)).status == L.WAIT
        driver.send_state(P.TrainState(pos=(1., 51., 7.), speed=0.))
        await asyncio.sleep(.03)
        assert (await viewer.live_train(17)).fix == new  # stopped at a new place
        now += P.FIX_TTL
        driver.send_state(P.TrainState(pos=(1., 51., 7.), speed=0.))
        await asyncio.sleep(.03)
        assert (await viewer.live_train(17)).status == L.WAIT
        driver.bye()
        await asyncio.sleep(.03)
        assert (await viewer.live_train(17)).status == L.PARKED
        with monkeypatch.context() as mp:
            mp.setattr(srv, '_on_live', lambda p,pkt:None)
            assert await viewer.live_train(17, .06) is None
            assert viewer.live_queries == {}
    finally:
        for p in peers:
            p.transport.close()
        tr.close()
