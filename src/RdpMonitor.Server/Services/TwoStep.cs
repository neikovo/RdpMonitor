using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RdpMonitor.Server.Data;

namespace RdpMonitor.Server.Services;

/// <summary>
/// Time-based one-time codes (RFC 6238: 6 digits, 30 seconds, HMAC-SHA1), the format used by Google Authenticator,
/// Microsoft Authenticator and similar apps. No I/O.
/// </summary>
public static class Totp
{
    public const int StepSeconds = 30;
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    public static long CurrentStep(DateTimeOffset now) => now.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(string base32Secret, long step)
    {
        var counter = new byte[8];
        for (var i = 7; i >= 0; i--) { counter[i] = (byte)(step & 0xff); step >>= 8; }
        var hash = HMACSHA1.HashData(Base32Decode(base32Secret), counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    /// <summary>
    /// Checks a code against the current step and one step either side (clock difference). Returns the matching step,
    /// or null. Codes of a step at or before <paramref name="lastUsedStep"/> are refused, so a code cannot be used twice.
    /// </summary>
    public static long? Verify(string base32Secret, string? code, DateTimeOffset now, long lastUsedStep)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != 6) return null;
        var current = CurrentStep(now);
        for (var step = current - 1; step <= current + 1; step++)
        {
            if (step <= lastUsedStep) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(base32Secret, step)), Encoding.ASCII.GetBytes(code)))
                return step;
        }
        return null;
    }

    public static string OtpAuthUri(string base32Secret, string account, string issuer) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={base32Secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits=6&period={StepSeconds}";

    /// <summary>The secret in groups of four for typing it into the app by hand.</summary>
    public static string Grouped(string base32Secret) =>
        string.Join(" ", Enumerable.Range(0, (base32Secret.Length + 3) / 4).Select(i => base32Secret.Substring(i * 4, Math.Min(4, base32Secret.Length - i * 4))));

    private static string Base32Encode(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    private static byte[] Base32Decode(string s)
    {
        var result = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s.ToUpperInvariant())
        {
            var v = Base32Alphabet.IndexOf(c);
            if (v < 0) continue;
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { result.Add((byte)((buffer >> (bits - 8)) & 0xff)); bits -= 8; }
        }
        return result.ToArray();
    }
}

/// <summary>
/// The admin's two-step sign-in settings and the session stamp, kept in the AppSettings table of the database
/// (its folder is readable only by SYSTEM and Administrators).
/// </summary>
public static class TwoStepStore
{
    private const string KeySecret = "Admin.TwoStep.Secret";
    private const string KeyPending = "Admin.TwoStep.PendingSecret";
    private const string KeyLastStep = "Admin.TwoStep.LastStep";
    private const string KeyRecovery = "Admin.TwoStep.RecoveryHashes";
    public const string KeySessionStamp = "Admin.SessionStamp";
    private const string RecoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I

