using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RdpMonitor.Server.Data;
using RdpMonitor.Shared;

namespace RdpMonitor.Server.Services;

/// <summary>
/// Notices agents that stop reporting (audit finding 8): stopping the agent is the first thing an intruder with
/// administrator rights does. An agent silent for <see cref="AgentEnrollmentOptions.OfflineAlertMinutes"/> minutes
/// gets an "AgentOffline" event (alerted like any other event); when it reports again, an "AgentBackOnline" event.
/// </summary>
public class AgentPresence : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly AgentEnrollmentOptions _options;
    private readonly ILogger<AgentPresence> _logger;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public AgentPresence(IServiceScopeFactory scopes, IOptions<AgentEnrollmentOptions> options, ILogger<AgentPresence> logger)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.OfflineAlertMinutes <= 0)
        {
            _logger.LogWarning("Agent:OfflineAlertMinutes is 0: there is no alert when an agent stops reporting");
            return;
        }
        var limit = TimeSpan.FromMinutes(_options.OfflineAlertMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                var now = DateTimeOffset.UtcNow;
                // right after this server started, agents have had no chance to report yet
                if (now - _startedAt < limit) continue;

                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var cutoff = now - limit;
                var silent = await db.Agents.Where(a => !a.OfflineAlerted && a.LastSeenAt < cutoff).ToListAsync(stoppingToken);
                foreach (var agent in silent)
                {
                    agent.OfflineAlerted = true;
                    var minutes = (int)(now - agent.LastSeenAt).TotalMinutes;
                    await AddEventAsync(scope.ServiceProvider, agent, RdpEventType.AgentOffline,
                        $"No report from the agent for {minutes} minute(s) (last at {agent.LastSeenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}). " +
                        "The agent service may have been stopped, the server switched off, or the network is down. Nothing from this server is monitored meanwhile.",
                        stoppingToken);
                    _logger.LogWarning("Agent {Hostname} has not reported for {Minutes} minute(s)", agent.Hostname, minutes);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Checking for silent agents failed");
            }
        }
    }

    /// <summary>Call whenever an authenticated agent reports (heartbeat or events). Saves the changes.</summary>
    public static async Task SeenAsync(IServiceProvider services, AgentEntity agent, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (agent.OfflineAlerted)
        {
            agent.OfflineAlerted = false;
            var minutes = (int)(now - agent.LastSeenAt).TotalMinutes;
            agent.LastSeenAt = now;
            await AddEventAsync(services, agent, RdpEventType.AgentBackOnline,
                $"The agent reports again after {minutes} minute(s) without contact. Check the events of this server (an agent of version 1.8.0 or newer reads back what was missed).",
                ct);
            return;
        }
        agent.LastSeenAt = now;
        await services.GetRequiredService<AppDbContext>().SaveChangesAsync(ct);
    }

    private static async Task AddEventAsync(IServiceProvider services, AgentEntity agent, RdpEventType type, string details, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var policy = await services.GetRequiredService<AlertService>().LoadPolicyAsync(agent.Id, ct);
        var evt = new EventEntity
        {
            AgentId = agent.Id,
            EventType = type,
            Details = details,
            Timestamp = DateTimeOffset.UtcNow,
            ReceivedAt = DateTimeOffset.UtcNow,
        };
        var (email, telegram) = AlertService.Decide(evt, agent, policy);
        evt.EmailPending = email;
        evt.TelegramPending = telegram;
        db.Events.Add(evt);
        await db.SaveChangesAsync(ct);
        if (email || telegram) services.GetRequiredService<NotificationQueue>().Enqueue(new NotificationJob(evt.Id, email, telegram));
    }
}
