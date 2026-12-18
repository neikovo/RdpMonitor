using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RdpMonitor.Server.Data;
using RdpMonitor.Shared;

namespace RdpMonitor.Server.Services;

/// <summary>The alert rules in force for one batch of events (loaded once per agent request).</summary>
public class AlertPolicy
{
    public Dictionary<RdpEventType, EventTypeSetting> Types { get; init; } = new();
    public AlertSeverity MinSeverityToEmail { get; init; }
    public TelegramSettings Telegram { get; init; } = new();
    /// <summary>Active Telegram rules that apply to the agent of this batch (its own and the "all servers" ones).</summary>
    public List<TelegramRule> TelegramRules { get; init; } = new();
}

/// <summary>
/// Decides, for a newly received event, its priority and which channels (e-mail, Telegram) should alert about it.
/// This is the "prioritize alerts" logic the admin controls from the UI: per event-type priority and switches,
/// per-agent mute, the global e-mail floor (appsettings.json) and the Telegram rules (server + event type)
/// on the Settings page. Sending itself happens later, in <see cref="NotificationDispatcher"/>.
/// </summary>
public class AlertService
{
    private readonly AppDbContext _db;
    private readonly AlertOptions _alertOptions;

    public AlertService(AppDbContext db, IOptions<AlertOptions> alertOptions)
    {
        _db = db;
        _alertOptions = alertOptions.Value;
    }

    public async Task<AlertPolicy> LoadPolicyAsync(Guid agentId, CancellationToken ct) => new()
    {
        Types = await _db.EventTypeSettings.AsNoTracking().ToDictionaryAsync(s => s.EventType, ct),
        MinSeverityToEmail = _alertOptions.MinSeverityToEmail,
        Telegram = await TelegramSettings.LoadAsync(_db, ct),
        TelegramRules = await _db.TelegramRules.AsNoTracking()
            .Where(r => r.Enabled && (r.AgentId == null || r.AgentId == agentId)).ToListAsync(ct),
    };

    /// <summary>Sets the event's priority and returns which channels should send it.</summary>
    public static (bool Email, bool Telegram) Decide(EventEntity evt, AgentEntity agent, AlertPolicy policy)
    {
        policy.Types.TryGetValue(evt.EventType, out var type);
        evt.Severity = type?.Severity ?? AlertSeverity.Info;

        if (agent.IsMuted || type is null) return (false, false);

        var email = type.EmailEnabled && evt.Severity >= policy.MinSeverityToEmail;
        // Telegram: only what the admin listed in Settings -> "Telegram: which events from which servers".
        var telegram = policy.Telegram.IsReady
                       && policy.TelegramRules.Any(r => r.EventType is null || r.EventType == evt.EventType);
        return (email, telegram);
    }
}
