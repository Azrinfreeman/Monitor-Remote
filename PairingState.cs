using System.Net;
using System.Security.Cryptography;

sealed class PairingState {
    sealed record Pending(string Address, string Label, DateTimeOffset Requested, string? Token = null, bool Denied = false);
    sealed class Session {
        public DateTimeOffset? Expiry { get; set; }
        public string Id { get; }
        public string Address { get; }
        public string Label { get; }
        public bool Remote { get; }
        public DateTimeOffset Started { get; }
        public DateTimeOffset LastSeen { get; set; }
        public Session(DateTimeOffset? expiry, string id, string address, string label, bool remote, DateTimeOffset started) {
            Expiry = expiry;
            Id = id;
            Address = address;
            Label = label;
            Remote = remote;
            Started = started;
            LastSeen = started;
        }
    }

    public static readonly TimeSpan LanLifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan RemoteLifetime = TimeSpan.FromHours(2);
    public static readonly TimeSpan ApprovalWindow = TimeSpan.FromMinutes(2);

    readonly TimeProvider clock;
    readonly Action<string>? audit;
    readonly object sync = new();
    readonly Dictionary<string, Session> sessions = new();
    readonly Dictionary<string, Pending> pending = new();
    readonly Dictionary<string, (DateTimeOffset Start, int Count)> attempts = new();
    string code = "";
    DateTimeOffset expires;
    bool persistentSessions;

    public event Action<string?>? Revoked;
    // Lock order: PowerGate, then sync. Notifications run outside sync but inside PowerGate.
    public object PowerGate { get; } = new();
    public event Action<string?>? PcRevoked;

    public bool PersistentSessions {
        get {
            lock (sync) {
                return persistentSessions;
            }
        }
    }

    public PairingState(TimeProvider? clock = null, Action<string>? audit = null, bool persistentSessions = true) {
        this.clock = clock ?? TimeProvider.System;
        this.audit = audit;
        this.persistentSessions = persistentSessions;
        Renew(false);
    }

    public void SetPersistentSessions(bool enabled) {
        lock (sync) {
            persistentSessions = enabled;
            if (!enabled) {
                var now = clock.GetUtcNow();
                foreach (var session in sessions.Values) {
                    if (session.Expiry == null) {
                        var lifetime = session.Remote ? RemoteLifetime : LanLifetime;
                        session.Expiry = now.Add(lifetime);
                    }
                }
            }
        }
        audit?.Invoke("session-policy " + (enabled ? "persistent" : "finite"));
    }

    // Loopback and private IPv4 count as the home network; everything else (tailnet, mobile data) needs approval on the PC.
    // Local-only policy: the server answers only the PC itself and devices on its private network, unless MONITOR_ALLOW_REMOTE=1 is set.
    public static bool PeerAllowed(IPAddress? address, bool allowRemote) => allowRemote || IsLan(address);

    public static bool RequestAllowed(IPAddress? address, bool allowRemote, bool isHttps) {
        if (!PeerAllowed(address, allowRemote)) {
            return false;
        }
        // Remote (non-LAN) access requires HTTPS so persistent session cookies are never sent in plain text.
        if (!isHttps && !IsLan(address)) {
            return false;
        }
        return true;
    }

