using System.Text;

namespace TswMp.Client;

public interface IModMailbox
{
    string RunDirectory { get; }
    long LogSize();
    string ReadLogSince(long offset);
    bool WriteFile(string name, string text);
    Task<string?> AskAsync(string command, string expect, double timeoutSeconds = 3.0,
        Func<bool>? guard = null, CancellationToken ct = default);
}

/// <summary>File IPC mailbox with UE4SS Lua mod (cmd.txt / cmd.lock / mod.log / target-*.txt).</summary>
public sealed class ModMailbox : IModMailbox
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string RunDirectory { get; }
    public string LogPath { get; }

    public ModMailbox(string runDirectory)
    {
        RunDirectory = Path.GetFullPath(runDirectory);
        Directory.CreateDirectory(RunDirectory);
        LogPath = Path.Combine(RunDirectory, "mod.log");
    }

    public long LogSize()
    {
        try { return new FileInfo(LogPath).Length; }
        catch { return 0; }
    }

    public string ReadLogSince(long offset)
    {
        try
        {
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset > fs.Length) return "";
            fs.Seek(offset, SeekOrigin.Begin);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch { return ""; }
    }

    public bool WriteFile(string name, string text)
    {
        Directory.CreateDirectory(RunDirectory);
        string target = Path.Combine(RunDirectory, name);
        string temp = Path.Combine(RunDirectory, $"{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { return false; }

        int attempts = name.StartsWith("target-", StringComparison.Ordinal) ? 1 : 20;
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return true;
            }
            catch (IOException)
            {
                if (attempts > 1) Thread.Sleep(5);
            }
            catch (UnauthorizedAccessException)
            {
                if (attempts > 1) Thread.Sleep(5);
            }
        }
        try { File.Delete(temp); } catch { }
        return false;
    }

    public async Task<string?> AskAsync(string command, string expect, double timeoutSeconds = 3.0,
        Func<bool>? guard = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            double deadline = GameClock.MonotonicSeconds() + timeoutSeconds;
            string lockPath = Path.Combine(RunDirectory, "cmd.lock");
            FileStream? lockHandle = null;
            try
            {
                while (true)
                {
                    try
                    {
                        lockHandle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        break;
                    }
                    catch (IOException)
                    {
                        if (GameClock.MonotonicSeconds() >= deadline) return null;
                        await Task.Delay(25, ct);
                    }
                }
                if (guard != null && !guard()) return null;
                return await RequestLockedAsync(command, expect, timeoutSeconds, ct);
            }
            finally
            {
                lockHandle?.Dispose();
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string?> RequestLockedAsync(string command, string expect, double timeoutSeconds, CancellationToken ct)
    {
        long last = 0;
        try
        {
            string existing = File.ReadAllText(Path.Combine(RunDirectory, "cmd.txt"));
            var first = existing.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (first.Length > 0) long.TryParse(first[0], out last);
        }
        catch { }

        long number = last + 1;
        long offset = LogSize();
        if (!WriteFile("cmd.txt", $"{number} {command}\n")) return null;

        string normalized = string.Join(' ', command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string echo = $"> {number} {normalized}";
        double end = GameClock.MonotonicSeconds() + timeoutSeconds;
        int delayMs = 12;

        while (GameClock.MonotonicSeconds() < end)
        {
            await Task.Delay(delayMs, ct);
            delayMs = Math.Min(50, delayMs + 8);
            string chunk = ReadLogSince(offset);
            int lastNl = chunk.LastIndexOf('\n');
            if (lastNl < 0) continue;
            bool matched = false;
            foreach (string rawLine in chunk[..lastNl].Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Contains(" > ", StringComparison.Ordinal))
                {
                    if (matched) return null;
                    matched = line.EndsWith(" " + echo, StringComparison.Ordinal);
                    continue;
                }
                if (!matched) continue;
                if (line.Contains(expect, StringComparison.Ordinal) || line.Contains(" error: ", StringComparison.Ordinal))
                    return line;
            }
        }
        return null;
    }
}