    public static async Task<string?> GetAsync(AppDbContext db, string key, CancellationToken ct) =>
        await db.AppSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);

    private static async Task SetAsync(AppDbContext db, string key, string? value, CancellationToken ct)
    {
        var row = await db.AppSettings.FindAsync(new object[] { key }, ct);
        if (value is null) { if (row is not null) db.AppSettings.Remove(row); return; }
        if (row is null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }

    public static async Task<bool> IsEnabledAsync(AppDbContext db, CancellationToken ct) =>
        !string.IsNullOrEmpty(await GetAsync(db, KeySecret, ct));

    public static async Task<int> RecoveryCodesLeftAsync(AppDbContext db, CancellationToken ct) =>
        ((await GetAsync(db, KeyRecovery, ct)) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Starts setup: a new secret that is not active until a code from the app confirms it.</summary>
    public static async Task<string> BeginSetupAsync(AppDbContext db, CancellationToken ct)
    {
        var secret = Totp.NewSecret();
        await SetAsync(db, KeyPending, secret, ct);
        await db.SaveChangesAsync(ct);
        return secret;
    }

    public static Task<string?> PendingSecretAsync(AppDbContext db, CancellationToken ct) => GetAsync(db, KeyPending, ct);

    /// <summary>Activates the pending secret if the code matches. Returns the new recovery codes, or null.</summary>
    public static async Task<List<string>?> ConfirmSetupAsync(AppDbContext db, string? code, CancellationToken ct)
    {
        var pending = await GetAsync(db, KeyPending, ct);
        if (pending is null) return null;
        var step = Totp.Verify(pending, code, DateTimeOffset.UtcNow, 0);
        if (step is null) return null;

        await SetAsync(db, KeySecret, pending, ct);
        await SetAsync(db, KeyPending, null, ct);
        await SetAsync(db, KeyLastStep, step.Value.ToString(), ct);
        var codes = await NewRecoveryCodesInternalAsync(db, ct);
        await SetAsync(db, KeySessionStamp, NewStamp(), ct);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    /// <summary>Checks a code from the app, or a recovery code (used up). True when it is valid.</summary>
    public static async Task<(bool Ok, bool UsedRecoveryCode)> VerifyAsync(AppDbContext db, string? code, CancellationToken ct)
    {
        var secret = await GetAsync(db, KeySecret, ct);
        if (secret is null) return (false, false);

        long.TryParse(await GetAsync(db, KeyLastStep, ct), out var lastStep);
        var step = Totp.Verify(secret, code, DateTimeOffset.UtcNow, lastStep);
        if (step is not null)
        {
            await SetAsync(db, KeyLastStep, step.Value.ToString(), ct);
            await db.SaveChangesAsync(ct);
            return (true, false);
        }

        var normalized = new string((code ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (normalized.Length != 8) return (false, false);
        var hash = HashRecovery(normalized);
        var hashes = ((await GetAsync(db, KeyRecovery, ct)) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        var match = hashes.FirstOrDefault(h => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h), Encoding.ASCII.GetBytes(hash)));
        if (match is null) return (false, false);
        hashes.Remove(match);
        await SetAsync(db, KeyRecovery, string.Join(",", hashes), ct);
        await db.SaveChangesAsync(ct);
        return (true, true);
    }

    public static async Task<List<string>> NewRecoveryCodesAsync(AppDbContext db, CancellationToken ct)
    {
        var codes = await NewRecoveryCodesInternalAsync(db, ct);
        await db.SaveChangesAsync(ct);
        return codes;
    }

    private static async Task<List<string>> NewRecoveryCodesInternalAsync(AppDbContext db, CancellationToken ct)
    {
        var codes = Enumerable.Range(0, 10).Select(_ =>
        {
            var chars = Enumerable.Range(0, 8).Select(_ => RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)]).ToArray();
            return new string(chars, 0, 4) + "-" + new string(chars, 4, 4);
        }).ToList();
        await SetAsync(db, KeyRecovery, string.Join(",", codes.Select(c => HashRecovery(c.Replace("-", "")))), ct);
        return codes;
    }

    /// <summary>Turns two-step sign-in off (dashboard with password + code, or the --reset-two-step command) and ends all sessions.</summary>
    public static async Task DisableAsync(AppDbContext db, CancellationToken ct)
    {
        foreach (var key in new[] { KeySecret, KeyPending, KeyLastStep, KeyRecovery }) await SetAsync(db, key, null, ct);
        await SetAsync(db, KeySessionStamp, NewStamp(), ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Ends every signed-in session (all browsers), e.g. at sign-out.</summary>
    public static async Task RotateSessionStampAsync(AppDbContext db, CancellationToken ct)
    {
        await SetAsync(db, KeySessionStamp, NewStamp(), ct);
        await db.SaveChangesAsync(ct);
    }

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static string HashRecovery(string normalized) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("rdpm-recovery:" + normalized)));
}

/// <summary>
/// Makes sign-in cookies cancellable (finding 7 of the 1.3.1 audit). Each cookie carries a value derived from the
/// session stamp in the database and from the admin password. Sign-out, turning two-step sign-in on or off,
/// "Sign out everywhere" and a password change all make older cookies invalid at their next request.
/// </summary>
public class SessionStamp
{
    public const string ClaimType = "rdpm:session";
    private const string IssuedClaimType = "rdpm:issued";
    /// <summary>A sign-in ends after this time even while it is in use (the cookie itself slides every 8 hours of use).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    private readonly IServiceScopeFactory _scopes;
    private readonly AdminOptions _admin;
    private readonly object _lock = new();
    private string? _stamp;
    private DateTime _loadedAt;

    public SessionStamp(IServiceScopeFactory scopes, IOptions<AdminOptions> admin)
    {
        _scopes = scopes;
        _admin = admin.Value;
    }

    /// <summary>The value a valid cookie must carry right now.</summary>
    public async Task<string> CurrentAsync(CancellationToken ct)
    {
        string? stamp;
        lock (_lock) stamp = DateTime.UtcNow - _loadedAt < CacheFor ? _stamp : null;
        if (stamp is null)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            stamp = await TwoStepStore.GetAsync(db, TwoStepStore.KeySessionStamp, ct);
            if (stamp is null)
            {
                await TwoStepStore.RotateSessionStampAsync(db, ct);
                stamp = await TwoStepStore.GetAsync(db, TwoStepStore.KeySessionStamp, ct) ?? "";
            }
            lock (_lock) { _stamp = stamp; _loadedAt = DateTime.UtcNow; }
        }
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_admin.Username + "\n" + _admin.Password), Encoding.UTF8.GetBytes(stamp));
        return Convert.ToBase64String(mac);
    }

    /// <summary>Call after changing the stamp in the database, so this process sees it at once.</summary>
    public void Forget()
    {
        lock (_lock) _loadedAt = DateTime.MinValue;
    }

    public async Task<ClaimsPrincipal> PrincipalAsync(CancellationToken ct)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, _admin.Username),
            new(ClaimType, await CurrentAsync(ct)),
            new(IssuedClaimType, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var carried = context.Principal?.FindFirst(ClaimType)?.Value;
        var expected = await CurrentAsync(context.HttpContext.RequestAborted);
        var issuedOk = long.TryParse(context.Principal?.FindFirst(IssuedClaimType)?.Value, out var issued)
                       && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(issued) < MaxAge;
        if (carried is null || !issuedOk || !SecretCompare.Matches(carried, expected))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }
}
