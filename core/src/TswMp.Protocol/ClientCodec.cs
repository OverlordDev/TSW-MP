using System.Buffers.Binary;
using System.Text;
using TswMp.Api;

namespace TswMp.Protocol;

/// <summary>Client-side wire pack/unpack counterparts to PacketCodec.</summary>
public static class ClientCodec
{
    public static (uint Pid, uint Token, byte TickHz, byte PlayerCount, string Session) UnpackWelcome(ReadOnlySpan<byte> p)
    {
        if (p.Length < 11) throw new FormatException("short welcome");
        uint pid = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(0, 4));
        uint tok = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(4, 4));
        byte hz = p[8];
        byte count = p[9];
        var (sess, _) = PacketCodec.UnpackString(p, 10);
        return (pid, tok, hz, count, sess);
    }

    public static (ErrCode Code, string Message) UnpackError(ReadOnlySpan<byte> p)
    {
        if (p.Length < 2) throw new FormatException("short error");
        byte raw = p[0];
        var code = Enum.IsDefined((ErrCode)raw) ? (ErrCode)raw : ErrCode.BadPacket;
        var (msg, _) = PacketCodec.UnpackString(p, 1);
        return (code, msg);
    }

    public static List<(uint Pid, TrainStatePacket State)> UnpackSnapshots(ReadOnlySpan<byte> p)
    {
        if (p.Length < 1) throw new FormatException("short snapshot");
        int n = p[0];
        int entrySize = 4 + ProtocolConstants.StateSize;
        if (p.Length < 1 + n * entrySize) throw new FormatException("truncated snapshot");
        var list = new List<(uint, TrainStatePacket)>(n);
        int off = 1;
        for (int i = 0; i < n; i++)
        {
            uint pid = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off, 4));
            var st = PacketCodec.UnpackTrainState(p, off + 4);
            list.Add((pid, st));
            off += entrySize;
        }
        return list;
    }

    // ---------- switches (client side) ----------

    public static byte[] PackSwitchWatch(string room, ulong node, ulong query, ulong challenge,
        SwitchGateReason result, ReadOnlySpan<byte> proof, ReadOnlySpan<byte> layout, ReadOnlySpan<byte> issue,
        IReadOnlyDictionary<Guid, WireSwitchEntry> changes)
    {
        if (changes.Count > ProtocolConstants.WatchBatch) throw new ArgumentException("switch watch batch too large");
        var roomBytes = PacketCodec.PackString(room);
        var changeBytes = PacketCodec.PackSwitchRows(changes);
        var body = new byte[roomBytes.Length + ProtocolConstants.WatchHeaderSize + changeBytes.Length];
        roomBytes.CopyTo(body, 0);
        int off = roomBytes.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(off, 8), node);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(off + 8, 8), query);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(off + 16, 8), challenge);
        body[off + 24] = (byte)result;
        proof[..16].CopyTo(body.AsSpan(off + 25, 16));
        layout[..16].CopyTo(body.AsSpan(off + 41, 16));
        issue[..16].CopyTo(body.AsSpan(off + 57, 16));
        changeBytes.CopyTo(body, off + ProtocolConstants.WatchHeaderSize);
        return PacketCodec.Build(PType.SwitchWatch, body);
    }

    public static byte[] PackSwitchCompare(string room, ulong node, ulong query, ulong challenge,
        ReadOnlySpan<byte> proof, ReadOnlySpan<byte> layout, bool joining, ReadOnlySpan<byte> states)
    {
        if (states.Length == 0 || states.Length > ProtocolConstants.MaxSwitches)
            throw new ArgumentException("bad comparison size");
        var packed = new byte[(states.Length + 3) / 4];
        for (int i = 0; i < states.Length; i++)
        {
            if (states[i] > 3) throw new ArgumentException("bad position");
            packed[i / 4] |= (byte)(states[i] << (2 * (i % 4)));
        }
        var roomBytes = PacketCodec.PackString(room);
        var body = new byte[roomBytes.Length + ProtocolConstants.WatchHeaderSize + 3 + packed.Length];
        roomBytes.CopyTo(body, 0);
        int off = roomBytes.Length;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(off, 8), node);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(off + 8, 8), query);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(off + 16, 8), challenge);
        body[off + 24] = (byte)SwitchGateReason.Applied;
        proof[..16].CopyTo(body.AsSpan(off + 25, 16));
        layout[..16].CopyTo(body.AsSpan(off + 41, 16));
        ProtocolConstants.EmptyDigest.CopyTo(body.AsSpan(off + 57, 16));
        int cOff = off + ProtocolConstants.WatchHeaderSize;
        body[cOff] = joining ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(cOff + 1, 2), (ushort)states.Length);
        packed.CopyTo(body, cOff + 3);
        return PacketCodec.Build(PType.SwitchCompare, body);
    }

    public static (ulong Query, ushort Index, ushort Total, Dictionary<Guid, WireSwitchEntry> Rows) UnpackSwitchesPart(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < ProtocolConstants.SwitchPartHeaderSize)
            throw new FormatException("bad switch part");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(0, 8));
        ushort index = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(8, 2));
        ushort total = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(10, 2));
        if (total == 0 || index >= total || total > ProtocolConstants.MaxSwitchParts)
            throw new FormatException("bad switch part");
        var rows = PacketCodec.UnpackSwitchRows(payload[ProtocolConstants.SwitchPartHeaderSize..], reply: true);
        if ((index < total - 1 && rows.Count != ProtocolConstants.SwitchesPerPart) || (total > 1 && rows.Count == 0))
            throw new FormatException("bad switch part size");
        return (query, index, total, rows);
    }

    public static (ulong Query, ulong Challenge, WireSwitchStatus Status, Dictionary<Guid, byte> Plan) UnpackSwitchPlan(ReadOnlySpan<byte> data)
    {
        if (data.Length < ProtocolConstants.StatusSize) throw new FormatException("bad alignment");
        var (query, challenge, status) = PacketCodec.UnpackSwitchStatusBody(data[..ProtocolConstants.StatusSize]);
        var tail = data[ProtocolConstants.StatusSize..];
        if (status.Result != SwitchGateReason.Mismatch || challenge == 0 ||
            tail.Length == 0 || tail.Length > ProtocolConstants.MaxAlign * ProtocolConstants.AlignRowSize ||
            tail.Length % ProtocolConstants.AlignRowSize != 0)
            throw new FormatException("bad alignment");
        var plan = new Dictionary<Guid, byte>();
        for (int off = 0; off < tail.Length; off += ProtocolConstants.AlignRowSize)
        {
            var guid = GuidWire.Read(tail.Slice(off, 16));
            byte target = tail[off + 16];
            if (target > 3 || !plan.TryAdd(guid, target)) throw new FormatException("bad alignment row");
        }
        return (query, challenge, status, plan);
    }

    // ---------- live / signals / chat / person ----------

    public static byte[] PackLiveQuery(ulong query, uint net)
    {
        var buf = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), query);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), net);
        return buf;
    }

    public static (uint Request, uint Observer, ushort AgeMs, uint Seq, Dictionary<SignalId, WireSignal> Rows) UnpackSignalsResponse(ReadOnlySpan<byte> p)
    {
        if (p.Length < ProtocolConstants.SignalSourceSize + ProtocolConstants.SignalHeaderSize)
            throw new FormatException("short signals response");
        uint req = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(0, 4));
        uint obs = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(4, 4));
        ushort age = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(8, 2));
        var (seq, rows) = PacketCodec.UnpackSignals(p[ProtocolConstants.SignalSourceSize..]);
        return (req, obs, age, seq, rows);
    }

    public static byte[] PackChatAsk(ulong query, ulong cursor, uint number = 0, string text = "")
    {
        if ((number != 0) != (text.Length > 0)) throw new ArgumentException("invalid chat number");
        var textBytes = number != 0 ? Encoding.UTF8.GetBytes(text) : Array.Empty<byte>();
        var buf = new byte[ProtocolConstants.ChatAskSize + textBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), query);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), cursor);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), number);
        textBytes.CopyTo(buf, ProtocolConstants.ChatAskSize);
        return buf;
    }

    public static ChatPagePacket UnpackChatPage(ReadOnlySpan<byte> data)
    {
        if (data.Length < ProtocolConstants.ChatPageSize) throw new FormatException("short chat page");
        ulong q = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(0, 8));
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        byte limited = data[12];
        byte online = data[13];
        byte cap = data[14];
        ulong ev = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(15, 8));
        uint sender = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(23, 4));
        byte rawKind = data[27];
        if (limited > 1 || online == 0 || online > cap || rawKind > 3)
            throw new FormatException("invalid chat header");
        var kind = (ChatEventKind)rawKind;
        if (kind == ChatEventKind.None)
        {
            if (sender != 0 || data.Length != ProtocolConstants.ChatPageSize)
                throw new FormatException("bad empty page");
            return new ChatPagePacket(q, n, limited != 0, online, cap, ev, 0, ChatEventKind.None);
        }
        var (name, off) = PacketCodec.UnpackString(data, ProtocolConstants.ChatPageSize);
        string tail = Encoding.UTF8.GetString(data[off..]);
        if (sender == 0 || ev == 0 || string.IsNullOrEmpty(name) || (kind != ChatEventKind.Text && tail.Length > 0))
            throw new FormatException("bad chat event");
        return new ChatPagePacket(q, n, limited != 0, online, cap, ev, sender, kind, name, tail);
    }

    public static (uint Who, WirePerson Person) UnpackToldPerson(ReadOnlySpan<byte> data)
    {
        if (data.Length <= 5) throw new FormatException("short person");
        uint who = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        int nameLen = data[4];
        if (5 + nameLen >= data.Length) throw new FormatException("short person");
        string name = Encoding.UTF8.GetString(data.Slice(5, nameLen));
        var person = PacketCodec.UnpackPerson(data[(5 + nameLen)..]);
        return (who, person with { Name = name });
    }

    // ---------- cab & BR 422 pack helpers ----------

    public static byte[] PackBr146Cab(uint seq, uint net, ReadOnlySpan<ushort> values)
    {
        if (net == 0 || values.Length != Br146.ControlCount) throw new ArgumentException("invalid br146 cab");
        var buf = new byte[9 + Br146.ControlCount * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), net);
        buf[8] = Br146.Profile;
        for (int i = 0; i < Br146.ControlCount; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(9 + i * 2, 2), values[i]);
        return buf;
    }

    public static byte[] PackCabTouch(uint net, uint number, IReadOnlyDictionary<byte, ushort> changes)
    {
        if (net == 0 || changes.Count > Br146.SharedControlCount) throw new ArgumentException("invalid touch");
        var buf = new byte[9 + changes.Count * 3];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), net);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), number);
        buf[8] = (byte)changes.Count;
        int off = 9;
        foreach (var (idx, val) in changes)
        {
            if (idx >= Br146.SharedControlCount || val > 10000) throw new ArgumentException("invalid touch entry");
            buf[off] = idx;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off + 1, 2), val);
            off += 3;
        }
        return buf;
    }

    public static (uint Net, uint Revision, uint Taken, ushort[] Values) UnpackCabShared(ReadOnlySpan<byte> data)
    {
        if (data.Length != 12 + Br146.SharedControlCount * 2) throw new FormatException("wrong shared cab size");
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint rev = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        uint taken = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        if (net == 0) throw new FormatException("invalid shared cab");
        var values = new ushort[Br146.SharedControlCount];
        for (int i = 0; i < Br146.SharedControlCount; i++)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(12 + i * 2, 2));
            if (v > 10000 && v != ProtocolConstants.CabMissing) throw new FormatException("invalid shared cab");
            values[i] = v;
        }
        return (net, rev, taken, values);
    }

    public static byte[] PackBr422PassengerDoors(uint seq, uint net, ReadOnlySpan<byte> values72)
    {
        if (net == 0 || values72.Length != Br422.PassengerDoorCount * 3) throw new ArgumentException("invalid passenger doors");
        var buf = new byte[9 + values72.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), net);
        buf[8] = Br422.PassengerDoorProfile;
        values72.CopyTo(buf.AsSpan(9));
        return buf;
    }

    public static byte[] PackBr422Lights(uint seq, uint net, ushort front, ushort rear)
    {
        if (net == 0 || front > 10000 || rear > 10000) throw new ArgumentException("invalid br422 lights");
        var buf = new byte[13];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), net);
        buf[8] = Br422.ExteriorLightProfile;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(9, 2), front);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(11, 2), rear);
        return buf;
    }

    public static byte[] PackBr422Destinations(uint seq, uint net, ReadOnlySpan<byte> values12)
    {
        if (net == 0 || values12.Length != Br422.CarCount * 3) throw new ArgumentException("invalid br422 destinations");
        var buf = new byte[9 + values12.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), net);
        buf[8] = Br422.DestinationProfile;
        values12.CopyTo(buf.AsSpan(9));
        return buf;
    }

    public static byte[] PackBr422CabDoors(uint seq, uint net, ReadOnlySpan<byte> values18)
    {
        if (net == 0 || values18.Length != Br422.CabDoorCount * 3) throw new ArgumentException("invalid br422 cab doors");
        var buf = new byte[9 + values18.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), net);
        buf[8] = Br422.CabDoorProfile;
        values18.CopyTo(buf.AsSpan(9));
        return buf;
    }

    public static byte[] PackBr422Visuals(uint seq, uint net, ReadOnlySpan<ushort> values24)
    {
        if (net == 0 || values24.Length != Br422.VisualSlotCount) throw new ArgumentException("invalid br422 visuals");
        var buf = new byte[9 + Br422.VisualSlotCount * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), net);
        buf[8] = Br422.VisualProfile;
        for (int i = 0; i < Br422.VisualSlotCount; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(9 + i * 2, 2), values24[i]);
        return buf;
    }

    public static (uint SourcePid, ReadOnlyMemory<byte> Frame) UnpackSourceFrame(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < 4) throw new FormatException("short source frame");
        uint src = BinaryPrimitives.ReadUInt32LittleEndian(payload.Span[..4]);
        return (src, payload[4..]);
    }
}
