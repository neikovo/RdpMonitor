using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace RdpMonitor.Server.Services;

/// <summary>
/// The step between "password accepted" and "code accepted": a short-lived, encrypted cookie that only says
/// "the password was right a moment ago". It allows at most <see cref="MaxAttempts"/> codes, then the password
/// must be entered again. Lives 5 minutes.
/// </summary>
public class PendingSignIn
{
    public const int MaxAttempts = 5;
    private const string CookieName = "RdpMonitor.Pending";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _protector;
    private readonly ConcurrentDictionary<string, (int Attempts, DateTime Expires)> _open = new();

    public PendingSignIn(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("RdpMonitor.PendingSignIn").ToTimeLimitedDataProtector();
    }

    public void Start(HttpContext http)
    {
        Cleanup();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _open[id] = (0, DateTime.UtcNow + Lifetime);
        http.Response.Cookies.Append(CookieName, _protector.Protect(id, Lifetime), new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, IsEssential = true, MaxAge = Lifetime,
        });
    }

    /// <summary>The pending id if the cookie is valid, not expired and has attempts left.</summary>
    public string? Current(HttpContext http)
    {
        var raw = http.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(raw)) return null;
        string id;
        try { id = _protector.Unprotect(raw); }
        catch (CryptographicException) { return null; }
        return _open.TryGetValue(id, out var s) && s.Expires > DateTime.UtcNow && s.Attempts < MaxAttempts ? id : null;
    }

    /// <summary>Counts a wrong code. Returns how many attempts are left (0 = the password must be entered again).</summary>
    public int Fail(string id)
    {
        var s = _open.AddOrUpdate(id, _ => (MaxAttempts, DateTime.UtcNow), (_, old) => (old.Attempts + 1, old.Expires));
        var left = MaxAttempts - s.Attempts;
        if (left <= 0) _open.TryRemove(id, out _);
        return Math.Max(0, left);
    }

    public void End(HttpContext http, string? id)
    {
        if (id is not null) _open.TryRemove(id, out _);
        http.Response.Cookies.Delete(CookieName);
    }

    private void Cleanup()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _open)
            if (kv.Value.Expires < now) _open.TryRemove(kv.Key, out _);
    }
}
