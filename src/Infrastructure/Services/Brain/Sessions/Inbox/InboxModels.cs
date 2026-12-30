using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

// Tråde inbox, client side. Contract: agentic-live-www docs/specs/sessions/inbox.md.

public static class InboxJson
{
    /// Relaxed escaping so `ø` stays `ø` on the socket line (§9.4 byte for byte).
    public static JsonSerializerOptions Options => SessionsJson.Options;

    public const string TokenScope = "sessions-inbox";
    public const int MaxTextChars = 4000;
    public const int MaxAgents = 200;
    public const int PollWaitSeconds = 25;
    public static readonly TimeSpan ReRegisterEvery = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ReceiptGrace = TimeSpan.FromMinutes(5);

    public static readonly Regex MessageId = new("^[a-z0-9]{16}$", RegexOptions.Compiled);
    public static readonly Regex ListenerId = new("^lsn-[0-9a-f]{16}$", RegexOptions.Compiled);
    public static readonly Regex LeaseNonce = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    public static string NewListenerId() => "lsn-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
}

/// §7.1. Wire values are the lower-case names.
public static class InboxStatus
{
    public const string Submitted = "submitted";
    public const string Held = "held";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
    public const string Uncertain = "uncertain";
}

/// §7.1 `reason` with `rejected`. No free text, ever.
public static class InboxReason
{
    public const string PolicyOff = "policy_off";
    public const string NotAllowed = "not_allowed";
    public const string SessionGone = "session_gone";
    public const string TargetInvalid = "target_invalid";
    public const string DeliveryUnsupported = "delivery_unsupported";
    public const string SocketUnavailable = "socket_unavailable";
    public const string TooLong = "too_long";
    public const string ListenerError = "listener_error";
}

public sealed class InboxAgent
{
    [JsonPropertyName("session")] public string Session { get; set; } = "";
    [JsonPropertyName("agentKind")] public string AgentKind { get; set; } = "claude";
    [JsonPropertyName("delivery")] public string Delivery { get; set; } = "peer";
}

public sealed class InboxRegistration
{
    [JsonPropertyName("v")] public int V { get; set; } = 1;
    [JsonPropertyName("listener")] public string Listener { get; set; } = "";
    [JsonPropertyName("agents")] public List<InboxAgent> Agents { get; set; } = [];
}

/// One leased message (§6.2). Holds the owner's text in memory only: never
/// journaled, never logged, never printed.
public sealed class InboxMessage
{
    public required string Id { get; init; }
    public required string Session { get; init; }
    public required string AgentKind { get; init; }
    public required string Delivery { get; init; }
    public required string Text { get; init; }
    public long CreatedAt { get; init; }
    public long ExpiresAt { get; init; }
    public required string LeaseNonce { get; init; }
    public long LeaseUntil { get; init; }

    /// Redacted on purpose: nothing may stringify the text by accident.
    public override string ToString() => $"inbox message {Id} ({Text.Length} chars)";
}

/// One line of `inbox-journal.jsonl` (§12.3): the latest line per id wins. No
/// text and nothing read from a transcript.
public sealed class InboxJournalEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("session")] public string Session { get; set; } = "";
    [JsonPropertyName("lease")] public string Lease { get; set; } = "";
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("procStart")] public string ProcStart { get; set; } = "";
    [JsonPropertyName("transcriptOffset")] public long TranscriptOffset { get; set; } = -1;

    /// leased → delivering → submitted → (held) → accepted | rejected | uncertain | expired.
    [JsonPropertyName("state")] public string State { get; set; } = "";

    /// The receipt status the server has confirmed (200 or 409), if any.
    [JsonPropertyName("posted")] public string? Posted { get; set; }

    [JsonPropertyName("reason")] public string? Reason { get; set; }

    /// True once nothing more will be sent for this id (final receipt done or abandoned).
    [JsonPropertyName("closed")] public bool Closed { get; set; }

    [JsonPropertyName("at")] public long At { get; set; }

    public InboxJournalEntry Copy() => (InboxJournalEntry)MemberwiseClone();
}

public static class InboxJournalState
{
    public const string Leased = "leased";
    public const string Delivering = "delivering";

    /// Bytes may have reached the socket: from here on, never write again.
    public static bool PastFirstByte(string state) => state is not (Leased or "");
}

/// `inbox-holder.json`: which program holds `.inbox.lock`.
public sealed class InboxHolder
{
    [JsonPropertyName("program")] public string Program { get; set; } = "";
    [JsonPropertyName("pid")] public int Pid { get; set; }
}
