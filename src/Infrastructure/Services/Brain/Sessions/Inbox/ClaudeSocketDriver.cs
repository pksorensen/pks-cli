using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

public enum SocketWriteOutcome
{
    /// The whole line went out.
    Written,

    /// Nothing went out: connect refused or timed out.
    NotConnected,

    /// The write failed after connecting: some bytes may have arrived.
    Partial,
}

/// Writes one message into a running Claude Code session's cross-session
/// messaging socket (§9.4). No auth line (the listener never has the session's
/// token), no sender or permission claim, nothing read back.
public sealed class ClaudeSocketDriver
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    /// The delivered content: `[agentics:<id>] <text>`. Because it always starts
    /// with `[`, a leading `/` or `!` in the text can never become a command.
    public static string Content(string id, string text)
    {
        if (!InboxJson.MessageId.IsMatch(id)) throw new ArgumentException("bad message id", nameof(id));
        return $"[agentics:{id}] {text}";
    }

    /// The exact bytes written: one JSON object and a newline.
    public static byte[] Line(string id, string text)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("type", "user");
            w.WritePropertyName("message");
            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WriteString("content", Content(id, text));
            w.WriteEndObject();
            w.WriteEndObject();
        }

        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    /// Local checks the server already made, repeated because the listener trusts nothing it receives.
    public static string? Refuse(InboxMessage m)
    {
        if (!InboxJson.MessageId.IsMatch(m.Id)) return InboxReason.ListenerError;
        if (m.AgentKind != "claude" || m.Delivery != "peer") return InboxReason.DeliveryUnsupported;
        if (m.Text.Length == 0) return InboxReason.ListenerError;
        if (m.Text.EnumerateRunes().Count() > InboxJson.MaxTextChars) return InboxReason.TooLong;
        return null;
    }

    /// Connect, write the line, close. <paramref name="beforeFirstByte"/> runs after the
    /// connect succeeded and before any byte is sent (the journal's `delivering`).
    public async Task<SocketWriteOutcome> WriteAsync(string socketPath, byte[] line, Action beforeFirstByte, CancellationToken ct = default)
    {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), connectCts.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            return SocketWriteOutcome.NotConnected;
        }

        beforeFirstByte();
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(WriteTimeout);
            var sent = 0;
            while (sent < line.Length)
            {
                var n = await sock.SendAsync(line.AsMemory(sent), SocketFlags.None, writeCts.Token);
                if (n <= 0) return SocketWriteOutcome.Partial;
                sent += n;
            }

            try { sock.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
            return SocketWriteOutcome.Written;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            return SocketWriteOutcome.Partial;
        }
    }
}

public enum TranscriptEvidence { None, Held, Accepted }

/// Reads the session's own transcript locally for proof of what happened to a
/// message (§9.5, probe of 2026-12-29). Nothing it reads leaves this class but
/// the verdict.
public static class ClaudeTranscript
{
    public const string PeerHeader = "Another Claude session sent a message";

