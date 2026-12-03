using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChestCounter;

// ---- Squad sync ------------------------------------------------------------------------------------------------------
// A replay only holds what happened within about 150 m of the player who recorded it: the chests a teammate opens
// farther away are not in it. So each squadmate runs the counter too, and the counters share their own counts.
//
// How: the squad shares a code (16 characters, made by one of them, typed by the others). Each counter sends the
// figures of every match it counts (one small message, a few hundred bytes) to a relay, and reads what the others
// sent. The relay is ntfy (https://ntfy.sh, free, no account; the address can be changed for a self-hosted one).
// Everything is encrypted with a key made from the code (AES-256-GCM): the relay only sees unreadable bytes, and only
// someone with the code can read or write the squad's messages. The relay keeps messages 12 hours: a counter that was
// closed longer asks the others ("hello") and those that are open answer with their matches.
//
// What is shared, per match: the match id (the same for every player of the match), its start, mode, the player's
// Epic name and id, their chests, their time played, their placement, and the teammates seen in their replay (Epic
// name, id, chests seen). Nothing else.

/// <summary>A squad code: 16 characters (80 random bits), shown as XXXX-XXXX-XXXX-XXXX.</summary>
public static class SquadCode
{
    /// <summary>Crockford's base 32: no I, L, O or U (nothing to confuse when it is read out over voice chat).</summary>
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string Generate()
    {
        var chars = new char[16];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }
        return Format(new string(chars));
    }

    /// <summary>The code typed by a player, cleaned (case, spaces, dashes, O for 0...), or null when it is not one.</summary>
    public static string? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }
        var sb = new StringBuilder();
        foreach (var c in input.ToUpperInvariant())
        {
            var d = c switch { 'O' => '0', 'I' or 'L' => '1', _ => c };
            if (Alphabet.Contains(d))
            {
                sb.Append(d);
            }
            else if (char.IsLetterOrDigit(c))
            {
                return null; // a U, or a character from another alphabet: a typo, not a code
            }
        }
        return sb.Length == 16 ? Format(sb.ToString()) : null;
    }

    private static string Format(string raw) => $"{raw[..4]}-{raw[4..8]}-{raw[8..12]}-{raw[12..]}";

    /// <summary>Topic of the squad on the relay: derived from the code, says nothing about it.</summary>
    public static string Topic(string code) => "cc-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("ChestCounter squad topic v1|" + code))).ToLowerInvariant()[..40];

    /// <summary>Encryption key of the squad's messages (another hash of the code than the topic).</summary>
    public static byte[] Key(string code) => SHA256.HashData(Encoding.UTF8.GetBytes("ChestCounter squad key v1|" + code));
}

/// <summary>One player's figures for one match, as shared with the squad.</summary>
public sealed class SquadReport
{
    /// <summary>Match id: the same for every player of the match.</summary>
    public string SessionId { get; set; } = "";
    /// <summary>Who played: Epic id (else display name).</summary>
    public string Player { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime? StartUtc { get; set; }
    public string? Playlist { get; set; }
    public int Chests { get; set; }
    public int? ActiveSeconds { get; set; }
    public int? Placement { get; set; }
    /// <summary>Analysis version: a newer analysis of the same match replaces the older one.</summary>
    public int Version { get; set; }
    /// <summary>Teammates seen in this player's replay, with the chests seen (an estimate, used when they did not report).</summary>
    public List<SquadMate> Mates { get; set; } = new();

    public static SquadReport From(MatchRecord m) => new()
    {
        SessionId = m.SessionId,
        Player = Profiles.Key(m),
        Name = m.PlayerName ?? "",
        StartUtc = m.MatchStartUtc ?? m.AnalyzedAtUtc,
        Playlist = m.Playlist,
        Chests = m.ChestsOpened,
        ActiveSeconds = m.ActiveSeconds,
        Placement = m.Placement,
        Version = m.AnalyzerVersion,
        Mates = m.TeamChests.Select(t => new SquadMate { Id = string.IsNullOrEmpty(t.EpicId) ? null : t.EpicId, Name = t.Name, Chests = t.Chests, IsBot = t.IsBot }).ToList(),
    };

    /// <summary>What changes when the match is analyzed again (the report is sent again when it differs).</summary>
    [JsonIgnore] public string Fingerprint => $"{Chests}|{ActiveSeconds}|{Version}|{Mates.Sum(x => x.Chests)}";
}

public sealed class SquadMate
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public int Chests { get; set; }
    public bool IsBot { get; set; }

