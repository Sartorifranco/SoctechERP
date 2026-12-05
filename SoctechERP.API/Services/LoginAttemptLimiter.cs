using System.Net;
using System.Net.Sockets;

namespace SoctechERP.API.Services
{
    // Counts sign-in attempts per account and per source address. A slot is
    // reserved before the password is checked, so concurrent guesses cannot
    // all pass the limit before any failure is recorded.
    public class LoginAttemptLimiter
    {
        public const int MaxFailedAttempts = 5;
        public static readonly TimeSpan LockoutPeriod = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

        private readonly object _gate = new();
        private readonly Dictionary<string, Counter> _counters = new(StringComparer.Ordinal);
        private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

        private sealed class Counter
        {
            public int Attempts;
            public DateTimeOffset ExpiresAt;
        }

        public static string AccountKey(Guid? userId, string username)
        {
            return userId.HasValue
                ? "user:" + userId.Value.ToString("N")
                : "name:" + (username ?? string.Empty).Trim().ToUpperInvariant();
        }

        public static string AddressKey(IPAddress? address)
        {
            if (address == null) return "ip:unknown";
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // A single client usually controls a whole /64.
                var bytes = address.GetAddressBytes();
                Array.Clear(bytes, 8, 8);
                return "ip6:" + new IPAddress(bytes);
            }

            return "ip:" + address;
        }

        public bool TryReserve(string key, out TimeSpan retryAfter)
        {
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                Sweep(now);

                if (!_counters.TryGetValue(key, out var counter) || counter.ExpiresAt <= now)
                {
                    counter = new Counter();
                    _counters[key] = counter;
                }

                if (counter.Attempts >= MaxFailedAttempts)
                {
                    retryAfter = counter.ExpiresAt - now;
                    return false;
                }

                counter.Attempts++;
                counter.ExpiresAt = now + LockoutPeriod;
                retryAfter = TimeSpan.Zero;
                return true;
            }
        }

        // Gives back a reserved slot that did not end in a failed password check.
        public void Release(string key)
        {
            lock (_gate)
            {
                if (!_counters.TryGetValue(key, out var counter)) return;
                counter.Attempts--;
                if (counter.Attempts <= 0) _counters.Remove(key);
            }
        }

        public void Reset(string key)
        {
            lock (_gate)
            {
                _counters.Remove(key);
            }
        }

        private void Sweep(DateTimeOffset now)
        {
            if (now < _nextSweep) return;
            _nextSweep = now + SweepInterval;

            var expired = _counters.Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToList();
            foreach (var key in expired) _counters.Remove(key);
        }
    }
}
