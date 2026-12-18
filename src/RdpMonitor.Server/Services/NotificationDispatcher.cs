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
/// Sends the queued alerts: one worker for e-mail and one for Telegram, independent of each other. Each channel sends
/// at most <see cref="PerMinute"/> single alerts per minute; the rest are counted and one summary message per minute
/// says how many were held back and from where (so a password-guessing flood does not bury the inbox or the phone).
/// </summary>
public class NotificationDispatcher : BackgroundService
{
    public const int PerMinute = 20;
    private static readonly TimeSpan EmailTimeout = TimeSpan.FromSeconds(30);

    private readonly NotificationQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly EmailService _email;
    private readonly TelegramService _telegram;
    private readonly ILogger<NotificationDispatcher> _logger;

    private sealed class Window
    {
        public DateTime Start = DateTime.UtcNow;
        public int Sent;
        public int Held;
        public readonly Dictionary<string, int> HeldByKind = new();
    }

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
        var window = new Window();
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

    private async Task HandleAsync(string name, int eventId, Window window,
        Func<AppDbContext, EventEntity, CancellationToken, Task> send, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var evt = await db.Events.AsNoTracking().Include(e => e.Agent).FirstOrDefaultAsync(e => e.Id == eventId, ct);
            if (evt?.Agent is null) return; // deleted meanwhile

            if (window.Sent < PerMinute)
            {
                window.Sent++;
                await send(db, evt, ct);
            }
            else
            {
                var kind = $"{evt.EventType} on {evt.Agent.Hostname}";
                window.Held++;
                window.HeldByKind[kind] = window.HeldByKind.GetValueOrDefault(kind) + 1;
            }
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

    private async Task SummaryIfDueAsync(string name, Window w, Func<string, CancellationToken, Task> sendSummary, CancellationToken ct)
    {
        if (DateTime.UtcNow - w.Start < TimeSpan.FromMinutes(1)) return;

        string? text = null;
        if (w.Held > 0)
        {
            var top = w.HeldByKind.OrderByDescending(kv => kv.Value).Take(10).Select(kv => $"  {kv.Value} x {kv.Key}");
            text = $"RDP Monitor: {w.Held} more alert(s) in the last minute were not sent one by one (limit {PerMinute} per minute).\n"
                 + string.Join("\n", top)
                 + "\nAll of them are stored - see the Events page of the dashboard.";
        }

        w.Start = DateTime.UtcNow;
        w.Sent = 0;
        w.Held = 0;
        w.HeldByKind.Clear();

        if (text is null) return;
        try { await sendSummary(text, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogError(ex, "Could not send the {Channel} alert summary", name); }
    }
}