    [JsonIgnore] public string Key => !string.IsNullOrEmpty(Id) ? Id : "name:" + Name;
}

/// <summary>A squadmate, as known from their messages.</summary>
public sealed class SquadMember
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>What the counter keeps of its squad (squad.json, in the data folder).</summary>
public sealed class SquadState
{
    /// <summary>The topic this state belongs to (another code = another squad: the state starts over).</summary>
    public string Topic { get; set; } = "";
    /// <summary>Identifies this counter's own messages (they come back when the relay is read).</summary>
    public string InstallId { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Last message read on the relay: the next reading starts after it.</summary>
    public string? LastMessageId { get; set; }
    public DateTime? LastSyncUtc { get; set; }
    public DateTime JoinedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>The squadmates' reports (never this counter's own: those are in data.json).</summary>
    public List<SquadReport> Reports { get; set; } = new();
    public List<SquadMember> Members { get; set; } = new();
    /// <summary>Own reports already sent: "match|player" -> fingerprint.</summary>
    public Dictionary<string, string> Published { get; set; } = new();
    /// <summary>"Hello" messages already answered (relay message ids).</summary>
    public List<string> AnsweredHellos { get; set; } = new();
}

/// <summary>The player this counter speaks for (the profile shown).</summary>
public sealed record SquadIdentity(string Id, string Name);

/// <summary>
/// Shares this counter's matches with the squad and reads the squadmates' ones, on a background thread. The main loop
/// gives it the player's matches (<see cref="Share"/>) and reads what it knows (<see cref="Snapshot"/>).
/// </summary>
public sealed class SquadSync : IDisposable
{
    public const string DefaultServer = "https://ntfy.sh";

    /// <summary>Messages over 4 KB become attachments on ntfy: kept well below.</summary>
    private const int MaxMessageLength = 3600;

    /// <summary>Matches shared when joining, and at most when answering a "hello" (the relay is not a backup).</summary>
    private static readonly TimeSpan Backfill = TimeSpan.FromDays(30);
    private const int MaxBackfillReports = 120;

    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BusyPoll = TimeSpan.FromSeconds(8);

    /// <summary>After a match of the player, the squadmates' reports arrive within minutes: read the relay more often.</summary>
    private static readonly TimeSpan BusyFor = TimeSpan.FromMinutes(4);

    private static readonly JsonSerializerOptions WireJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The running sync (null with --once, or before the main loop starts it).</summary>
    public static SquadSync? Instance { get; private set; }

    private readonly Store _store;
    private readonly Action _changed;
    private readonly object _lock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly HttpClient _http;
    private readonly List<SquadReport> _outbox = new();
    private SquadState _state;
    private string? _code;
    private byte[]? _key;
    private string _server;
    private SquadIdentity? _me;
    private DateTime? _helloSince;
    private DateTime _busyUntil = DateTime.MinValue;
    private DateTime _retryAt = DateTime.MinValue;
    private volatile bool _stopped;
    private string? _lastError;

    public SquadSync(Store store, string? code, string? server, Action changed)
    {
        _store = store;
        _changed = changed;
        _server = CleanServer(server);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ChestCounter/{AppInfo.VersionText}");
        _state = store.LoadSquad() ?? new SquadState();
        SetCode(SquadCode.Normalize(code), backfill: false);
        Instance = this;
    }

