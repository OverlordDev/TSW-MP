import asyncio
from dataclasses import replace
import pytest

from tswmp import chat, client, server, protocol as P


def test_page_framing():
    page = chat.Page(42, 7, False, 1, 8, 2, 12, chat.TEXT, 'Я' * 24, '🎉' * 180)
    assert chat.Page.unpack(page.pack()) == page
    assert len(P.build(P.PType.CHAT_PAGE, page.pack(), 1, 2)) <= P.MAX_PACKET
    for bad in ('\rfoo', 'a\nb', '\t', ' ', 'a\0b', '🙂' * 181, 'a\u202eb', '\u2028'):
        with pytest.raises(ValueError):
            chat.request(1, 2, 4, bad)
    for row in (replace(page, kind=5), replace(page, sender=0),
                replace(page, kind=chat.JOIN), replace(page, online=12)):
        with pytest.raises(ValueError):
            chat.Page.unpack(row.pack())


@pytest.mark.asyncio
async def test_chat_delivery():
    s = server.TswServer()
    sock, _ = await asyncio.get_running_loop().create_datagram_endpoint(lambda:s, local_addr=('127.0.0.1', 0))
    addr = sock.get_extra_info('sockname')
    a,b,c,d = peers = [client.Client() for _ in range(4)]
    try:
        for peer,name,room in [(a,'Петя','A'),(b,'Ира','A'),(c,'Лена','B')]:
            await peer.join(addr, P.Hello(name,room,'Osten','spectator|none'))
        one = await a.chat_sync(0)
        two = await a.chat_sync(one.event)
        assert (one.kind,two.kind,two.online,two.name) == (chat.JOIN,chat.JOIN,2,'Ира')
        assert (await c.chat_sync(0)).online == 1
        own = await b.chat_sync(0)
        assert own.event == two.event and own.sender == b.pid
        # Lose one post response, retry. A lost page must not advance any server cursor.
        send = s._send
        dropped = []
        def drop(dst, data):
            if not dropped and P.parse(data).ptype == P.PType.CHAT_PAGE:
                dropped.append(data)
            else:
                send(dst, data)
        s._send = drop
        with pytest.raises(asyncio.TimeoutError):
            await a.chat_sync(two.event, 1, '  На втором пути!  ', .09)
        reply = await a.chat_sync(two.event, 1, 'На втором пути!')
        assert reply.text == 'На втором пути!' and reply.name == 'Петя'
        assert (await b.chat_sync(two.event)).text == reply.text
        assert (await b.chat_sync(two.event)).event == reply.event
        assert not (await b.chat_sync(reply.event)).kind
        assert not (await c.chat_sync(1)).kind
        assert (await a.chat_sync(reply.event, 2, 'Слишком быстро')).limited
        with pytest.raises(asyncio.TimeoutError):
            await a.chat_sync(reply.event, 1, 'Второй экземпляр', .05)
        await d.join(addr, P.Hello('Max','A','Osten','test'))
        assert (await d.chat_sync(0)).sender == d.pid
        assert (await a.chat_sync(reply.event)).kind == chat.JOIN
        d.bye()
        await asyncio.sleep(.05)
        left = await b.chat_sync(reply.event + 1)
        assert left.kind == chat.LEAVE and left.sender == d.pid and left.online == 2
        a.send_state(P.TrainState(speed=12))
        await asyncio.sleep(.05)
        assert s.by_id[a.pid].state.speed == 12 and not a.errors
    finally:
        for peer in peers:
            if peer.transport: peer.transport.close()
        sock.close()


@pytest.mark.asyncio
async def test_chat_old_answer_and_window():
    s = server.TswServer()
    sock, _ = await asyncio.get_running_loop().create_datagram_endpoint(lambda:s, local_addr=('127.0.0.1', 0))
    addr = sock.get_extra_info('sockname')
    c = client.Client()
    try:
        await c.join(addr, P.Hello('test','one','Osten','test'))
        player = s.by_id[c.pid]
        room = player.session.chat
        for i in range(90):
            room.add(player, chat.TEXT, str(i))
        assert len(room.events) == 64
        assert (await c.chat_sync(1)).text == '26'
        s._send = lambda *_:None
        task = asyncio.create_task(c.chat_sync(91, timeout=.05))
        await asyncio.sleep(.01)
        q = c.chat_query[0]
        for query,token in ((q,c.token ^ 1),(q ^ 1,c.token)):
            c.datagram_received(P.build(P.PType.CHAT_PAGE, chat.Page(query,0,False,1,8,91,0,0).pack(),c.pid,token),addr)
        with pytest.raises(asyncio.TimeoutError):
            await task
    finally:
        if c.transport:c.transport.close()
        sock.close()
