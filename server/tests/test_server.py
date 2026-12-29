import asyncio
import pytest

from tswmp import protocol as P
from tswmp.client import Client
from tswmp.server import TswServer


async def start():
    loop = asyncio.get_running_loop()
    srv = TswServer()
    tr, _ = await loop.create_datagram_endpoint(lambda: srv, local_addr=("127.0.0.1", 0))
    port = tr.get_extra_info("sockname")[1]
    task = asyncio.create_task(srv.tick_loop())
    return srv, tr, task, ("127.0.0.1", port)


async def stop(tr, task):
    task.cancel()
    tr.close()


def hello(name, session="s1", route="Dresden-Leipzig", pw=""):
    return P.Hello(name, session, route, "BR146", pw)


@pytest.mark.asyncio
async def test_two_players_see_each_other():
    srv, tr, task, addr = await start()
    a, b = Client(), Client()
    await a.join(addr, hello("A"))
    await b.join(addr, hello("B"))
    for i in range(10):
        a.send_state(P.TrainState(pos=(100.0 + i, 0, 0), speed=10.0))
        b.send_state(P.TrainState(pos=(0, 200.0 + i, 0), speed=5.0))
        await asyncio.sleep(0.06)
    assert a.others[b.pid].pos[1] >= 200.0
    assert b.others[a.pid].pos[0] >= 100.0
    assert a.roster[b.pid][0] == "B"
    a.bye()
    await asyncio.sleep(0.15)
    assert a.pid not in srv.by_id
    assert a.pid not in b.roster
    await stop(tr, task)


@pytest.mark.asyncio
async def test_route_mismatch_rejected():
    srv, tr, task, addr = await start()
    a, b = Client(), Client()
    await a.join(addr, hello("A"))
    with pytest.raises(asyncio.TimeoutError):
        await b.join(addr, hello("B", route="Other"), timeout=0.5)
    assert b.errors and b.errors[0][0] == P.ErrCode.ROUTE_MISMATCH
    await stop(tr, task)


@pytest.mark.asyncio
async def test_bad_token_ignored():
    srv, tr, task, addr = await start()
    a, b = Client(), Client()
    await a.join(addr, hello("A"))
    await b.join(addr, hello("B"))
    a.token ^= 1
    a.send_state(P.TrainState(pos=(1, 1, 1)))
    await asyncio.sleep(0.15)
    assert srv.by_id[a.pid].last_seq == -1
    await stop(tr, task)


def test_trains_are_kept_in_a_file_and_removed_ones_stay_removed(tmp_path):
    store = tmp_path / "trains.json"
    ribbon = "A" * 32

    def put(server, train):
        payload = P.pack_str("coop") + P.pack_train(train)
        server.datagram_received(P.build(P.PType.TRAIN_PUT, payload), ("127.0.0.1", 1))

    first = TswServer(store=store)
    put(first, P.Train(1, "br146", ribbon, 0.25, 0))
    put(first, P.Train(2, "class66", ribbon, 0.75, 1))
    put(first, P.Train(1, P.GONE, "0" * 32, 0.0, 0))
    put(first, P.Train(3, P.GONE, "0" * 32, 0.0, 0))      # never there: nothing to remember
    put(first, P.Train(1, "br146", ribbon, 0.5, 0))       # a late position update

    second = TswServer(store=store)
    assert {net: t.formation for net, t in second.trains["coop"].items()} == {1: P.GONE, 2: "class66"}
    assert second.trains["coop"][2] == P.Train(2, "class66", ribbon, 0.75, 1)

    store.write_text("not json", encoding="utf-8")
    assert TswServer(store=store).trains == {}