    public static string CleanServer(string? server)
    {
        var s = (server ?? "").Trim().TrimEnd('/');
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && u.IsLoopback)) ? s : DefaultServer;
    }

    public string? Code { get { lock (_lock) return _code; } }
    public string Server { get { lock (_lock) return _server; } }

    public void Start() => new Thread(Loop) { IsBackground = true, Name = "SquadSync", Priority = ThreadPriority.BelowNormal }.Start();

    public void Dispose()
    {
        _stopped = true;
        _wake.Set();
        if (Instance == this)
        {
            Instance = null;
        }
    }

    /// <summary>Joins a squad (or creates one: a new code). Matches of the last 30 days are shared, the others are asked for theirs.</summary>
    public void Join(string code)
    {
        lock (_lock)
        {
            SetCode(code, backfill: true);
        }
        _wake.Set();
    }

    public void Leave()
    {
        lock (_lock)
        {
            SetCode(null, backfill: false);
        }
    }

    public void SetServer(string? server)
    {
        lock (_lock)
        {
            _server = CleanServer(server);
            _state.LastMessageId = null; // another relay: read everything it has
            _lastError = null;
        }
        _wake.Set();
    }

    private void SetCode(string? code, bool backfill)
    {
        _code = code;
        _key = code != null ? SquadCode.Key(code) : null;
        _outbox.Clear();
        _lastError = null;
        if (code == null)
        {
            _state = new SquadState();
            try { File.Delete(_store.SquadPath); } catch { }
            return;
        }
        var topic = SquadCode.Topic(code);
        if (_state.Topic != topic)
        {
            _state = new SquadState { Topic = topic, InstallId = _state.InstallId };
            backfill = true;
        }
        // At each start too: what the others sent while this counter was closed longer than the relay keeps it.
        _helloSince = backfill ? DateTime.UtcNow - Backfill : (_state.LastSyncUtc ?? DateTime.UtcNow - Backfill).AddHours(-1);
        Save();
    }

    /// <summary>
    /// The player's own matches (main loop, after each scan): those not sent yet, or changed since (analyzed again), are
    /// sent. Only the last 30 days, at most 120 at once. When a squadmate asked for the matches since a date ("hello"),
    /// those are sent again.
    /// </summary>
    public void Share(SquadIdentity? me, IEnumerable<SquadReport> mine)
    {
        var added = false;
        lock (_lock)
        {
            _me = me;
            if (_code == null || me == null)
            {
                return;
            }
            var from = DateTime.UtcNow - Backfill;
            var resend = _resendSince;
            _resendSince = null;
            var recent = mine
                .Where(r => r.Player == me.Id && (r.StartUtc ?? DateTime.MinValue) >= from)
                .OrderByDescending(r => r.StartUtc)
                .Take(MaxBackfillReports);
            foreach (var r in recent)
            {
                var key = r.SessionId + "|" + r.Player;
                var asked = resend != null && r.StartUtc >= resend;
                if ((!asked && _state.Published.GetValueOrDefault(key) == r.Fingerprint) || _outbox.Any(o => o.SessionId == r.SessionId && o.Player == r.Player && o.Fingerprint == r.Fingerprint))
                {
                    continue;
                }
                _outbox.RemoveAll(o => o.SessionId == r.SessionId && o.Player == r.Player);
                _outbox.Add(r);
                added = true;
            }
            if (added)
            {
                _busyUntil = DateTime.UtcNow + BusyFor;
            }
        }
        if (added)
        {
            _wake.Set();
        }
    }

    /// <summary>A copy of what the counter knows of the squad (safe to use on any thread).</summary>
    public SquadSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new SquadSnapshot(
                _code,
                _state.Reports.ToList(),
                _state.Members.ToList(),
                _state.LastSyncUtc,
                _lastError,
                _outbox.Count);
        }
    }

    private void Loop()
    {
        while (!_stopped)
        {
            var busy = false;
            try
            {
                busy = Tick();
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _lastError = Describe(ex);
                }
                _retryAt = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            }
            _wake.WaitOne(busy || DateTime.UtcNow < _busyUntil ? BusyPoll : IdlePoll);
        }
    }

    /// <summary>One round: send what waits, then read the relay. Returns true when more is waiting to be sent.</summary>
    private bool Tick()
    {
        string? code;
        string server, topic;
        lock (_lock)
        {
            code = _code;
            server = _server;
            topic = _state.Topic;
        }
        if (code == null || DateTime.UtcNow < _retryAt)
        {
            return false;
        }

        // 1) Send: a "hello" (asks the others for their matches), then the player's reports, a few per message.
        List<string> messages;
        List<SquadReport> sending;
        lock (_lock)
        {
            sending = _outbox.ToList();
            messages = new List<string>();
            if (_helloSince is DateTime since && _me != null)
            {
                messages.Add(Seal(new Wire { Kind = "h", From = _state.InstallId, Player = _me.Id, Name = _me.Name, Since = since }));
            }
            if (_me != null)
            {
                messages.AddRange(Bundle(sending, _me));
            }
        }
        foreach (var message in messages)
        {
            var response = _http.PostAsync($"{server}/{topic}", new StringContent(message, Encoding.ASCII, "text/plain")).GetAwaiter().GetResult();
            if ((int)response.StatusCode == 429)
            {
                _retryAt = DateTime.UtcNow + TimeSpan.FromMinutes(2); // too many messages: the relay asks to wait
                throw new HttpRequestException(L.T("le relais demande d'attendre (trop de messages)", "the relay asks to wait (too many messages)", "el relé pide esperar (demasiados mensajes)"));
            }
            response.EnsureSuccessStatusCode();
        }
        lock (_lock)
        {
            if (_code != code)
            {
                return false; // left or changed squad meanwhile
            }
            if (messages.Count > 0 && _me != null)
            {
                _helloSince = null;
            }
            foreach (var r in sending)
            {
                _state.Published[r.SessionId + "|" + r.Player] = r.Fingerprint;
                _outbox.RemoveAll(o => ReferenceEquals(o, r));
            }
            if (sending.Count > 0)
            {
                Save();
            }
        }

        // 2) Read what was sent since the last reading (everything the relay keeps, the first time).
        string? lastId;
        lock (_lock)
        {
            lastId = _state.LastMessageId;
        }
        var url = $"{server}/{topic}/json?poll=1&since={Uri.EscapeDataString(lastId ?? "all")}";
        var body = _http.GetStringAsync(url).GetAwaiter().GetResult();
        var changed = false;
        lock (_lock)
        {
            if (_code != code)
            {
                return false;
            }
            foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                changed |= Receive(line);
            }
            _state.LastSyncUtc = DateTime.UtcNow;
            _lastError = null;
            Save();
        }
        if (changed)
        {
            _changed();
        }
        lock (_lock)
        {
            return _outbox.Count > 0 || _helloSince != null;
        }
    }

    /// <summary>One line of the relay (a JSON event). Returns true when the squad's figures changed.</summary>
    private bool Receive(string line)
    {
        string? id, text;
        try
        {
            using var ev = JsonDocument.Parse(line);
            var root = ev.RootElement;
            if (!root.TryGetProperty("event", out var kind) || kind.GetString() != "message")
            {
                return false;
            }
            id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
            text = root.TryGetProperty("message", out var m) ? m.GetString() : null;
        }
        catch
        {
            return false;
        }
        if (id != null)
        {
            _state.LastMessageId = id;
        }
        var wire = text != null ? Open(text) : null;
        if (wire == null || wire.From == _state.InstallId || string.IsNullOrEmpty(wire.Player))
        {
            return false; // not a squad message (or not readable with this code), or this counter's own
        }
        var player = Clip(wire.Player, 64);
        var name = Clip(wire.Name, 40);
        var changed = false;
        var member = _state.Members.FirstOrDefault(x => x.Id == player);
        if (member == null)
        {
            member = new SquadMember { Id = player };
            _state.Members.Add(member);
            changed = true;
        }
        if (name.Length > 0 && member.Name != name)
        {
            member.Name = name;
            changed = true;
        }
        member.LastSeenUtc = DateTime.UtcNow;

        if (wire.Kind == "h" && id != null && !_state.AnsweredHellos.Contains(id))
        {
            // A squadmate asks for the matches they missed: answer with ours since then (bounded).
            _state.AnsweredHellos.Add(id);
            if (_state.AnsweredHellos.Count > 200)
            {
                _state.AnsweredHellos.RemoveRange(0, _state.AnsweredHellos.Count - 200);
            }
            // Share() sends them at the next pass of the main loop (woken by the change notification).
            var since = wire.Since is DateTime s && s > DateTime.UtcNow - Backfill ? s : DateTime.UtcNow - Backfill;
            _resendSince = _resendSince is DateTime pending && pending < since ? pending : since;
            return true;
        }
        foreach (var w in (wire.Reports ?? new()).Take(100))
        {
            var r = w.ToReport(player, name);
            if (r == null)
            {
                continue;
            }
            var existing = _state.Reports.FindIndex(x => x.SessionId == r.SessionId && x.Player == r.Player);
            if (existing >= 0)
            {
                if (_state.Reports[existing].Version > r.Version || _state.Reports[existing].Fingerprint == r.Fingerprint)
                {
                    continue;
                }
                _state.Reports[existing] = r;
            }
            else
            {
                _state.Reports.Add(r);
            }
            changed = true;
        }
        return changed;
    }

    /// <summary>A squadmate asked for the matches since this date: sent again by the next <see cref="Share"/>.</summary>
    private DateTime? _resendSince;

    /// <summary>The reports, a few per message (each message stays under the relay's size limit).</summary>
    private List<string> Bundle(List<SquadReport> reports, SquadIdentity me)
    {
        var result = new List<string>();
        var queue = new Queue<List<SquadReport>>();
        if (reports.Count > 0)
        {
            queue.Enqueue(reports);
        }
        while (queue.Count > 0)
        {
            var part = queue.Dequeue();
            var sealedText = Seal(new Wire { Kind = "r", From = _state.InstallId, Player = me.Id, Name = me.Name, Reports = part.Select(WireReport.From).ToList() });
            if (sealedText.Length <= MaxMessageLength || part.Count == 1)
            {
                result.Add(sealedText);
                continue;
            }
            queue.Enqueue(part.Take(part.Count / 2).ToList());
            queue.Enqueue(part.Skip(part.Count / 2).ToList());
        }
        return result;
    }

    // ---- Encryption: JSON -> deflate -> AES-256-GCM -> base 64 ("cc1:" + nonce + tag + data) ----

    private string Seal(Wire wire)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(wire, WireJson);
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            deflate.Write(plain);
        }
        var data = packed.ToArray();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[data.Length];
        using (var aes = new AesGcm(_key!, 16))
        {
            aes.Encrypt(nonce, data, cipher, tag);
        }
        var all = new byte[nonce.Length + tag.Length + cipher.Length];
        nonce.CopyTo(all, 0);
        tag.CopyTo(all, nonce.Length);
        cipher.CopyTo(all, nonce.Length + tag.Length);
        return "cc1:" + Convert.ToBase64String(all);
    }

    private Wire? Open(string text)
    {
        try
        {
            if (!text.StartsWith("cc1:", StringComparison.Ordinal) || text.Length > 8192)
            {
                return null;
            }
            var bytes = Convert.FromBase64String(text[4..]);
            if (bytes.Length < 28)
            {
                return null;
            }
            var cipher = bytes.AsSpan(28);
            var data = new byte[cipher.Length];
            using (var aes = new AesGcm(_key!, 16))
            {
                aes.Decrypt(bytes.AsSpan(0, 12), cipher, bytes.AsSpan(12, 16), data);
            }
            using var unpacked = new MemoryStream();
            using (var inflate = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
            {
                // A message is a few KB: anything much larger is not ours.
                var buffer = new byte[8192];
                int n;
                while ((n = inflate.Read(buffer)) > 0)
                {
                    unpacked.Write(buffer, 0, n);
                    if (unpacked.Length > 1 << 20)
                    {
                        return null;
                    }
                }
            }
            return JsonSerializer.Deserialize<Wire>(unpacked.ToArray(), WireJson);
        }
        catch
        {
            return null; // another squad's code, or garbage: ignored
        }
    }

    private void Save()
    {
        try
        {
            _store.SaveSquad(_state);
        }
        catch
        {
            // not critical: the squad's reports are read again from the relay or asked again
        }
    }

    private static string Clip(string? s, int max) => s == null ? "" : s.Length <= max ? s : s[..max];

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException h when h.StatusCode != null => L.T($"le relais a répondu {(int)h.StatusCode.Value}", $"the relay answered {(int)h.StatusCode.Value}", $"el relé respondió {(int)h.StatusCode.Value}"),
        HttpRequestException h => h.Message,
        TaskCanceledException => L.T("le relais ne répond pas", "the relay does not answer", "el relé no responde"),
        _ => ex.Message,
    };

    /// <summary>A message between counters (short property names: it travels a lot).</summary>
    private sealed class Wire
    {
        [JsonPropertyName("v")] public int V { get; set; } = 1;
        /// <summary>"r" = reports, "h" = hello (asks for the matches since <see cref="Since"/>).</summary>
        [JsonPropertyName("k")] public string Kind { get; set; } = "r";
        [JsonPropertyName("i")] public string From { get; set; } = "";
        [JsonPropertyName("p")] public string Player { get; set; } = "";
        [JsonPropertyName("n")] public string Name { get; set; } = "";
        [JsonPropertyName("s")] public DateTime? Since { get; set; }
        [JsonPropertyName("r")] public List<WireReport>? Reports { get; set; }
    }

    private sealed class WireReport
    {
        [JsonPropertyName("s")] public string Session { get; set; } = "";
        [JsonPropertyName("t")] public long? Start { get; set; }
        [JsonPropertyName("q")] public string? Playlist { get; set; }
        [JsonPropertyName("c")] public int Chests { get; set; }
        [JsonPropertyName("a")] public int? Active { get; set; }
        [JsonPropertyName("pl")] public int? Placement { get; set; }
        [JsonPropertyName("v")] public int Version { get; set; }
        [JsonPropertyName("m")] public List<WireMate>? Mates { get; set; }

        public static WireReport From(SquadReport r) => new()
        {
            Session = r.SessionId,
            Start = r.StartUtc is DateTime s ? new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)).ToUnixTimeSeconds() : null,
            Playlist = r.Playlist,
            Chests = r.Chests,
            Active = r.ActiveSeconds,
            Placement = r.Placement,
            Version = r.Version,
            Mates = r.Mates.Count > 0 ? r.Mates.Select(m => new WireMate { Id = m.Id, Name = m.Name, Chests = m.Chests, Bot = m.IsBot ? true : null }).ToList() : null,
        };

        /// <summary>Checked: a message can only come from someone with the code, but a broken counter must not break this one.</summary>
        public SquadReport? ToReport(string player, string name)
        {
            if (string.IsNullOrWhiteSpace(Session) || Session.Length > 100 || Chests is < 0 or > 1000)
            {
                return null;
            }
            return new SquadReport
            {
                SessionId = Session,
                Player = player,
                Name = name,
                StartUtc = Start is long t && t > 0 && t < 32503680000 ? DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime : null,
                Playlist = Clip(Playlist, 80),
                Chests = Chests,
                ActiveSeconds = Active is int a && a > 0 && a < 4 * 3600 ? a : null,
                Placement = Placement is int p && p > 0 && p <= 1000 ? p : null,
                Version = Version,
                Mates = (Mates ?? new()).Take(8).Select(m => new SquadMate { Id = m.Id is { Length: > 0 and <= 64 } ? m.Id : null, Name = Clip(m.Name, 40), Chests = Math.Clamp(m.Chests, 0, 1000), IsBot = m.Bot == true }).ToList(),
            };
        }
    }

    private sealed class WireMate
    {
        [JsonPropertyName("i")] public string? Id { get; set; }
        [JsonPropertyName("n")] public string Name { get; set; } = "";
        [JsonPropertyName("c")] public int Chests { get; set; }
        [JsonPropertyName("b")] public bool? Bot { get; set; }
    }
}

