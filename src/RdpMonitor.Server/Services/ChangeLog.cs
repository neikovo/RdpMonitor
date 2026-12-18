using Microsoft.EntityFrameworkCore;
using RdpMonitor.Server.Data;

namespace RdpMonitor.Server.Services;

/// <summary>
/// Records every settings change made in the dashboard (finding N2 of the 1.5.0 audit): in the database (shown on
/// the Security page), in the Windows event log, and as a notice to the alert recipients and the Telegram chat, so
/// switching monitoring off quietly is not possible.
/// </summary>
public class ChangeLog
{
    public const int Keep = 2000;

    private readonly AppDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly NotificationQueue _queue;
    private readonly ILogger<ChangeLog> _logger;

    public ChangeLog(AppDbContext db, IHttpContextAccessor http, NotificationQueue queue, ILogger<ChangeLog> logger)
    {
        _db = db;
        _http = http;
        _queue = queue;
        _logger = logger;
    }

    public async Task RecordAsync(string text, bool notify = true)
    {
        var ip = _http.HttpContext?.Connection.RemoteIpAddress?.ToString();
        text = InputSanitizer.Line(text, 500) ?? "";
        _logger.LogWarning("SETTINGS CHANGED from {Ip}: {Change}", ip ?? "this computer", text);
        await AddAsync(_db, ip, text);
        if (notify) _queue.Notice($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}  {text}  (from {ip ?? "this computer"})");
    }

    /// <summary>For changes made outside the dashboard (e.g. the --reset-two-step command).</summary>
    public static async Task AddAsync(AppDbContext db, string? ip, string text)
    {
        db.ChangeLog.Add(new ChangeLogEntry { At = DateTimeOffset.UtcNow, Ip = ip, Text = text });
        await db.SaveChangesAsync();
        var cutoff = await db.ChangeLog.OrderByDescending(c => c.Id).Skip(Keep).Select(c => (int?)c.Id).FirstOrDefaultAsync();
        if (cutoff is not null) await db.ChangeLog.Where(c => c.Id <= cutoff).ExecuteDeleteAsync();
    }
}
