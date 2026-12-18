using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using RdpMonitor.Server.Data;

namespace RdpMonitor.Server.Services;

public record NotificationJob(int EventId, bool Email, bool Telegram);

/// <summary>
/// Alerts waiting to be sent, one queue per channel. The agent's request only stores the events and puts them here,
/// so a slow or hanging mail server or Telegram can never hold up event storage (finding 2 of the 1.3.1 audit),
/// and a hanging mail server never delays Telegram (or the other way round).
/// Jobs live in memory: alerts still waiting when the service stops are not sent; the events themselves are stored.
/// </summary>
public class NotificationQueue
{
    public const int Capacity = 10_000;
    private readonly ILogger<NotificationQueue> _logger;
    private DateTime _lastFullWarning = DateTime.MinValue;

    public Channel<int> Email { get; } = NewChannel();
    public Channel<int> Telegram { get; } = NewChannel();

    public NotificationQueue(ILogger<NotificationQueue> logger)
    {
        _logger = logger;
    }

    private static Channel<int> NewChannel() => Channel.CreateBounded<int>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    public void Enqueue(NotificationJob job)
    {
        var ok = true;
        if (job.Email) ok &= Email.Writer.TryWrite(job.EventId);
        if (job.Telegram) ok &= Telegram.Writer.TryWrite(job.EventId);
        if (ok) return;
        lock (this)
        {
            if (DateTime.UtcNow - _lastFullWarning < TimeSpan.FromMinutes(1)) return;
            _lastFullWarning = DateTime.UtcNow;
        }
        _logger.LogWarning("Alert queue is full ({Capacity} waiting): new alerts are not sent until it drains. Events are still stored.", Capacity);
    }
}

/// <summary>
/// Sends the queued alerts: one worker for e-mail and one for Telegram, independent of each other.
/// Flood handling (see <see cref="AlertThrottle"/>): within one minute only the FIRST alert of each group
/// (same event type + server + source address) is sent on its own; repeats are counted into one summary per minute.
/// Each event type also has its own budget of <see cref="AlertThrottle.PerTypePerMinute"/> single alerts per minute,
/// so a flood of one type (e.g. failed logons from many addresses) can never hold back another type
/// (e.g. the successful logon that follows).
/// </summary>
public class NotificationDispatcher : BackgroundService
{
    private static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);

    private readonly NotificationQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly EmailService _email;
    private readonly TelegramService _telegram;
    private readonly ILogger<NotificationDispatcher> _logger;

    public NotificationDispatcher(NotificationQueue queue, IServiceScopeFactory scopes, EmailService email,
        TelegramService telegram, ILogger<NotificationDispatcher> logger)
    {
        _queue = queue;
        _scopes = scopes;
        _email = email;
        _telegram = telegram;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RunAsync("e-mail", _queue.Email.Reader, SendEmailAsync, SendEmailSummaryAsync, stoppingToken),
        RunAsync("Telegram", _queue.Telegram.Reader, SendTelegramAsync, SendTelegramSummaryAsync, stoppingToken));

    private async Task RunAsync(string name, ChannelReader<int> reader,
        Func<AppDbContext, EventEntity, CancellationToken, Task> send,
        Func<string, CancellationToken, Task> sendSummary,
        CancellationToken ct)
    {
        await Task.Yield();
        var window = new AlertThrottle();
        Task<bool>? waiting = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                waiting ??= reader.WaitToReadAsync(ct).AsTask();
                // wake up at least every 5 seconds, so the per-minute summary goes out even when nothing new arrives
                await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5), ct));
                if (waiting.IsCompleted) waiting = null;

                await SummaryIfDueAsync(name, window, sendSummary, ct);
                while (reader.TryRead(out var eventId))
                {
                    await HandleAsync(name, eventId, window, send, ct);
                    await SummaryIfDueAsync(name, window, sendSummary, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Channel} alert sending failed", name);
                waiting = null;
            }
        }
    }

    private async Task HandleAsync(string name, int eventId, AlertThrottle window,
        Func<AppDbContext, EventEntity, CancellationToken, Task> send, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var evt = await db.Events.AsNoTracking().Include(e => e.Agent).FirstOrDefaultAsync(e => e.Id == eventId, ct);
            if (evt?.Agent is null) return; // deleted meanwhile

            if (window.ShouldSendNow(evt, evt.Agent.Hostname))
                await send(db, evt, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not send the {Channel} alert for event {EventId}", name, eventId);
        }
    }

    private async Task SendEmailAsync(AppDbContext db, EventEntity evt, CancellationToken ct)
    {
        var recipients = await db.Recipients.AsNoTracking().Where(r => r.Enabled).Select(r => r.Email).ToListAsync(ct);
        if (recipients.Count == 0)
        {
            _logger.LogWarning("Event {EventId} qualifies for e-mail but no active recipients are configured", evt.Id);
            return;
        }
        if (await _email.SendAlertAsync(recipients, evt, evt.Agent!, EmailTimeout, ct))
            await db.Events.Where(e => e.Id == evt.Id).ExecuteUpdateAsync(u => u.SetProperty(e => e.EmailSent, true), ct);
    }

    private async Task SendTelegramAsync(AppDbContext db, EventEntity evt, CancellationToken ct)
    {
        var settings = await TelegramSettings.LoadAsync(db, ct);
        if (!settings.IsReady) return; // switched off after the event was queued
        if (await _telegram.SendAlertAsync(settings, evt, evt.Agent!, ct))
            await db.Events.Where(e => e.Id == evt.Id).ExecuteUpdateAsync(u => u.SetProperty(e => e.TelegramSent, true), ct);
    }

    private async Task SendEmailSummaryAsync(string text, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var recipients = await db.Recipients.AsNoTracking().Where(r => r.Enabled).Select(r => r.Email).ToListAsync(ct);
        await _email.SendTextAsync(recipients, "[RDP Monitor] Alerts held back in the last minute", text, EmailTimeout, ct);
    }

    private async Task SendTelegramSummaryAsync(string text, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await TelegramSettings.LoadAsync(db, ct);
        if (!settings.IsReady) return;
        var r = await _telegram.SendTextAsync(settings, "⚠️ " + text, ct);
        if (!r.Ok) _logger.LogError("Could not send the Telegram alert summary: {Error}", r.Error);
    }

    private async Task SummaryIfDueAsync(string name, AlertThrottle w, Func<string, CancellationToken, Task> sendSummary, CancellationToken ct)
    {
        var text = w.TakeSummaryIfDue(DateTime.UtcNow);
        if (text is null) return;
        try { await sendSummary(text, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogError(ex, "Could not send the {Channel} alert summary", name); }
    }
}

