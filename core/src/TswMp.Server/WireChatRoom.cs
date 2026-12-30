using System.Globalization;
using System.Text;
using TswMp.Protocol;

namespace TswMp.Server;

/// <summary>Cursor-based room chat with private module messages.</summary>
public sealed class WireChatRoom
{
    public const uint SystemSenderId = uint.MaxValue;
    private const int HistoryLimit = 128;

    public sealed class ReaderState
    {
        public ulong Start;
        public uint LastNumber;
        public bool Limited;
        public double NextSend;
    }

    private sealed record ChatEntry(ulong Serial, uint Sender, uint? Recipient, ChatEventKind Kind, string Name, string Text);

    private readonly Queue<ChatEntry> _events = new();
    private ulong _serial;

    public ulong Serial => _serial;

    public static string CleanText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolConstants.ChatLimit * 2 ||
            Encoding.UTF8.GetByteCount(text) > ProtocolConstants.ChatMaxBytes)
            throw new FormatException("invalid chat text");
        int runes = 0;
        for (int i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var r) || ++runes > ProtocolConstants.ChatLimit ||
                Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw new FormatException("invalid chat text");
            i += r.Utf16SequenceLength;
        }
        return text.Trim();
    }

    public static string DisplayName(string name)
    {
        var sb = new StringBuilder(24);
        foreach (char c in name)
        {
            if (!char.IsControl(c)) sb.Append(c);
        }
        string trimmed = sb.ToString().Trim();
        if (trimmed.Length > 24) trimmed = trimmed[..24];
        var bytes = Encoding.UTF8.GetBytes(trimmed);
        if (bytes.Length > ProtocolConstants.MaxStr)
            trimmed = Encoding.UTF8.GetString(bytes, 0, ProtocolConstants.MaxStr);
        return string.IsNullOrWhiteSpace(trimmed) ? "Player" : trimmed;
    }

    public void Join(uint pid, string name, ReaderState reader)
    {
        reader.Start = _serial;
        Add(pid, null, ChatEventKind.Join, name, "");
    }

    public void Leave(uint pid, string name) => Add(pid, null, ChatEventKind.Leave, name, "");

    public void AddBroadcast(uint senderPid, string senderName, string text) =>
        Add(senderPid, null, ChatEventKind.Text, senderName, text);

    public void AddPrivate(uint recipientPid, string senderName, string text, uint senderPid = SystemSenderId) =>
        Add(senderPid, recipientPid, ChatEventKind.Text, senderName, text);

    private void Add(uint sender, uint? recipient, ChatEventKind kind, string name, string text)
    {
        _serial++;
        if (_events.Count >= HistoryLimit) _events.Dequeue();
        _events.Enqueue(new ChatEntry(_serial, sender, recipient, kind, DisplayName(name), text));
    }

    public ChatPagePacket? HandleSync(uint pid, string playerName, ReaderState reader,
        byte online, byte capacity, ChatAskPacket ask, double now,
        Func<string, bool> onIncomingText)
    {
        if (ask.Cursor > _serial || (ask.Number != 0) != (ask.Text.Length > 0))
            throw new FormatException("invalid chat poll");

        if (ask.Number != 0)
        {
            string cleaned = CleanText(ask.Text);
            if (ask.Number < reader.LastNumber)
                return null;
            if (ask.Number > reader.LastNumber)
            {
                reader.LastNumber = ask.Number;
                reader.Limited = now < reader.NextSend;
                if (!reader.Limited)
                {
                    reader.NextSend = now + 0.65;
                    if (onIncomingText(cleaned))
                        AddBroadcast(pid, playerName, cleaned);
                }
            }
        }

        ulong cursor = Math.Max(reader.Start, ask.Cursor);
        ChatEntry? next = null;
        foreach (var e in _events)
        {
            if (e.Serial <= cursor) continue;
            if (e.Recipient.HasValue && e.Recipient.Value != pid) continue;
            next = e;
            break;
        }

        if (next == null)
        {
            // Advance past invisible private events so the client cursor never stalls.
            return new ChatPagePacket(ask.Query, ask.Number, ask.Number != 0 && reader.Limited,
                online, capacity, Math.Max(cursor, _serial), 0, ChatEventKind.None);
        }

        return new ChatPagePacket(ask.Query, ask.Number, ask.Number != 0 && reader.Limited,
            online, capacity, next.Serial, next.Sender, next.Kind, next.Name, next.Text);
    }
}