    /// `~/.claude/projects/<slug>/<sessionId>.jsonl`, the slug derived from cwd
    /// first, then any project dir holding that file.
    public static string? Locate(string home, string sessionId, string cwd)
    {
        if (!SessionsJson.IdPattern.IsMatch(sessionId)) return null;
        var projects = Path.Combine(home, ".claude", "projects");
        if (SlugPath(home, sessionId, cwd) is { } bySlug && File.Exists(bySlug)) return bySlug;

        if (!Directory.Exists(projects)) return null;
        try
        {
            foreach (var d in Directory.EnumerateDirectories(projects))
            {
                var p = Path.Combine(d, sessionId + ".jsonl");
                if (File.Exists(p)) return p;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return null;
    }

    /// Where Claude Code puts a session started in <paramref name="cwd"/>. The file may not exist.
    public static string? SlugPath(string home, string sessionId, string cwd)
    {
        if (cwd.Length == 0 || !SessionsJson.IdPattern.IsMatch(sessionId)) return null;
        var slug = System.Text.RegularExpressions.Regex.Replace(cwd, "[^A-Za-z0-9]", "-");
        return Path.Combine(home, ".claude", "projects", slug, sessionId + ".jsonl");
    }

    public static long Size(string? path)
    {
        if (path is null) return -1;
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }

    /// Scans complete lines from <paramref name="offset"/>. Returns the strongest evidence
    /// found and the offset just past the last complete line read.
    public static (TranscriptEvidence Evidence, long Offset) Scan(string path, long offset, string id)
    {
        var best = TranscriptEvidence.None;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset < 0 || offset > fs.Length) offset = 0;
            fs.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[fs.Length - offset];
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }

            if (read == 0) return (best, offset);
            var lastNl = Array.LastIndexOf(buf, (byte)'\n', read - 1);
            if (lastNl < 0) return (best, offset);
            var text = Encoding.UTF8.GetString(buf, 0, lastNl + 1);
            foreach (var line in text.Split('\n'))
            {
                var e = Classify(line, id);
                if (e > best) best = e;
                if (best == TranscriptEvidence.Accepted) break;
            }

            return (best, offset + lastNl + 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (best, offset); }
    }

    /// One transcript line → evidence for message <paramref name="id"/>. Structured
    /// shapes only; a bare substring (an assistant echo, an api-request blob) never counts.
    public static TranscriptEvidence Classify(string line, string id)
    {
        if (line.Length == 0 || !line.Contains(id, StringComparison.Ordinal)) return TranscriptEvidence.None;
        var prefix = $"[agentics:{id}] ";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return TranscriptEvidence.None;
            var type = SessionLiveState.Str(r, "type");

            if (type == "user" && OriginKind(r) == "peer" && SessionLiveState.Str(r, "turnOrigin") == "peer"
                && r.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            {
                foreach (var content in ContentStrings(msg))
                {
                    var h = content.IndexOf(PeerHeader, StringComparison.Ordinal);
                    if (h < 0) continue;
                    var nl = content.IndexOf('\n', h);
                    // The id line must be the line right after the header, not anywhere in the body.
                    if (nl > h && string.CompareOrdinal(content, nl + 1, prefix, 0, prefix.Length) == 0) return TranscriptEvidence.Accepted;
                }

                return TranscriptEvidence.None;
            }

            if (type == "attachment" && r.TryGetProperty("attachment", out var att) && att.ValueKind == JsonValueKind.Object
                && SessionLiveState.Str(att, "type") == "queued_command" && OriginKind(att) == "peer"
                && SessionLiveState.Str(att, "prompt").StartsWith(prefix, StringComparison.Ordinal))
                return TranscriptEvidence.Accepted;

            // Bypass session: "Held peer message — … preview: «agentics:<id> …»" (brackets stripped).
            if (type == "system" && SessionLiveState.Str(r, "subtype") == "informational"
                && SessionLiveState.Str(r, "content") is var c
                && c.StartsWith("Held peer message", StringComparison.Ordinal)
                && c.Contains($"«agentics:{id} ", StringComparison.Ordinal))
                return TranscriptEvidence.Held;
        }
        catch (JsonException) { }

        return TranscriptEvidence.None;
    }

    private static string OriginKind(JsonElement el) =>
        el.TryGetProperty("origin", out var o) && o.ValueKind == JsonValueKind.Object ? SessionLiveState.Str(o, "kind") : "";

    private static IEnumerable<string> ContentStrings(JsonElement msg)
    {
        if (!msg.TryGetProperty("content", out var c)) yield break;
        if (c.ValueKind == JsonValueKind.String) yield return c.GetString() ?? "";
        else if (c.ValueKind == JsonValueKind.Array)
            foreach (var part in c.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && SessionLiveState.Str(part, "type") == "text")
                    yield return SessionLiveState.Str(part, "text");
    }
}