/// <summary>What the sync knows, copied for the main loop and the pages.</summary>
public sealed record SquadSnapshot(string? Code, List<SquadReport> Reports, List<SquadMember> Members, DateTime? LastSyncUtc, string? LastError, int Waiting);

/// <summary>One player of a squad match: their own count (they run the counter too) or what the replays saw of them.</summary>
public sealed record SquadPlayer(string Key, string Name, int Chests, bool Exact, bool IsMember, bool IsMe, int? ActiveSeconds);

/// <summary>A match played together by at least two members of the squad.</summary>
public sealed record SquadMatch(string SessionId, DateTime Start, string? Playlist, int? Placement, List<SquadPlayer> Players)
{
    public int Total => Players.Sum(p => p.Chests);

    /// <summary>Time the squad played: the longest time played among those who reported (the team is in the match until its last player is out).</summary>
    public int? Seconds => Players.Where(p => p.Exact && p.ActiveSeconds != null).Select(p => p.ActiveSeconds).Max();

    public double? PerMinute => Pace.PerMinute(Total, Seconds);

    /// <summary>Every member's count is their own (nobody is estimated from somebody else's replay).</summary>
    public bool AllExact => Players.Where(p => p.IsMember).All(p => p.Exact);
}

/// <summary>A member's share of the squad total.</summary>
public sealed record SquadMemberTotal(string Key, string Name, int Chests, int Matches, int ExactMatches, bool IsMe, DateTime? LastSeenUtc);

