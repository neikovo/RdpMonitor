using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using RdpMonitor.Server.Data;

namespace RdpMonitor.Server.Services;

public record NotificationJob(int EventId, bool Email, bool Telegram);

/// <summary>
/// Alerts waiting to be sent, one queue per channel. The agent's request only stores the events and puts them here,
/// so a slow or hanging mail server or Telegram can never hold up event storage (finding 2 of the 1.3.1 audit),
/// and a hanging mail server never delays Telegram (or the other way round).
/// Each stored event also carries "still to be sent" flags, so alerts that were waiting when the service stopped
/// are sent after the restart (finding N3 of the 1.5.0 audit).
/// </summary>
public class NotificationQueue
{
    public const int Capacity = 10_000;
    private readonly ILogger<NotificationQueue> _logger;
    private DateTime _lastFullWarning = DateTime.MinValue;

    public Channel<int> Email { get; } = NewChannel();
    public Channel<int> Telegram { get; } = NewChannel();
    /// <summary>Settings-change notices (see <see cref="ChangeLog"/>).</summary>
    public Channel<string> EmailNotices { get; } = NewNoticeChannel();
    public Channel<string> TelegramNotices { get; } = NewNoticeChannel();

    public NotificationQueue(ILogger<NotificationQueue> logger)
    {
        _logger = logger;
    }

    private static Channel<int> NewChannel() => Channel.CreateBounded<int>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    private static Channel<string> NewNoticeChannel() => Channel.CreateBounded<string>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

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

    public void Notice(string text)
    {
        EmailNotices.Writer.TryWrite(text);
        TelegramNotices.Writer.TryWrite(text);
    }
}

/// <summary>Whether e-mail and Telegram alerts are getting through, for the warning on the dashboard.</summary>
public class DeliveryStatus
{
    public class ChannelStatus
    {
        private readonly object _lock = new();
        public DateTimeOffset? LastOk { get; private set; }
        public DateTimeOffset? LastFailure { get; private set; }
        public string? LastError { get; private set; }
        public int WaitingForRetry { get; set; }
        public int GivenUp { get; private set; }

        /// <summary>The last attempt failed (and nothing got through since).</summary>
        public bool IsFailing => LastFailure is not null && (LastOk is null || LastFailure > LastOk);

        public void Ok() { lock (_lock) LastOk = DateTimeOffset.Now; }
        public void Fail(string error) { lock (_lock) { LastFailure = DateTimeOffset.Now; LastError = error; } }
        public void GaveUp() { lock (_lock) GivenUp++; }
    }

    public ChannelStatus Email { get; } = new();
    public ChannelStatus Telegram { get; } = new();
}

public enum SendResult { Sent, Failed, NotApplicable }

