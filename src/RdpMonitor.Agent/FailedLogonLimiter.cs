using RdpMonitor.Shared;

namespace RdpMonitor.Agent;

/// <summary>
/// Password guessing over the network can write hundreds of failed logons per minute. Per source address and
/// minute the first <see cref="PerAddress"/> are passed on one by one; the rest are counted (with the user names
/// tried) and sent as one summary event when the minute is over. Over all addresses at most <see cref="Total"/>
/// single events per minute (audit finding 3: the queue on the monitored server cannot grow without limit).
/// </summary>
public class FailedLogonLimiter
{
    public const int PerAddress = 10;
    public const int Total = 200;
    private const int MaxUsersListed = 10;
    private const int MaxSummaries = 50;

    private sealed class Held
    {
        public int Count;
        public readonly List<string> Users = new();
        /// <summary>All different user names (up to 10,000), to say how many more there were.</summary>
        public readonly HashSet<string> AllUsers = new(StringComparer.OrdinalIgnoreCase);
        public int MoreUsers => AllUsers.Count - Users.Count;
        public DateTimeOffset First = DateTimeOffset.MaxValue;
    }

    private readonly object _lock = new();
    private DateTime _windowStart = DateTime.UtcNow;
    private int _total;
    private readonly Dictionary<string, int> _perAddress = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Held> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True: send this event now. False: it was counted into the summary.</summary>
    public bool Pass(RdpEventDto evt)
    {
        if (evt.EventType != RdpEventType.RdpLogonFailed) return true;
        var key = evt.SourceIp ?? "";
        lock (_lock)
        {
            var n = _perAddress.GetValueOrDefault(key);
            if (n < PerAddress && _total < Total)
            {
                _perAddress[key] = n + 1;
                _total++;
                return true;
            }
            if (!_held.TryGetValue(key, out var h)) h = _held[key] = new Held();
            h.Count++;
            if (evt.Timestamp < h.First) h.First = evt.Timestamp;
            if (!string.IsNullOrEmpty(evt.Username) && h.AllUsers.Count < 10_000 && h.AllUsers.Add(evt.Username) && h.Users.Count < MaxUsersListed)
                h.Users.Add(evt.Username);
            return false;
        }
    }

    /// <summary>When the minute is over: one summary event per address that was held back, and a new window.</summary>
    public List<RdpEventDto> TakeSummaries(DateTime now)
    {
        lock (_lock)
        {
            var result = new List<RdpEventDto>();
            if (now - _windowStart < TimeSpan.FromMinutes(1)) return result;

            foreach (var (address, h) in _held.OrderByDescending(kv => kv.Value.Count).Take(MaxSummaries))
            {
                var users = h.Users.Count == 0 ? "" : $" Users tried: {string.Join(", ", h.Users)}{(h.MoreUsers > 0 ? $" and {h.MoreUsers} more" : "")}.";
                result.Add(new RdpEventDto
                {
                    EventType = RdpEventType.RdpLogonFailed,
                    SourceIp = address.Length == 0 ? null : address,
                    Username = h.Users.FirstOrDefault(),
                    Timestamp = h.First == DateTimeOffset.MaxValue ? DateTimeOffset.UtcNow : h.First,
                    Details = $"SUMMARY: {h.Count} more failed logon(s) from this address within one minute (not sent one by one).{users}",
                });
            }
            if (_held.Count > MaxSummaries)
            {
                var rest = _held.OrderByDescending(kv => kv.Value.Count).Skip(MaxSummaries).ToList();
                result.Add(new RdpEventDto
                {
                    EventType = RdpEventType.RdpLogonFailed,
                    Timestamp = DateTimeOffset.UtcNow,
                    Details = $"SUMMARY: {rest.Sum(kv => kv.Value.Count)} more failed logon(s) from {rest.Count} other address(es) within one minute.",
                });
            }

            _windowStart = now;
            _total = 0;
            _perAddress.Clear();
            _held.Clear();
            return result;
        }
    }
}