/// <summary>
/// The squad's figures. A match counts for the squad when at least two members of the squad played it on the same
/// team. Its total is every teammate's chests: a member's own count when their counter sent it (exact), else what the
/// replays of the others saw of them (lower: a chest more than 150 m away is not in them). Random teammates who are not
/// in the squad count too (seen in the replays): they opened chests for the team.
/// </summary>
public sealed class SquadStats
{
    public string Code { get; init; } = "";
    public List<SquadMatch> Matches { get; init; } = new();
    public List<SquadMemberTotal> Members { get; init; } = new();
    public DateTime? LastSyncUtc { get; init; }
    public string? LastError { get; init; }
    public int Waiting { get; init; }

    public int Total => Matches.Sum(m => m.Total);

    /// <summary>Part of the total counted by the players themselves (the rest is seen in someone else's replay).</summary>
    public int ExactChests => Matches.Sum(m => m.Players.Where(p => p.Exact).Sum(p => p.Chests));

    /// <summary>Squadmates known (the player not included).</summary>
    public int Mates => Members.Count(m => !m.IsMe);

    public SquadMatch? Last => Matches.FirstOrDefault();

    /// <summary>Squad matches since the counter was started (a match is at most about 25 minutes long).</summary>
    public List<SquadMatch> Session => Matches.Where(m => m.Start >= ReportWriter.SessionStartUtc.AddMinutes(-30)).ToList();