    public static bool IsLan(IPAddress? address) {
        if (address == null) {
            return false;
        }
        if (address.IsIPv4MappedToIPv6) {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address)) {
            return true;
        }
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) {
            return false;
        }
        var b = address.GetAddressBytes();
        if (b[0] == 10) {
            return true;
        }
        if (b[0] == 192 && b[1] == 168) {
            return true;
        }
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) {
            return true;
        }
        return false;
    }

    public ManagementReply Status() {
        lock (sync) {
            Expire();
            var pendingList = new List<PendingPairing>();
            foreach (var pair in pending) {
                if (pair.Value.Token == null && !pair.Value.Denied) {
                    pendingList.Add(new PendingPairing(pair.Key, pair.Value.Address, pair.Value.Label, pair.Value.Requested));
                }
            }
            var sessionList = new List<SessionView>();
            foreach (var session in sessions.Values) {
                sessionList.Add(new SessionView(
                    session.Id,
                    session.Address,
                    session.Label,
                    session.Remote,
                    session.Started,
                    session.Expiry,
                    session.LastSeen,
                    session.Expiry == null
                ));
            }
            return new ManagementReply(
                1,
                true,
                code,
                expires,
                Pending: pendingList.ToArray(),
                Sessions: sessionList.ToArray(),
                PersistentSessions: persistentSessions
            );
        }
    }

    public ManagementReply Renew(bool revoke) {
        lock (PowerGate) {
            ManagementReply reply;
            lock (sync) {
                var old = code;
                do {
                    code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
                } while (code == old);
                expires = clock.GetUtcNow().AddMinutes(10);
                attempts.Clear();
                if (revoke) {
                    sessions.Clear();
                    pending.Clear();
                }
                reply = Status();
            }
            if (revoke) {
                audit?.Invoke("revoke-all");
                PcRevoked?.Invoke(null);
                Revoked?.Invoke(null);
            }
            return reply;
        }
    }

    bool Throttled(string address, bool remote, DateTimeOffset now) {
        attempts.TryGetValue(address, out var old);
        var entry = now - old.Start > TimeSpan.FromMinutes(10) ? (now, 1) : (old.Start, old.Count + 1);
        attempts[address] = entry;
        var limit = remote ? 5 : 10;
        return entry.Item2 > limit;
    }

    string Issue(string address, string label, bool remote, DateTimeOffset now) {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        DateTimeOffset? expiry = null;
        if (!persistentSessions) {
            expiry = now.Add(remote ? RemoteLifetime : LanLifetime);
        }
        sessions[token] = new Session(expiry, Convert.ToHexString(RandomNumberGenerator.GetBytes(4)), address, label, remote, now);
        return token;
    }

    // LAN clients: immediate token. Returns 200, 401 or 429.
    public int Pair(string address, string input, out string? token, string label = "") {
        lock (sync) {
            token = null;
            var now = clock.GetUtcNow();
            if (Throttled(address, false, now)) {
                audit?.Invoke($"pair-throttled {address}");
                return 429;
            }
            if (now > expires || input != code) {
                audit?.Invoke($"pair-failed {address}");
                return 401;
            }
            token = Issue(address, label, false, now);
            audit?.Invoke($"pair {address} lan");
            return 200;
        }
    }

    // Remote clients: a correct code only opens an approval request. Returns 202, 401 or 429.
    public int PairRemote(string address, string input, string label, out string? requestId) {
        lock (sync) {
            requestId = null;
            var now = clock.GetUtcNow();
            Expire();
            if (Throttled(address, true, now)) {
                audit?.Invoke($"pair-throttled {address} remote");
                return 429;
            }
            if (now > expires || input != code) {
                audit?.Invoke($"pair-failed {address} remote");
                return 401;
            }
            var openPending = 0;
            foreach (var entry in pending.Values) {
                if (entry.Token == null && !entry.Denied) {
                    openPending++;
                }
            }
            if (openPending >= 3) {
                return 429;
            }
            requestId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var safeLabel = label.Length > 60 ? label[..60] : label;
            pending[requestId] = new Pending(address, safeLabel, now);
            audit?.Invoke($"pair-requested {address} remote");
            return 202;
        }
    }

    public int Poll(string requestId, string address, out string? token) {
        lock (sync) {
            token = null;
            Expire();
            if (!pending.TryGetValue(requestId, out var entry) || entry.Address != address) {
                return 404;
            }
            if (entry.Denied) {
                pending.Remove(requestId);
                return 403;
            }
            if (entry.Token == null) {
                return 202;
            }
            token = entry.Token;
            pending.Remove(requestId);
            return 200;
        }
    }

    public bool Decide(string requestId, bool approve) {
        lock (sync) {
            Expire();
            if (!pending.TryGetValue(requestId, out var entry) || entry.Token != null || entry.Denied) {
                return false;
            }
            var now = clock.GetUtcNow();
            if (approve) {
                pending[requestId] = entry with { Token = Issue(entry.Address, entry.Label, true, now) };
            } else {
                pending[requestId] = entry with { Denied = true };
            }
            var decision = approve ? "approved" : "denied";
            audit?.Invoke($"{decision} {entry.Address} remote");
            return true;
        }
    }

    void Expire() {
        var now = clock.GetUtcNow();
        foreach (var key in pending.Where(p => now - p.Value.Requested > ApprovalWindow).Select(p => p.Key).ToArray()) {
            if (pending[key].Token is { } t) {
                sessions.Remove(t);
            }
            pending.Remove(key);
        }
        foreach (var key in sessions.Where(s => s.Value.Expiry != null && s.Value.Expiry <= now).Select(s => s.Key).ToArray()) {
            sessions.Remove(key);
        }
    }

    bool IsSessionActive(Session session, DateTimeOffset now) {
        return session.Expiry == null || session.Expiry > now;
    }

    public bool Valid(string token) {
        lock (sync) {
            var now = clock.GetUtcNow();
            if (sessions.TryGetValue(token, out var session) && IsSessionActive(session, now)) {
                session.LastSeen = now;
                return true;
            }
            return false;
        }
    }

    public string? SessionId(string token) {
        lock (sync) {
            var now = clock.GetUtcNow();
            if (sessions.TryGetValue(token, out var session) && IsSessionActive(session, now)) {
                session.LastSeen = now;
                return session.Id;
            }
            return null;
        }
    }

    public void Logout(string token) {
        lock (sync) {
            sessions.Remove(token);
        }
        audit?.Invoke("logout");
        Revoked?.Invoke(token);
    }

    public bool RevokeSession(string id) {
        lock (PowerGate) {
            string? token;
            lock (sync) {
                token = sessions.FirstOrDefault(s => s.Value.Id == id).Key;
                if (token == null) {
                    return false;
                }
                sessions.Remove(token);
            }
            audit?.Invoke("revoke-session " + id);
            PcRevoked?.Invoke(id);
            Revoked?.Invoke(token);
            return true;
        }
    }
}