/// <summary>
/// Decides, per channel and per one-minute window, which alerts are sent one by one and which go into the summary.
/// Pure logic (no I/O) so it is easy to reason about:
/// - group = event type + server + source address (events without an address, e.g. processes: + user + program);
/// - the first alert of a group in the window is sent; repeats are counted (with the user names tried);
/// - each event type may send at most <see cref="PerTypePerMinute"/> groups one by one per window; further new
///   groups of that type are counted too. Other event types are not affected.
/// </summary>
public class AlertThrottle
{
    public const int PerTypePerMinute = 20;
    private const int MaxUsersShown = 5;
    private const int MaxGroupsShown = 15;

    private sealed class Group
    {
        public required string Text;
        public int Count;
        public readonly HashSet<string> Users = new(StringComparer.OrdinalIgnoreCase);
        public int MoreUsers;
    }

    private DateTime _start;
    private readonly HashSet<string> _sentGroups = new();
    private readonly Dictionary<RdpMonitor.Shared.RdpEventType, int> _sentPerType = new();
    private readonly Dictionary<string, Group> _held = new();

    public AlertThrottle(DateTime? start = null) => _start = start ?? DateTime.UtcNow;

    public bool ShouldSendNow(EventEntity evt, string hostname)
    {
        var key = GroupKey(evt, hostname);
        if (!_sentGroups.Contains(key) && _sentPerType.GetValueOrDefault(evt.EventType) < PerTypePerMinute)
        {
            _sentGroups.Add(key);
            _sentPerType[evt.EventType] = _sentPerType.GetValueOrDefault(evt.EventType) + 1;
            return true;
        }

        if (!_held.TryGetValue(key, out var g))
        {
            var from = string.IsNullOrEmpty(evt.SourceIp) ? "" : $" from {evt.SourceIp}";
            g = _held[key] = new Group { Text = $"{evt.EventType} on {hostname}{from}" };
        }
        g.Count++;
        if (!string.IsNullOrEmpty(evt.Username))
        {
            if (g.Users.Count < MaxUsersShown) g.Users.Add(evt.Username);
            else if (!g.Users.Contains(evt.Username)) g.MoreUsers++;
        }
        return false;
    }

    /// <summary>When the minute is over: the summary text (null if nothing was held back) and a fresh window.</summary>
    public string? TakeSummaryIfDue(DateTime now)
    {
        if (now - _start < TimeSpan.FromMinutes(1)) return null;

        string? text = null;
        if (_held.Count > 0)
        {
            var total = _held.Values.Sum(g => g.Count);
            var lines = _held.Values.OrderByDescending(g => g.Count).Take(MaxGroupsShown).Select(g =>
            {
                var users = g.Users.Count == 0 ? "" : " - users: " + string.Join(", ", g.Users) + (g.MoreUsers > 0 ? $" and {g.MoreUsers} more" : "");
                return $"  {g.Count} x {g.Text}{users}";
            }).ToList();
            if (_held.Count > MaxGroupsShown) lines.Add($"  ... and {_held.Count - MaxGroupsShown} more group(s)");

            text = $"RDP Monitor: {total} repeated alert(s) in the last minute were not sent one by one:\n"
                 + string.Join("\n", lines)
                 + "\nAll of them are stored - see the Events page of the dashboard.";
        }

        _start = now;
        _sentGroups.Clear();
        _sentPerType.Clear();
        _held.Clear();
        return text;
    }

    private static string GroupKey(EventEntity evt, string hostname)
    {
        if (!string.IsNullOrEmpty(evt.SourceIp))
            return $"{(int)evt.EventType}|{hostname}|{evt.SourceIp}";
        // no address (process / file events): different users or programs are different alerts
        var program = evt.Details is null ? "" : evt.Details.Split('\n', 2)[0].Split(';', 2)[0];
        return $"{(int)evt.EventType}|{hostname}|-|{evt.Username}|{program}";
    }
}