    /// <summary>All the squad's chests over all its minutes (matches whose time is known).</summary>
    public double? PerMinute
    {
        get
        {
            var timed = Matches.Where(m => m.Seconds is >= 60).ToList();
            return timed.Count == 0 ? null : Pace.PerMinute(timed.Sum(m => m.Total), timed.Sum(m => m.Seconds!.Value));
        }
    }

    /// <summary>The squad's figures for the profile shown, or null when the counter is in no squad.</summary>
    public static SquadStats? For(TrackerData view)
    {
        var snapshot = SquadSync.Instance?.Snapshot();
        if (snapshot?.Code == null)
        {
            return null;
        }
        var me = Identity(view);
        return Build(snapshot, me, view.Matches.Select(SquadReport.From).ToList());
    }

    /// <summary>The player the counter speaks for: the account of the profile shown (null before the first match).</summary>
    public static SquadIdentity? Identity(TrackerData view)
    {
        var latest = view.Matches.OrderByDescending(m => m.MatchStartUtc ?? m.AnalyzedAtUtc).FirstOrDefault();
        return latest == null ? null : new SquadIdentity(Profiles.Key(latest), latest.PlayerName ?? "");
    }

    public static SquadStats Build(SquadSnapshot snapshot, SquadIdentity? me, List<SquadReport> mine)
    {
        // Own matches from data.json win over what another PC of the same account sent.
        var reports = mine.Concat(snapshot.Reports.Where(r => !mine.Any(x => x.SessionId == r.SessionId && x.Player == r.Player))).ToList();
        var members = snapshot.Members.Select(m => m.Id).Concat(snapshot.Reports.Select(r => r.Player)).ToHashSet();
        if (me != null)
        {
            members.Add(me.Id);
        }
        var names = new Dictionary<string, string>();
        foreach (var m in snapshot.Members.Where(m => m.Name.Length > 0))
        {
            names[m.Id] = m.Name;
        }
        foreach (var r in reports.OrderBy(r => r.StartUtc).Where(r => r.Name.Length > 0))
        {
            names[r.Player] = r.Name;
        }
        if (me != null && me.Name.Length > 0)
        {
            names[me.Id] = me.Name;
        }

        var matches = new List<SquadMatch>();
        foreach (var group in reports.GroupBy(r => r.SessionId))
        {
            var players = new Dictionary<string, SquadPlayer>();
            foreach (var r in group)
            {
                players[r.Player] = new SquadPlayer(r.Player, names.GetValueOrDefault(r.Player, r.Name), r.Chests, true, members.Contains(r.Player), r.Player == me?.Id, r.ActiveSeconds);
            }
            foreach (var r in group)
            {
                foreach (var mate in r.Mates)
                {
                    // A replay without the teammate's Epic id: a squad member of the same name is that member.
                    var key = mate.Id ?? names.Where(kv => kv.Value == mate.Name && members.Contains(kv.Key)).Select(kv => kv.Key).FirstOrDefault() ?? mate.Key;
                    if (players.TryGetValue(key, out var known) && (known.Exact || known.Chests >= mate.Chests))
                    {
                        continue; // their own count, or a replay that saw more of them
                    }
                    var name = names.TryGetValue(key, out var n) ? n : mate.Name;
                    players[key] = new SquadPlayer(key, name, mate.Chests, false, members.Contains(key), key == me?.Id, null);
                }
            }
            if (players.Values.Count(p => p.IsMember) < 2)
            {
                continue; // not played together (a solo match, or with random teammates only)
            }
            var first = group.First();
            matches.Add(new SquadMatch(group.Key, group.Select(r => r.StartUtc).FirstOrDefault(s => s != null) ?? DateTime.MinValue, first.Playlist,
                group.Select(r => r.Placement).FirstOrDefault(p => p != null),
                players.Values.OrderByDescending(p => p.IsMember).ThenByDescending(p => p.Chests).ToList()));
        }
        matches.Sort((a, b) => b.Start.CompareTo(a.Start));

        var lastSeen = snapshot.Members.ToDictionary(m => m.Id, m => (DateTime?)m.LastSeenUtc);
        var totals = members
            .Select(id =>
            {
                var played = matches.Select(m => m.Players.FirstOrDefault(p => p.Key == id)).Where(p => p != null).ToList();
                return new SquadMemberTotal(id, names.GetValueOrDefault(id, id), played.Sum(p => p!.Chests), played.Count, played.Count(p => p!.Exact), id == me?.Id, id == me?.Id ? null : lastSeen.GetValueOrDefault(id));
            })
            .OrderByDescending(t => t.IsMe).ThenByDescending(t => t.Chests)
            .ToList();

        return new SquadStats
        {
            Code = snapshot.Code ?? "",
            Matches = matches,
            Members = totals,
            LastSyncUtc = snapshot.LastSyncUtc,
            LastError = snapshot.LastError,
            Waiting = snapshot.Waiting,
        };
    }
}
