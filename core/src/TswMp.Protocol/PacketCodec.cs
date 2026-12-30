using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using TswMp.Api;

namespace TswMp.Protocol;

/// <summary>Byte-exact UDP v2 binary codec.</summary>
public static class PacketCodec
{
    public static bool IsNoAuth(PType type) => type is
        PType.Hello or PType.Welcome or PType.Error or
        PType.TrainPut or PType.TrainList or PType.Trains or
        PType.SwitchPut or PType.SwitchList or PType.Switches or
        PType.SwitchWatch or PType.SwitchStatus or PType.SwitchCompare or PType.SwitchPlan;

    // ---------- framing ----------

    public static byte[] Build(PType type, ReadOnlySpan<byte> payload, uint? playerId = null, uint token = 0)
    {
        int authLen = playerId.HasValue ? ProtocolConstants.AuthSize : 0;
        var buf = new byte[ProtocolConstants.HeaderSize + authLen + payload.Length];
        ProtocolConstants.Magic.CopyTo(buf);
        buf[4] = ProtocolConstants.Version;
        buf[5] = (byte)type;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), 0);
        int off = ProtocolConstants.HeaderSize;
        if (playerId.HasValue)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), playerId.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), token);
            off += ProtocolConstants.AuthSize;
        }
        payload.CopyTo(buf.AsSpan(off));
        return buf;
    }

    public static WirePacket Parse(ReadOnlyMemory<byte> data)
    {
        var span = data.Span;
        if (span.Length < ProtocolConstants.HeaderSize || span.Length > ProtocolConstants.MaxPacket)
            throw new FormatException("bad size");
        if (!span[..4].SequenceEqual(ProtocolConstants.Magic))
            throw new FormatException("bad magic");
        byte version = span[4];
        byte rawType = span[5];
        if (!Enum.IsDefined((PType)rawType))
            throw new FormatException("unknown type");
        var ptype = (PType)rawType;
        int off = ProtocolConstants.HeaderSize;
        uint? pid = null;
        uint token = 0;
        if (!IsNoAuth(ptype))
        {
            if (span.Length < off + ProtocolConstants.AuthSize)
                throw new FormatException("short auth");
            pid = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off, 4));
            token = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + 4, 4));
            off += ProtocolConstants.AuthSize;
        }
        return new WirePacket(ptype, version, pid, token, data[off..]);
    }

    // ---------- strings ----------

    public static byte[] PackString(string s)
    {
        var utf8 = Encoding.UTF8.GetBytes(s);
        int len = Math.Min(utf8.Length, ProtocolConstants.MaxStr);
        var outBuf = new byte[1 + len];
        outBuf[0] = (byte)len;
        utf8.AsSpan(0, len).CopyTo(outBuf.AsSpan(1));
        return outBuf;
    }

    public static int WriteString(Span<byte> dest, string s)
    {
        var utf8 = Encoding.UTF8.GetBytes(s);
        int len = Math.Min(utf8.Length, ProtocolConstants.MaxStr);
        dest[0] = (byte)len;
        utf8.AsSpan(0, len).CopyTo(dest.Slice(1, len));
        return 1 + len;
    }

    public static (string Value, int NextOffset) UnpackString(ReadOnlySpan<byte> buf, int offset)
    {
        if (offset >= buf.Length) throw new FormatException("string overflow");
        int len = buf[offset++];
        if (offset + len > buf.Length) throw new FormatException("string overflow");
        string s = Encoding.UTF8.GetString(buf.Slice(offset, len));
        return (s, offset + len);
    }

    // ---------- HELLO / WELCOME / ERROR / ROSTER / PLAYER_INFO ----------

    public static byte[] PackHello(HelloPacket h)
    {
        using var ms = new MemoryStream(128);
        foreach (var s in new[] { h.Name, h.Session, h.Route, h.Formation, h.Password })
            ms.Write(PackString(s));
        if (h.SwitchPeer.HasValue)
        {
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, h.SwitchPeer.Value);
            ms.Write(tmp);
        }
        return ms.ToArray();
    }

    public static HelloPacket UnpackHello(ReadOnlySpan<byte> payload)
    {
        int off = 0;
        var vals = new string[5];
        for (int i = 0; i < 5; i++)
            (vals[i], off) = UnpackString(payload, off);
        if (off == payload.Length)
            return new HelloPacket(vals[0], vals[1], vals[2], vals[3], vals[4]);
        if (payload.Length - off != 8)
            throw new FormatException("bad bridge id");
        ulong peer = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(off, 8));
        return new HelloPacket(vals[0], vals[1], vals[2], vals[3], vals[4], peer);
    }

    public static byte[] PackWelcome(uint playerId, uint token, byte tickHz, byte playerCount, string sessionCode)
    {
        var sess = PackString(sessionCode);
        var body = new byte[10 + sess.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), playerId);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), token);
        body[8] = tickHz;
        body[9] = playerCount;
        sess.CopyTo(body, 10);
        return Build(PType.Welcome, body);
    }

    public static byte[] PackError(ErrCode code, string message = "")
    {
        var msg = PackString(message);
        var body = new byte[1 + msg.Length];
        body[0] = (byte)code;
        msg.CopyTo(body, 1);
        return Build(PType.Error, body);
    }

    public static byte[] PackRoster(uint highest, IReadOnlyCollection<uint> players)
    {
        var buf = new byte[4 * (1 + players.Count)];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), highest);
        int off = 4;
        foreach (uint pid in players)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), pid);
            off += 4;
        }
        return buf;
    }

    public static (uint Highest, HashSet<uint> Players) UnpackRoster(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4 || payload.Length % 4 != 0)
            throw new FormatException("bad roster length");
        uint highest = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
        if (highest == 0) throw new FormatException("bad roster entries");
        var ids = new HashSet<uint>();
        for (int off = 4; off < payload.Length; off += 4)
        {
            uint pid = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off, 4));
            if (pid == 0 || pid > highest || !ids.Add(pid))
                throw new FormatException("bad roster entries");
        }
        return (highest, ids);
    }

    public static byte[] PackPlayerInfo(uint pid, string name, string formation, bool joined)
    {
        var n = PackString(name);
        var f = PackString(formation);
        var buf = new byte[5 + n.Length + f.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), pid);
        buf[4] = joined ? (byte)1 : (byte)0;
        n.CopyTo(buf, 5);
        f.CopyTo(buf, 5 + n.Length);
        return buf;
    }

    public static (uint Pid, bool Joined, string Name, string Formation) UnpackPlayerInfo(ReadOnlySpan<byte> p)
    {
        if (p.Length < 5) throw new FormatException("short player info");
        uint pid = BinaryPrimitives.ReadUInt32LittleEndian(p[..4]);
        bool joined = p[4] != 0;
        var (name, off) = UnpackString(p, 5);
        var (formation, _) = UnpackString(p, off);
        return (pid, joined, name, formation);
    }

    // ---------- STATE / SNAPSHOT ----------

    public static byte[] PackTrainState(TrainStatePacket s)
    {
        var buf = new byte[ProtocolConstants.StateSize];
        WriteTrainState(s, buf);
        return buf;
    }

    public static void WriteTrainState(TrainStatePacket s, Span<byte> dest)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0, 4), s.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(4, 4), s.TimeMs);
        BinaryPrimitives.WriteDoubleLittleEndian(dest.Slice(8, 8), s.Pos0);
        BinaryPrimitives.WriteDoubleLittleEndian(dest.Slice(16, 8), s.Pos1);
        BinaryPrimitives.WriteDoubleLittleEndian(dest.Slice(24, 8), s.Pos2);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(32, 4), s.Pitch);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(36, 4), s.Yaw);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(40, 4), s.Roll);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(44, 4), s.VelX);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(48, 4), s.VelY);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(52, 4), s.VelZ);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(56, 4), s.Speed);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(60, 4), s.Throttle);
        BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(64, 4), s.Brake);
        dest[68] = unchecked((byte)s.Reverser);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(69, 2), (ushort)s.Flags);
    }

    public static TrainStatePacket UnpackTrainState(ReadOnlySpan<byte> buf, int offset = 0)
    {
        if (buf.Length - offset < ProtocolConstants.StateSize)
            throw new FormatException("short train state");
        var s = buf.Slice(offset, ProtocolConstants.StateSize);
        return new TrainStatePacket(
            BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(0, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(4, 4)),
            BinaryPrimitives.ReadDoubleLittleEndian(s.Slice(8, 8)),
            BinaryPrimitives.ReadDoubleLittleEndian(s.Slice(16, 8)),
            BinaryPrimitives.ReadDoubleLittleEndian(s.Slice(24, 8)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(32, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(36, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(40, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(44, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(48, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(52, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(56, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(60, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(s.Slice(64, 4)),
            unchecked((sbyte)s[68]),
            (TrainMotionFlags)BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(69, 2)));
    }

    public static List<byte[]> PackSnapshots(IReadOnlyList<(uint Pid, TrainStatePacket State)> entries,
        uint recipientPid, uint recipientToken)
    {
        int entrySize = 4 + ProtocolConstants.StateSize;
        int per = (ProtocolConstants.MaxPacket - 32) / entrySize;
        var packets = new List<byte[]>();
        for (int i = 0; i < entries.Count; i += per)
        {
            int count = Math.Min(per, entries.Count - i);
            var body = new byte[1 + count * entrySize];
            body[0] = (byte)count;
            int off = 1;
            for (int j = 0; j < count; j++)
            {
                var (pid, st) = entries[i + j];
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(off, 4), pid);
                WriteTrainState(st, body.AsSpan(off + 4, ProtocolConstants.StateSize));
                off += entrySize;
            }
            packets.Add(Build(PType.Snapshot, body, recipientPid, recipientToken));
        }
        return packets;
    }

    // ---------- TRAINS ----------

    public static byte[] PackTrain(WireTrain t)
    {
        var form = PackString(t.Formation);
        var buf = new byte[ProtocolConstants.TrainFixedSize + form.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), t.Net);
        GuidWire.Write(t.Ribbon, buf.AsSpan(4, 16));
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(20, 8), t.Pos);
        buf[28] = t.Direction;
        form.CopyTo(buf, 29);
        return buf;
    }

    public static (WireTrain Train, int NextOffset) UnpackTrain(ReadOnlySpan<byte> buf, int offset = 0)
    {
        if (buf.Length - offset < ProtocolConstants.TrainFixedSize + 1)
            throw new FormatException("short train");
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
        Guid ribbon = GuidWire.Read(buf.Slice(offset + 4, 16));
        double pos = BinaryPrimitives.ReadDoubleLittleEndian(buf.Slice(offset + 20, 8));
        byte dir = buf[offset + 28];
        var (formation, next) = UnpackString(buf, offset + 29);
        return (new WireTrain(net, formation, ribbon, pos, dir), next);
    }

    public static List<byte[]> PackTrains(IReadOnlyList<WireTrain> trains)
    {
        var packets = new List<byte[]>();
        using var body = new MemoryStream();
        int count = 0;
        foreach (var t in trains)
        {
            var one = PackTrain(t);
            if (count == 255 || body.Length + one.Length > ProtocolConstants.MaxPacket - 64)
            {
                packets.Add(FinishTrainsPacket(count, body.ToArray()));
                body.SetLength(0);
                count = 0;
            }
            body.Write(one);
            count++;
        }
        packets.Add(FinishTrainsPacket(count, body.ToArray()));
        return packets;

        static byte[] FinishTrainsPacket(int c, byte[] b)
        {
            var full = new byte[1 + b.Length];
            full[0] = (byte)c;
            b.CopyTo(full, 1);
            return Build(PType.Trains, full);
        }
    }

    public static List<WireTrain> UnpackTrains(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1) throw new FormatException("short trains");
        int count = payload[0];
        var list = new List<WireTrain>(count);
        int off = 1;
        for (int i = 0; i < count; i++)
        {
            var (t, next) = UnpackTrain(payload, off);
            list.Add(t);
            off = next;
        }
        return list;
    }

    // ---------- SWITCHES / WATCH / COMPARE / STATUS / PLAN ----------

    public static byte[] PackSwitchRows(IEnumerable<KeyValuePair<Guid, WireSwitchEntry>> rows)
    {
        var list = rows.ToList();
        var buf = new byte[list.Count * ProtocolConstants.SwitchRowSize];
        int off = 0;
        foreach (var (guid, entry) in list)
        {
            GuidWire.Write(guid, buf.AsSpan(off, 16));
            buf[off + 16] = entry.Position;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 17, 4), entry.Revision);
            off += ProtocolConstants.SwitchRowSize;
        }
        return buf;
    }

    public static Dictionary<Guid, WireSwitchEntry> UnpackSwitchRows(ReadOnlySpan<byte> buf, bool reply)
    {
        if (buf.Length % ProtocolConstants.SwitchRowSize != 0)
            throw new FormatException("short switch");
        var rows = new Dictionary<Guid, WireSwitchEntry>(buf.Length / ProtocolConstants.SwitchRowSize);
        for (int off = 0; off < buf.Length; off += ProtocolConstants.SwitchRowSize)
        {
            var guid = GuidWire.Read(buf.Slice(off, 16));
            byte state = buf[off + 16];
            uint rev = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(off + 17, 4));
            if (state > 3 || (reply && rev == 0) || !rows.TryAdd(guid, new WireSwitchEntry(state, rev)))
                throw new FormatException("bad switch");
        }
        return rows;
    }

    public static byte[] SwitchDigest(IEnumerable<KeyValuePair<Guid, WireSwitchEntry>> rows)
    {
        var ordered = rows.OrderBy(kv => kv.Key, Comparer<Guid>.Create(GuidWire.CompareCanonical));
        return Blake2s.Hash16(PackSwitchRows(ordered));
    }

    public static (string Room, ulong Query, Dictionary<Guid, WireSwitchEntry> Rows) UnpackSwitchRequest(WirePacket pkt)
    {
        var span = pkt.Payload.Span;
        var (room, off) = UnpackString(span, 0);
        if (span.Length - off < 8) throw new FormatException("bad switch request");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off, 8));
        var rows = UnpackSwitchRows(span[(off + 8)..], reply: false);
        if (string.IsNullOrEmpty(room) || Encoding.UTF8.GetByteCount(room) > ProtocolConstants.MaxStr ||
            rows.Count > ProtocolConstants.SwitchBatch ||
            (rows.Count > 0) != (pkt.Type == PType.SwitchPut))
            throw new FormatException("bad switch request");
        return (room, query, rows);
    }

    public static List<byte[]> PackSwitches(ulong query, IReadOnlyDictionary<Guid, WireSwitchEntry> switches)
    {
        var rows = switches.ToList();
        int total = Math.Max(1, (rows.Count + ProtocolConstants.SwitchesPerPart - 1) / ProtocolConstants.SwitchesPerPart);
        var packets = new List<byte[]>(total);
        for (int index = 0; index < total; index++)
        {
            int start = index * ProtocolConstants.SwitchesPerPart;
            int count = Math.Min(ProtocolConstants.SwitchesPerPart, rows.Count - start);
            var batch = rows.GetRange(start, count);
            var rowBytes = PackSwitchRows(batch);
            var body = new byte[ProtocolConstants.SwitchPartHeaderSize + rowBytes.Length];
            BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(0, 8), query);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8, 2), (ushort)index);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10, 2), (ushort)total);
            rowBytes.CopyTo(body, ProtocolConstants.SwitchPartHeaderSize);
            packets.Add(Build(PType.Switches, body));
        }
        return packets;
    }

    public static byte[] PackSwitchStatusBody(WireSwitchStatus status, ulong query, ulong challenge)
    {
        var buf = new byte[ProtocolConstants.StatusSize];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), query);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), challenge);
        buf[16] = (byte)status.Result;
        buf[17] = status.Confirmed;
        buf[18] = status.Required;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(19, 2), status.LeaseMs);
        status.IssueBytes.CopyTo(buf.AsSpan(21, 16));
        return buf;
    }

    public static (ulong Query, ulong Challenge, WireSwitchStatus Status) UnpackSwitchStatusBody(ReadOnlySpan<byte> data)
    {
        if (data.Length != ProtocolConstants.StatusSize)
            throw new FormatException("bad switch status size");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(0, 8));
        ulong challenge = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(8, 8));
        byte rawResult = data[16];
        if (!Enum.IsDefined((SwitchGateReason)rawResult))
            throw new FormatException("bad switch result");
        var result = (SwitchGateReason)rawResult;
        byte count = data[17];
        byte total = data[18];
        ushort lease = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(19, 2));
        var issue = data.Slice(21, 16).ToArray();
        var status = new WireSwitchStatus(result, count, total, lease, issue);
        if (count > total || lease > (int)(ProtocolConstants.SwitchTtlSeconds * 1000) ||
            (result == SwitchGateReason.Applied) != status.Ready ||
            (!status.Ready && lease != 0))
            throw new FormatException("inconsistent switch status");
        return (query, challenge, status);
    }

    public static SwitchWatchPacket UnpackWatch(ReadOnlySpan<byte> data)
    {
        var (room, off) = UnpackString(data, 0);
        if (data.Length - off < ProtocolConstants.WatchHeaderSize)
            throw new FormatException("bad switch watch");
        ulong node = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off, 8));
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off + 8, 8));
        ulong challenge = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off + 16, 8));
        byte rawResult = data[off + 24];
        var proof = data.Slice(off + 25, 16).ToArray();
        var layout = data.Slice(off + 41, 16).ToArray();
        var issue = data.Slice(off + 57, 16).ToArray();
        var changes = UnpackSwitchRows(data[(off + ProtocolConstants.WatchHeaderSize)..], reply: false);
        if (string.IsNullOrEmpty(room) || Encoding.UTF8.GetByteCount(room) > ProtocolConstants.MaxStr ||
            node == 0 || changes.Count > ProtocolConstants.WatchBatch ||
            rawResult > (byte)SwitchGateReason.Unknown)
            throw new FormatException("bad switch watch");
        return new SwitchWatchPacket(room, node, query, challenge, (SwitchGateReason)rawResult, proof, layout, issue, changes);
    }

    public static SwitchComparePacket UnpackCompare(ReadOnlySpan<byte> data)
    {
        var (_, off) = UnpackString(data, 0);
        int end = off + ProtocolConstants.WatchHeaderSize;
        if (data.Length < end + 3) throw new FormatException("bad comparison");
        var watch = UnpackWatch(data[..end]);
        byte joining = data[end];
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(end + 1, 2));
        var packed = data[(end + 3)..];
        int expectedBytes = (count + 3) / 4;
        if (watch.Challenge == 0 || watch.Result != SwitchGateReason.Applied ||
            !watch.Issue.AsSpan().SequenceEqual(ProtocolConstants.EmptyDigest) ||
            joining > 1 || count == 0 || count > ProtocolConstants.MaxSwitches ||
            packed.Length != expectedBytes ||
            (count % 4 != 0 && (packed[^1] >> (2 * (count % 4))) != 0))
            throw new FormatException("bad comparison");
        var states = new byte[count];
        for (int i = 0; i < count; i++)
            states[i] = (byte)((packed[i / 4] >> (2 * (i % 4))) & 3);
        return new SwitchComparePacket(watch, joining != 0, states);
    }

    public static byte[] PackSwitchPlan(WireSwitchStatus status, ulong query, ulong challenge,
        IReadOnlyDictionary<Guid, byte> plan)
    {
        if (status.Result != SwitchGateReason.Mismatch || plan.Count == 0 || plan.Count > ProtocolConstants.MaxAlign)
            throw new FormatException("bad alignment");
        var head = PackSwitchStatusBody(status, query, challenge);
        var body = new byte[head.Length + plan.Count * ProtocolConstants.AlignRowSize];
        head.CopyTo(body, 0);
        int off = head.Length;
        foreach (var (guid, target) in plan)
        {
            if (target > 3) throw new FormatException("bad alignment target");
            GuidWire.Write(guid, body.AsSpan(off, 16));
            body[off + 16] = target;
            off += ProtocolConstants.AlignRowSize;
        }
        return Build(PType.SwitchPlan, body);
    }

    // ---------- RAIL_FIX / LIVE ----------

    public static byte[] PackRailFix(RailFixPacket fix)
    {
        var train = PackTrain(fix.Train);
        var buf = new byte[12 + train.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), fix.Seq);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(4, 8), fix.Distance);
        train.CopyTo(buf, 12);
        return buf;
    }

    public static RailFixPacket UnpackRailFix(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 + ProtocolConstants.TrainFixedSize + 1)
            throw new FormatException("invalid rail fix");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        double distance = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(4, 8));
        var (train, end) = UnpackTrain(data, 12);
        if (end != data.Length || !train.IsValid() ||
            train.Formation is ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation ||
            !double.IsFinite(distance) || !(Math.Abs(distance) < 1e8) || train.Ribbon == Guid.Empty)
            throw new FormatException("invalid rail fix");
        return new RailFixPacket(train, seq, distance);
    }

    public static byte[] PackLiveTrain(LiveTrainPacket live, ulong query)
    {
        byte[]? fixBytes = live.Fix != null ? PackRailFix(live.Fix) : null;
        var buf = new byte[21 + (fixBytes?.Length ?? 0)];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), query);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), live.Net);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), live.Driver);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), live.Seq);
        buf[20] = (byte)live.Status;
        fixBytes?.CopyTo(buf, 21);
        return buf;
    }

    public static (ulong Query, LiveTrainPacket Live) UnpackLiveTrain(ReadOnlySpan<byte> data)
    {
        if (data.Length < 21) throw new FormatException("short live train");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(0, 8));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint driver = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        if (!Enum.IsDefined((LiveStatus)data[20])) throw new FormatException("bad live status");
        var status = (LiveStatus)data[20];
        RailFixPacket? fix = data.Length > 21 ? UnpackRailFix(data[21..]) : null;
        if ((status == LiveStatus.Moving) != (fix != null) || (fix != null && (driver == 0 || net != fix.Train.Net)))
            throw new FormatException("inconsistent live train");
        return (query, new LiveTrainPacket(net, driver, seq, status, fix));
    }

    // ---------- SIGNALS ----------

    public static byte[] PackSignals(uint seq, IReadOnlyList<WireSignal> rows)
    {
        if (rows.Count > ProtocolConstants.SignalLimit) throw new FormatException("invalid signal batch");
        var seen = new HashSet<SignalId>();
        var buf = new byte[ProtocolConstants.SignalHeaderSize + rows.Count * ProtocolConstants.SignalRowSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), seq);
        buf[4] = (byte)rows.Count;
        int off = ProtocolConstants.SignalHeaderSize;
        foreach (var r in rows)
        {
            if (!r.IsValid() || !seen.Add(r.Key)) throw new FormatException("invalid signal");
            GuidWire.Write(r.Ribbon, buf.AsSpan(off, 16));
            GuidWire.Write(r.Guid, buf.AsSpan(off + 16, 16));
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 32, 2), r.Route);
            buf[off + 34] = unchecked((byte)r.Occupation);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off + 35, 2), r.Count);
            Encoding.ASCII.GetBytes(r.Aspect, buf.AsSpan(off + 37, 32));
            off += ProtocolConstants.SignalRowSize;
        }
        return buf;
    }

    public static (uint Seq, Dictionary<SignalId, WireSignal> Rows) UnpackSignals(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < ProtocolConstants.SignalHeaderSize)
            throw new FormatException("short signal header");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        int n = payload[4];
        if (n > ProtocolConstants.SignalLimit ||
            payload.Length != ProtocolConstants.SignalHeaderSize + n * ProtocolConstants.SignalRowSize)
            throw new FormatException("invalid signal count");
        var rows = new Dictionary<SignalId, WireSignal>(n);
        int off = ProtocolConstants.SignalHeaderSize;
        for (int i = 0; i < n; i++)
        {
            var ribbon = GuidWire.Read(payload.Slice(off, 16));
            var guid = GuidWire.Read(payload.Slice(off + 16, 16));
            short route = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(off + 32, 2));
            sbyte occ = unchecked((sbyte)payload[off + 34]);
            short count = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(off + 35, 2));
            var rawAspect = payload.Slice(off + 37, 32);
            int aspectLen = rawAspect.Length;
            while (aspectLen > 0 && rawAspect[aspectLen - 1] == 0) aspectLen--;
            string aspect = Encoding.ASCII.GetString(rawAspect[..aspectLen]);
            var row = new WireSignal(ribbon, guid, aspect, route, occ, count);
            if (!row.IsValid() || !rows.TryAdd(row.Key, row))
                throw new FormatException("invalid signal");
            off += ProtocolConstants.SignalRowSize;
        }
        return (seq, rows);
    }

    // ---------- PEOPLE ----------

    public static byte[] PackPerson(WirePerson p)
    {
        if (!p.IsValid()) throw new FormatException("invalid person");
        var head = Encoding.ASCII.GetBytes(p.Head);
        var hair = Encoding.ASCII.GetBytes(p.Hair);
        var buf = new byte[39 + 1 + head.Length + 1 + hair.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), p.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), p.Net);
        buf[8] = p.Car;
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(9, 8), p.X);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(17, 8), p.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(25, 8), p.Z);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(33, 4), p.Yaw);
        buf[37] = (byte)p.Pose;
        buf[38] = (byte)p.Gender;
        int off = 39;
        buf[off++] = (byte)head.Length;
        head.CopyTo(buf, off);
        off += head.Length;
        buf[off++] = (byte)hair.Length;
        hair.CopyTo(buf, off);
        return buf;
    }

    public static WirePerson UnpackPerson(ReadOnlySpan<byte> data)
    {
        if (data.Length < 41) throw new FormatException("short person");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte car = data[8];
        double x = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(9, 8));
        double y = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(17, 8));
        double z = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(25, 8));
        float yaw = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(33, 4));
        byte pose = data[37];
        byte gender = data[38];
        int off = 39;
        var names = new string[2];
        for (int i = 0; i < 2; i++)
        {
            if (off >= data.Length) throw new FormatException("short person");
            int len = data[off++];
            if (off + len > data.Length) throw new FormatException("short name");
            names[i] = Encoding.ASCII.GetString(data.Slice(off, len));
            off += len;
        }
        if (off != data.Length || pose > 1 || gender > 1)
            throw new FormatException("invalid person");
        var person = new WirePerson(seq, net, car, x, y, z, yaw, (Pose)pose, (Gender)gender, names[0], names[1]);
        if (!person.IsValid()) throw new FormatException("invalid person");
        return person;
    }

    public static byte[] PackToldPerson(uint who, string displayName, ReadOnlySpan<byte> personBody)
    {
        var nameBytes = Encoding.UTF8.GetBytes(displayName);
        var buf = new byte[4 + 1 + nameBytes.Length + personBody.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), who);
        buf[4] = (byte)nameBytes.Length;
        nameBytes.CopyTo(buf, 5);
        personBody.CopyTo(buf.AsSpan(5 + nameBytes.Length));
        return buf;
    }

    // ---------- CHAT ----------

    public static ChatAskPacket UnpackChatAsk(ReadOnlySpan<byte> data)
    {
        if (data.Length < ProtocolConstants.ChatAskSize) throw new FormatException("short chat ask");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(0, 8));
        ulong cursor = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(8, 8));
        uint number = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        string text = Encoding.UTF8.GetString(data[ProtocolConstants.ChatAskSize..]);
        return new ChatAskPacket(query, cursor, number, text);
    }

    public static byte[] PackChatPage(ChatPagePacket page)
    {
        byte[]? nameBytes = null;
        byte[]? textBytes = null;
        if (page.Kind != ChatEventKind.None)
        {
            nameBytes = PackString(page.Name);
            textBytes = Encoding.UTF8.GetBytes(page.Text);
        }
        var buf = new byte[ProtocolConstants.ChatPageSize + (nameBytes?.Length ?? 0) + (textBytes?.Length ?? 0)];
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), page.Query);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), page.Number);
        buf[12] = page.Limited ? (byte)1 : (byte)0;
        buf[13] = page.Online;
        buf[14] = page.Capacity;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(15, 8), page.EventId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(23, 4), page.Sender);
        buf[27] = (byte)page.Kind;
        if (nameBytes != null && textBytes != null)
        {
            nameBytes.CopyTo(buf, ProtocolConstants.ChatPageSize);
            textBytes.CopyTo(buf, ProtocolConstants.ChatPageSize + nameBytes.Length);
        }
        return buf;
    }

    // ---------- CAB (BR 146) ----------

    public static (uint Seq, uint Net, ushort[] Values) UnpackBr146Cab(ReadOnlySpan<byte> data)
    {
        if (data.Length != 9 + Br146.ControlCount * 2) throw new FormatException("wrong cab size");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte profile = data[8];
        if (net == 0 || profile != Br146.Profile) throw new FormatException("invalid cab state");
        var values = new ushort[Br146.ControlCount];
        bool anyKnown = false;
        for (int i = 0; i < Br146.ControlCount; i++)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(9 + i * 2, 2));
            if (v > 10000 && v != ProtocolConstants.CabMissing) throw new FormatException("invalid cab state");
            if (v != ProtocolConstants.CabMissing) anyKnown = true;
            values[i] = v;
        }
        if (!anyKnown) throw new FormatException("invalid cab state");
        return (seq, net, values);
    }

    public static CabState ToBr146CabState(uint revision, ushort[] values, bool shared)
    {
        int limit = shared ? Br146.SharedControlCount : Br146.ControlCount;
        var builder = ImmutableDictionary.CreateBuilder<CabField, ushort>();
        for (int i = 0; i < limit; i++)
            if (values[i] != ProtocolConstants.CabMissing)
                builder[new CabField(0, Br146.Profile, (byte)i)] = values[i];
        return new CabState(revision, builder.ToImmutable());
    }

    public static CabTouchPacket UnpackCabTouch(ReadOnlySpan<byte> data)
    {
        if (data.Length < 9) throw new FormatException("wrong touch size");
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint number = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte count = data[8];
        if (net == 0 || data.Length != 9 + count * 3) throw new FormatException("wrong touch size");
        var changes = new Dictionary<byte, ushort>(count);
        for (int i = 0; i < count; i++)
        {
            byte idx = data[9 + i * 3];
            ushort val = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(10 + i * 3, 2));
            if (idx >= Br146.SharedControlCount || val > 10000 || !changes.TryAdd(idx, val))
                throw new FormatException("invalid touch");
        }
        return new CabTouchPacket(net, number, changes);
    }

    public static byte[] PackCabShared(uint net, uint revision, uint taken, ushort[] values)
    {
        if (values.Length != Br146.SharedControlCount) throw new ArgumentException("Need 30 values.");
        var buf = new byte[12 + Br146.SharedControlCount * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), net);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), revision);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), taken);
        for (int i = 0; i < Br146.SharedControlCount; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12 + i * 2, 2), values[i]);
        return buf;
    }

    // ---------- BR 422 EQUIPMENT (packets 35..45) ----------

    public static (uint Seq, uint Net, DoorSnapshot Snapshot, bool AllSecured) UnpackBr422PassengerDoors(ReadOnlySpan<byte> data)
    {
        if (data.Length != 9 + Br422.PassengerDoorCount * 3) throw new FormatException("wrong passenger frame size");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte profile = data[8];
        if (net == 0 || profile != Br422.PassengerDoorProfile) throw new FormatException("invalid passenger frame");
        var arr = ImmutableArray.CreateBuilder<DoorState>(Br422.PassengerDoorCount);
        bool anyKnown = false;
        bool allSecured = true;
        for (int i = 0; i < Br422.PassengerDoorCount; i++)
        {
            byte st = data[9 + i * 3];
            byte tgt = data[10 + i * 3];
            byte lck = data[11 + i * 3];
            if (st == 255 || tgt == 255 || lck == 255)
            {
                if (st != 255 || tgt != 255 || lck != 255) throw new FormatException("invalid passenger frame");
                arr.Add(DoorState.Missing);
                allSecured = false;
                continue;
            }
            if (st > 2 || tgt > 2 || lck > 3) throw new FormatException("invalid passenger frame");
            var door = new DoorState((DoorPosition)st, (DoorPosition)tgt, (DoorLockState)lck);
            arr.Add(door);
            anyKnown = true;
            if (!door.IsSecured) allSecured = false;
        }
        if (!anyKnown) throw new FormatException("invalid passenger frame");
        return (seq, net, new DoorSnapshot(seq, profile, arr.MoveToImmutable()), allSecured);
    }

    public static (uint Seq, uint Net, ExteriorLightState Lights) UnpackBr422Lights(ReadOnlySpan<byte> data)
    {
        if (data.Length != 9 + Br422.ExteriorLightCount * 2) throw new FormatException("wrong light frame size");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte profile = data[8];
        if (net == 0 || profile != Br422.ExteriorLightProfile) throw new FormatException("invalid BR 422 lights");
        var arr = ImmutableArray.CreateBuilder<ushort>(Br422.ExteriorLightCount);
        for (int i = 0; i < Br422.ExteriorLightCount; i++)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(9 + i * 2, 2));
            if (v > 10000) throw new FormatException("invalid BR 422 lights");
            arr.Add(v);
        }
        return (seq, net, new ExteriorLightState(seq, profile, arr.MoveToImmutable()));
    }

    public static (uint Seq, uint Net, DestinationState Destinations) UnpackBr422Destinations(ReadOnlySpan<byte> data)
    {
        if (data.Length != 9 + Br422.CarCount * 3) throw new FormatException("wrong destination frame size");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte profile = data[8];
        if (net == 0 || profile != Br422.DestinationProfile) throw new FormatException("invalid BR 422 destination");
        var arr = ImmutableArray.CreateBuilder<CarDestination>(Br422.CarCount);
        for (int i = 0; i < Br422.CarCount; i++)
        {
            byte destId = data[9 + i * 3];
            byte powered = data[10 + i * 3];
            byte enabled = data[11 + i * 3];
            if (destId > Br422.MaxDestinationId || powered > 1 || enabled > 1)
                throw new FormatException("invalid BR 422 destination");
            arr.Add(new CarDestination(destId, powered != 0, enabled != 0));
        }
        return (seq, net, new DestinationState(seq, profile, arr.MoveToImmutable()));
    }

    public static (uint Seq, uint Net, DoorSnapshot Snapshot) UnpackBr422CabDoors(ReadOnlySpan<byte> data)
    {
        if (data.Length != 9 + Br422.CabDoorCount * 3) throw new FormatException("wrong cab door frame size");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte profile = data[8];
        if (net == 0 || profile != Br422.CabDoorProfile) throw new FormatException("invalid BR 422 cab doors");
        var arr = ImmutableArray.CreateBuilder<DoorState>(Br422.CabDoorCount);
        for (int i = 0; i < Br422.CabDoorCount; i++)
        {
            byte st = data[9 + i * 3];
            byte tgt = data[10 + i * 3];
            byte lck = data[11 + i * 3];
            if (st > 2 || tgt > 2 || lck > 3) throw new FormatException("invalid BR 422 cab doors");
            arr.Add(new DoorState((DoorPosition)st, (DoorPosition)tgt, (DoorLockState)lck));
        }
        return (seq, net, new DoorSnapshot(seq, profile, arr.MoveToImmutable()));
    }

    public static (uint Seq, uint Net, CabState State) UnpackBr422Visuals(ReadOnlySpan<byte> data)
    {
        if (data.Length != 9 + Br422.VisualSlotCount * 2) throw new FormatException("wrong visual input frame size");
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        byte profile = data[8];
        if (net == 0 || profile != Br422.VisualProfile) throw new FormatException("invalid visual input frame");
        var builder = ImmutableDictionary.CreateBuilder<CabField, ushort>();
        bool anyInput = false;
        for (int i = 0; i < Br422.VisualInputCount; i++)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(9 + i * 2, 2));
            if (v > 10000 && v != ProtocolConstants.CabMissing) throw new FormatException("invalid visual input frame");
            if (v == ProtocolConstants.CabMissing) continue;
            anyInput = true;
            byte car = i < 11 ? (byte)0 : (byte)3;
            byte slot = (byte)(i % 11);
            builder[new CabField(car, Br422.VisualProfile, slot)] = v;
        }
        if (!anyInput) throw new FormatException("invalid visual input frame");
        for (int c = 0; c < 2; c++)
        {
            ushort lamp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(9 + (Br422.VisualInputCount + c) * 2, 2));
            if (lamp > 1 && lamp != ProtocolConstants.CabMissing) throw new FormatException("invalid visual input frame");
            if (lamp != ProtocolConstants.CabMissing)
                builder[new CabField(c == 0 ? (byte)0 : (byte)3, Br422.VisualProfile, (byte)Br422VisualControl.CabLightState)] = lamp;
        }
        return (seq, net, new CabState(seq, builder.ToImmutable()));
    }

    public static byte[] PrependSource(uint senderPid, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), senderPid);
        payload.CopyTo(buf.AsSpan(4));
        return buf;
    }

    // ---------- server signal directives (PType.SignalDirective = 46) ----------

    public const int SignalDirectiveHeaderSize = 7; // <IBBB (revision, partIndex, partTotal, count)
    public const int SignalDirectiveRowSize = 33;   // <16s16sB (ribbon, guid, aspect)
    public const int SignalDirectivesPerPacket = 34;

    public static List<byte[]> PackSignalDirectives(
        uint revision,
        IReadOnlyList<SignalDirectiveEntry> entries,
        uint playerId,
        uint token)
    {
        int totalParts = Math.Max(1, (entries.Count + SignalDirectivesPerPacket - 1) / SignalDirectivesPerPacket);
        if (totalParts > 255) throw new ArgumentException("Too many signal directives.");
        var packets = new List<byte[]>(totalParts);
        for (int p = 0; p < totalParts; p++)
        {
            int start = p * SignalDirectivesPerPacket;
            int count = Math.Min(SignalDirectivesPerPacket, entries.Count - start);
            var body = new byte[SignalDirectiveHeaderSize + count * SignalDirectiveRowSize];
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), revision);
            body[4] = (byte)p;
            body[5] = (byte)totalParts;
            body[6] = (byte)count;
            int off = SignalDirectiveHeaderSize;
            for (int i = 0; i < count; i++)
            {
                var entry = entries[start + i];
                GuidWire.Write(entry.Signal.Ribbon, body.AsSpan(off, 16));
                GuidWire.Write(entry.Signal.Id, body.AsSpan(off + 16, 16));
                body[off + 32] = (byte)entry.Aspect;
                off += SignalDirectiveRowSize;
            }
            packets.Add(Build(PType.SignalDirective, body, playerId, token));
        }
        return packets;
    }

    public static (uint Revision, byte PartIndex, byte PartTotal, SignalDirectiveEntry[] Entries) UnpackSignalDirectives(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < SignalDirectiveHeaderSize)
            throw new FormatException("short signal directives");
        uint rev = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        byte idx = payload[4];
        byte total = payload[5];
        byte count = payload[6];
        if (total == 0 || idx >= total || payload.Length != SignalDirectiveHeaderSize + count * SignalDirectiveRowSize)
            throw new FormatException("bad signal directives frame");
        var entries = new SignalDirectiveEntry[count];
        int off = SignalDirectiveHeaderSize;
        for (int i = 0; i < count; i++)
        {
            var ribbon = GuidWire.Read(payload.Slice(off, 16));
            var guid = GuidWire.Read(payload.Slice(off + 16, 16));
            byte rawAspect = payload[off + 32];
            if (ribbon == Guid.Empty || guid == Guid.Empty || !Enum.IsDefined((ServerSignalAspect)rawAspect))
                throw new FormatException("invalid signal directive entry");
            entries[i] = new SignalDirectiveEntry(new SignalId(ribbon, guid), (ServerSignalAspect)rawAspect);
            off += SignalDirectiveRowSize;
        }
        return (rev, idx, total, entries);
    }
}
