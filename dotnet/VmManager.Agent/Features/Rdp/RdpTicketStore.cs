using System.Collections.Concurrent;
using System.Security.Cryptography;
using VmManager.Agent.Services.Rdp.Crypto;

namespace VmManager.Agent.Features.Rdp;

public sealed record RdpTicketIssue(string Username, string Secret, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"RdpTicketIssue {{ Username = {Username} }}";
}

public sealed record RdpTicketBinding(string VmName, string UserName);

public enum RdpTicketResult
{
    Accepted,
    Unknown,
    WrongVm,
}

/// <summary>
/// One-time RDP login tickets. A ticket is a throwaway proxy login (<c>rdpticket-&lt;id&gt;</c>) whose
/// password is a random secret; only the secret's NT hash is held, in memory, because NTLM cannot be
/// verified against a salted or SHA-256 hash. Tickets are bound to one VM and one user, expire quickly
/// and die with the process.
/// </summary>
public sealed class RdpTicketStore
{
    public const string UsernamePrefix = "rdpticket-";
    public const int DefaultTtlSeconds = 60;
    public const int MaxTtlSeconds = 300;
    public const int MaxFailedAttempts = 5;
    public const int MaxActivePerOwner = 20;

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new ConcurrentDictionary<
        string,
        Ticket
    >(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new object();

    public RdpTicketStore(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public int ActiveCount
    {
        get
        {
            PurgeExpired();
            return _tickets.Count;
        }
    }

    public static bool IsTicketUsername(string username) => ExtractTicketUsername(username) != null;

    public static string? ExtractTicketUsername(string username)
    {
        if (string.IsNullOrEmpty(username))
            return null;

        int separator = username.LastIndexOf('\\');
        string name = separator >= 0 ? username[(separator + 1)..] : username;
        return name.StartsWith(UsernamePrefix, StringComparison.OrdinalIgnoreCase) ? name : null;
    }

    public static int ClampTtlSeconds(int? requested)
    {
        if (requested is null)
            return DefaultTtlSeconds;
        return Math.Clamp(requested.Value, 1, MaxTtlSeconds);
    }

    public RdpTicketIssue? Issue(string vmName, string userName, string issuedBy, int? ttlSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmName);
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);

        lock (_gate)
        {
            PurgeExpired();
            int active = _tickets.Values.Count(t =>
                string.Equals(t.IssuedBy, issuedBy, StringComparison.OrdinalIgnoreCase)
            );
            if (active >= MaxActivePerOwner)
                return null;

            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            string secret = Base64Url(RandomNumberGenerator.GetBytes(32));
            string username = UsernamePrefix + id;
            DateTimeOffset expiresAt = _time.GetUtcNow().AddSeconds(ClampTtlSeconds(ttlSeconds));

            _tickets[username] = new Ticket(
                Md4.ComputeNtHash(secret),
                vmName,
                userName,
                issuedBy,
                expiresAt
            );
            return new RdpTicketIssue(username, secret, expiresAt);
        }
    }

    public byte[]? GetNtHash(string username)
    {
        string? name = ExtractTicketUsername(username);
        if (name == null || !_tickets.TryGetValue(name, out Ticket? ticket))
            return null;

        lock (_gate)
        {
            if (!IsLive(ticket))
            {
                _tickets.TryRemove(name, out _);
                return null;
            }
            return ticket.NtHash;
        }
    }

    public RdpTicketResult Peek(string username, string vmName, out RdpTicketBinding? binding)
    {
        binding = null;
        string? name = ExtractTicketUsername(username);
        if (name == null)
            return RdpTicketResult.Unknown;

        lock (_gate)
        {
            if (!_tickets.TryGetValue(name, out Ticket? ticket) || !IsLive(ticket))
            {
                _tickets.TryRemove(name, out _);
                return RdpTicketResult.Unknown;
            }

            if (!string.Equals(ticket.VmName, vmName, StringComparison.OrdinalIgnoreCase))
                return RdpTicketResult.WrongVm;

            binding = new RdpTicketBinding(ticket.VmName, ticket.UserName);
            return RdpTicketResult.Accepted;
        }
    }

    public RdpTicketResult TryConsume(string username, string vmName, out RdpTicketBinding? binding)
    {
        binding = null;
        string? name = ExtractTicketUsername(username);
        if (name == null)
            return RdpTicketResult.Unknown;

        lock (_gate)
        {
            if (!_tickets.TryGetValue(name, out Ticket? ticket) || !IsLive(ticket))
            {
                _tickets.TryRemove(name, out _);
                return RdpTicketResult.Unknown;
            }

            if (!string.Equals(ticket.VmName, vmName, StringComparison.OrdinalIgnoreCase))
                return RdpTicketResult.WrongVm;

            _tickets.TryRemove(name, out _);
            binding = new RdpTicketBinding(ticket.VmName, ticket.UserName);
            return RdpTicketResult.Accepted;
        }
    }

    public void RecordFailure(string username)
    {
        string? name = ExtractTicketUsername(username);
        if (name == null)
            return;

        lock (_gate)
        {
            if (!_tickets.TryGetValue(name, out Ticket? ticket))
                return;

            ticket.Failures++;
            if (ticket.Failures >= MaxFailedAttempts)
                _tickets.TryRemove(name, out _);
        }
    }

    public int PurgeExpired()
    {
        int removed = 0;
        lock (_gate)
        {
            foreach (KeyValuePair<string, Ticket> entry in _tickets)
            {
                if (!IsLive(entry.Value) && _tickets.TryRemove(entry.Key, out _))
                    removed++;
            }
        }
        return removed;
    }

    private bool IsLive(Ticket ticket) => ticket.ExpiresAt > _time.GetUtcNow();

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Ticket
    {
        public Ticket(
            byte[] ntHash,
            string vmName,
            string userName,
            string issuedBy,
            DateTimeOffset expiresAt
        )
        {
            NtHash = ntHash;
            VmName = vmName;
            UserName = userName;
            IssuedBy = issuedBy;
            ExpiresAt = expiresAt;
        }

        public byte[] NtHash { get; }
        public string VmName { get; }
        public string UserName { get; }
        public string IssuedBy { get; }
        public DateTimeOffset ExpiresAt { get; }
        public int Failures { get; set; }
    }
}