/// <summary>
/// Sends the queued alerts: one worker for e-mail and one for Telegram, independent of each other.
/// Flood handling (see <see cref="AlertThrottle"/>): within one minute only the FIRST alert of each group
/// (same event type + server + source address) is sent on its own; repeats are counted into one summary per minute.
/// Each event type also has its own budget of <see cref="AlertThrottle.PerTypePerMinute"/> single alerts per minute,
/// so a flood of one type (e.g. failed logons from many addresses) can never hold back another type
/// (e.g. the successful logon that follows).
/// An alert that could not be sent is tried again after 1, 5 and 15 minutes; the dashboard shows a warning meanwhile.
/// </summary>
public class NotificationDispatcher : BackgroundService
{
    private static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan[] RetryAfter = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15) };
    private const int MaxRetriesWaiting = 1000;
    /// <summary>Settings-change notices are collected for this long and sent as one message.</summary>
    private static readonly TimeSpan NoticeDelay = TimeSpan.FromSeconds(30);
    /// <summary>After a restart, alerts still to be sent are sent if the event is at most this old.</summary>
    private static readonly TimeSpan ResendAfterRestartWithin = TimeSpan.FromHours(24);

    private readonly NotificationQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly EmailService _email;
    private readonly TelegramService _telegram;
    private readonly DeliveryStatus _status;
    private readonly ILogger<NotificationDispatcher> _logger;

    public NotificationDispatcher(NotificationQueue queue, IServiceScopeFactory scopes, EmailService email,
        TelegramService telegram, DeliveryStatus status, ILogger<NotificationDispatcher> logger)
    {
        _queue = queue;
        _scopes = scopes;
        _email = email;
        _telegram = telegram;
        _status = status;
        _logger = logger;
    }

    private sealed class Worker
    {
        public required string Name;
        public required bool IsEmail;
        public required ChannelReader<int> Jobs;
        public required ChannelReader<string> Notices;
        public required DeliveryStatus.ChannelStatus Status;
        public readonly AlertThrottle Window = new();
        public readonly List<(int EventId, int Attempt, DateTime Due)> Retries = new();
        public readonly List<string> PendingNotices = new();
        public DateTime FirstNoticeAt;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try { await RequeueAfterRestartAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception ex) { _logger.LogError(ex, "Could not re-queue the alerts that were waiting before the restart"); }

        await Task.WhenAll(
            RunAsync(new Worker { Name = "e-mail", IsEmail = true, Jobs = _queue.Email.Reader, Notices = _queue.EmailNotices.Reader, Status = _status.Email }, stoppingToken),
            RunAsync(new Worker { Name = "Telegram", IsEmail = false, Jobs = _queue.Telegram.Reader, Notices = _queue.TelegramNotices.Reader, Status = _status.Telegram }, stoppingToken));
    }

    private async Task RequeueAfterRestartAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var since = DateTimeOffset.UtcNow - ResendAfterRestartWithin;
        var stale = await db.Events.Where(e => (e.EmailPending || e.TelegramPending) && e.ReceivedAt < since)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.EmailPending, false).SetProperty(e => e.TelegramPending, false), ct);
        var waiting = await db.Events.AsNoTracking().Where(e => e.EmailPending || e.TelegramPending)
            .OrderBy(e => e.Id).Select(e => new { e.Id, e.EmailPending, e.TelegramPending }).ToListAsync(ct);
        foreach (var w in waiting) _queue.Enqueue(new NotificationJob(w.Id, w.EmailPending, w.TelegramPending));
        if (waiting.Count > 0 || stale > 0)
            _logger.LogWarning("{Count} alert(s) were still waiting from before the restart and are sent now ({Stale} older than 24 hours were dropped)", waiting.Count, stale);
    }

    private async Task RunAsync(Worker w, CancellationToken ct)
    {
        Task<bool>? waiting = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                waiting ??= w.Jobs.WaitToReadAsync(ct).AsTask();
                // wake up at least every 5 seconds: the per-minute summary, retries and notices are due by time
                await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5), ct));
                if (waiting.IsCompleted) waiting = null;

                await SummaryIfDueAsync(w, ct);
                while (w.Jobs.TryRead(out var eventId))
                {
                    await HandleAsync(w, eventId, 0, ct);
                    await SummaryIfDueAsync(w, ct);
                }

                var now = DateTime.UtcNow;
                var due = w.Retries.Where(r => r.Due <= now).ToList();
                foreach (var r in due)
                {
                    w.Retries.Remove(r);
                    await HandleAsync(w, r.EventId, r.Attempt, ct);
                }
                w.Status.WaitingForRetry = w.Retries.Count;

                await NoticesIfDueAsync(w, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Channel} alert sending failed", w.Name);
                waiting = null;
            }
        }
    }

    /// <param name="attempt">0 = new alert (goes through the flood check), 1.. = retry of an alert that failed.</param>
    private async Task HandleAsync(Worker w, int eventId, int attempt, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        SendResult result;
        string error = "";
        try
        {
            var evt = await db.Events.AsNoTracking().Include(e => e.Agent).FirstOrDefaultAsync(e => e.Id == eventId, ct);
            if (evt?.Agent is null) return; // deleted meanwhile

            if (attempt == 0 && !w.Window.ShouldSendNow(evt, evt.Agent.Hostname))
                result = SendResult.NotApplicable; // counted into the summary of this minute
            else if (w.IsEmail)
                (result, error) = await SendEmailAsync(db, evt, ct);
            else
                (result, error) = await SendTelegramAsync(db, evt, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not send the {Channel} alert for event {EventId}", w.Name, eventId);
            result = SendResult.Failed;
            error = ex.Message;
        }

        if (result == SendResult.Failed)
        {
            w.Status.Fail(error);
            if (attempt < RetryAfter.Length && w.Retries.Count < MaxRetriesWaiting)
            {
                w.Retries.Add((eventId, attempt + 1, DateTime.UtcNow + RetryAfter[attempt]));
                _logger.LogWarning("{Channel} alert for event {EventId} will be tried again in {Minutes} minute(s)", w.Name, eventId, RetryAfter[attempt].TotalMinutes);
                return; // stays "to be sent"
            }
            w.Status.GaveUp();
            _logger.LogError("{Channel} alert for event {EventId} was NOT sent after {Attempts} attempt(s); given up", w.Name, eventId, attempt + 1);
        }
        else if (result == SendResult.Sent)
        {
            w.Status.Ok();
        }

        var sent = result == SendResult.Sent;
        if (w.IsEmail)
            await db.Events.Where(e => e.Id == eventId).ExecuteUpdateAsync(u => u.SetProperty(e => e.EmailPending, false).SetProperty(e => e.EmailSent, e => e.EmailSent || sent), ct);
        else
            await db.Events.Where(e => e.Id == eventId).ExecuteUpdateAsync(u => u.SetProperty(e => e.TelegramPending, false).SetProperty(e => e.TelegramSent, e => e.TelegramSent || sent), ct);
    }

    private async Task<(SendResult, string)> SendEmailAsync(AppDbContext db, EventEntity evt, CancellationToken ct)
    {
        if (!_email.IsConfigured) return (SendResult.NotApplicable, "");
        var recipients = await db.Recipients.AsNoTracking().Where(r => r.Enabled).Select(r => r.Email).ToListAsync(ct);
        if (recipients.Count == 0)
        {
            _logger.LogWarning("Event {EventId} qualifies for e-mail but no active recipients are configured", evt.Id);
            return (SendResult.Failed, "no active recipients (Settings)");
        }
        return await _email.SendAlertAsync(recipients, evt, evt.Agent!, EmailTimeout, ct)
            ? (SendResult.Sent, "")
            : (SendResult.Failed, "the mail server did not take the message (details in the Windows event log)");
    }

    private async Task<(SendResult, string)> SendTelegramAsync(AppDbContext db, EventEntity evt, CancellationToken ct)
    {
        var settings = await TelegramSettings.LoadAsync(db, ct);
        if (!settings.IsReady) return (SendResult.NotApplicable, ""); // switched off after the event was queued
        var r = await _telegram.SendTextAsync(settings, TelegramService.BuildAlertText(evt, evt.Agent!), ct);
        if (r.Ok) return (SendResult.Sent, "");
        _logger.LogError("Failed to send Telegram alert for event {EventId}: {Error}", evt.Id, r.Error);
        return (SendResult.Failed, r.Error ?? "unknown error");
    }

    private async Task<bool> SendTextAsync(Worker w, string subject, string text, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (w.IsEmail)
        {
            if (!_email.IsConfigured) return true;
            var recipients = await db.Recipients.AsNoTracking().Where(r => r.Enabled).Select(r => r.Email).ToListAsync(ct);
            if (recipients.Count == 0) return true;
            var ok = await _email.SendTextAsync(recipients, "[RDP Monitor] " + subject, text, EmailTimeout, ct);
            if (ok) w.Status.Ok(); else w.Status.Fail("the mail server did not take the message (details in the Windows event log)");
            return ok;
        }

        var settings = await TelegramSettings.LoadAsync(db, ct);
        if (!settings.IsReady) return true;
        var r = await _telegram.SendTextAsync(settings, "⚠️ " + text, ct);
        if (r.Ok) w.Status.Ok();
        else
        {
            w.Status.Fail(r.Error ?? "unknown error");
            _logger.LogError("Could not send the Telegram message \"{Subject}\": {Error}", subject, r.Error);
        }
        return r.Ok;
    }

    private async Task SummaryIfDueAsync(Worker w, CancellationToken ct)
    {
        var text = w.Window.TakeSummaryIfDue(DateTime.UtcNow);
        if (text is null) return;
        try { await SendTextAsync(w, "Alerts held back in the last minute", text, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogError(ex, "Could not send the {Channel} alert summary", w.Name); }
    }

    private async Task NoticesIfDueAsync(Worker w, CancellationToken ct)
    {
        while (w.Notices.TryRead(out var notice))
        {
            if (w.PendingNotices.Count == 0) w.FirstNoticeAt = DateTime.UtcNow;
            if (w.PendingNotices.Count < 50) w.PendingNotices.Add(notice);
        }
        if (w.PendingNotices.Count == 0 || DateTime.UtcNow - w.FirstNoticeAt < NoticeDelay) return;

        var text = "RDP Monitor: settings were changed in the dashboard:\n" + string.Join("\n", w.PendingNotices.Select(n => "  " + n))
                 + "\nIf this was not you, sign in, check the Security page and change the admin password.";
        w.PendingNotices.Clear();
        try { await SendTextAsync(w, "Settings were changed", text, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogError(ex, "Could not send the {Channel} settings-change notice", w.Name); }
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
        /// <summary>All different user names (up to 10,000), to say how many more there were.</summary>
        public readonly HashSet<string> AllUsers = new(StringComparer.OrdinalIgnoreCase);
        public int MoreUsers => AllUsers.Count - Users.Count;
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
        if (!string.IsNullOrEmpty(evt.Username) && g.AllUsers.Count < 10_000 && g.AllUsers.Add(evt.Username) && g.Users.Count < MaxUsersShown)
            g.Users.Add(evt.Username);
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
