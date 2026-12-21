using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using RdpMonitor.Shared;

namespace RdpMonitor.Agent;

public class Worker : BackgroundService
{
    /// <summary>The server accepts at most 500 events per request.</summary>
    private const int BatchSize = 500;
    /// <summary>After a backlog, up to this many full batches are sent in one go.</summary>
    private const int MaxBatchesPerFlush = 20;

    private readonly ILogger<Worker> _logger;
    private readonly ServerApiClient _api;
    private readonly AgentIdentityStore _identityStore;
    private readonly LocalEventQueue _queue;
    private readonly RdpSessionMonitor _monitor;
    private readonly AuditMonitor _audit;
    private readonly EventLogSource _source;
    private readonly MonitoringCheckpoint _checkpoint;
    private readonly FailedLogonLimiter _failedLogons = new();
    private readonly AgentOptions _options;

    private AgentIdentity _identity = null!;

    public Worker(
        ILogger<Worker> logger,
        ServerApiClient api,
        AgentIdentityStore identityStore,
        LocalEventQueue queue,
        RdpSessionMonitor monitor,
        AuditMonitor audit,
        EventLogSource source,
        MonitoringCheckpoint checkpoint,
        IOptions<AgentOptions> options)
    {
        _audit = audit;
        _logger = logger;
        _api = api;
        _identityStore = identityStore;
        _queue = queue;
        _monitor = monitor;
        _source = source;
        _checkpoint = checkpoint;
        _options = options.Value;
    }

    private static string Version => typeof(Worker).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private void Capture(RdpEventDto evt)
    {
        evt.AgentId = _identity.AgentId;
        if (!_failedLogons.Pass(evt)) return; // counted into the per-minute summary
        _queue.Enqueue(evt);
        // only the type: user names, addresses and command lines must not land in the Application log,
        // which every local user can read (audit finding 12)
        _logger.LogDebug("Event captured: {Type}", evt.EventType);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // reading back missed events can take a moment: do not hold up the service start
        _identity = _identityStore.LoadOrCreate();
        if (!string.IsNullOrEmpty(_identity.ApiKey))
        {
            _api.SetApiKey(_identity.ApiKey);
            RemoveEnrollmentTokenFromSettings();
        }

        _source.CatchUpLimited += (name, skipped) => Capture(new RdpEventDto
        {
            EventType = RdpEventType.EventsDropped,
            Timestamp = DateTimeOffset.UtcNow,
            Details = $"After the restart {skipped} more event(s) of {name} were waiting than the agent reads back ({EventLogSource.MaxCatchUp}); they were NOT recorded.",
        });

        _monitor.OnEvent += Capture;
        _audit.OnEvent += Capture;
        _monitor.Start(); // also reads back what was missed while the agent was not running
        _audit.Start();

        Capture(StartedEvent());
        _checkpoint.MarkRunning();

        await EnsureRegisteredAsync(stoppingToken);

        var lastHeartbeat = DateTimeOffset.MinValue;
        var lastFlush = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;

            foreach (var summary in _failedLogons.TakeSummaries(DateTime.UtcNow)) { summary.AgentId = _identity.AgentId; _queue.Enqueue(summary); }
            _audit.Tick();
            _checkpoint.SaveIfDirty();

            if (string.IsNullOrEmpty(_identity.ApiKey))
            {
                await EnsureRegisteredAsync(stoppingToken);
            }
            else
            {
                if ((now - lastFlush).TotalSeconds >= _options.QueueFlushIntervalSeconds)
                {
                    await FlushQueueAsync(stoppingToken);
                    lastFlush = now;
                }

                if ((now - lastHeartbeat).TotalSeconds >= _options.HeartbeatIntervalSeconds)
                {
                    await _api.SendHeartbeatAsync(new HeartbeatRequest { AgentId = _identity.AgentId, Timestamp = now }, stoppingToken);
                    lastHeartbeat = now;
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private RdpEventDto StartedEvent()
    {
        string previous;
        if (!_checkpoint.HadPreviousRun)
            previous = "First start of this version (missed events can be read back from the next restart on).";
        else if (_checkpoint.PreviousStopWasClean)
            previous = $"The previous run was stopped normally at {_checkpoint.PreviousStoppedAt?.ToLocalTime():yyyy-MM-dd HH:mm:ss}.";
        else
            previous = $"The previous run did NOT stop normally (crash, power loss or the process was killed); last sign of life {_checkpoint.PreviousLastAlive?.ToLocalTime():yyyy-MM-dd HH:mm:ss}.";
        var read = _source.CaughtUp > 0 ? $" {_source.CaughtUp} event(s) written while the agent was not running were read back from the Windows logs." : "";
        return new RdpEventDto
        {
            EventType = RdpEventType.AgentStarted,
            Timestamp = DateTimeOffset.UtcNow,
            Details = $"Agent {Version} started. {previous}{read}",
        };
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_identity is not null)
            {
                Capture(new RdpEventDto
                {
                    EventType = RdpEventType.AgentStopped,
                    Timestamp = DateTimeOffset.UtcNow,
                    Details = "The agent service is stopping (service stopped, update, or Windows shutting down). Until it runs again nothing is reported live; "
                            + "missed logons are read back when it starts.",
                });
                foreach (var summary in _failedLogons.TakeSummaries(DateTime.MaxValue)) { summary.AgentId = _identity.AgentId; _queue.Enqueue(summary); }
                if (!string.IsNullOrEmpty(_identity.ApiKey))
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await FlushQueueAsync(cts.Token);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not report the stop to the server");
        }
        finally
        {
            _checkpoint.MarkStopped();
        }
        await base.StopAsync(cancellationToken);
    }

    private async Task EnsureRegisteredAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested && string.IsNullOrEmpty(_identity.ApiKey))
        {
            try
            {
                var request = new AgentRegistrationRequest
                {
                    AgentId = _identity.AgentId,
                    Hostname = Environment.MachineName,
                    IpAddress = GetLocalIpAddress(),
                    OsVersion = Environment.OSVersion.VersionString,
                    AgentVersion = Version,
                };

                var response = await _api.RegisterAsync(request, ct);
                if (response is not null && !string.IsNullOrEmpty(response.ApiKey))
                {
                    _identity.ApiKey = response.ApiKey;
                    _identityStore.Save(_identity);
                    _api.SetApiKey(_identity.ApiKey);
                    _logger.LogInformation("Successfully registered with server as agent {AgentId}", _identity.AgentId);
                    RemoveEnrollmentTokenFromSettings();
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Registration with server failed, retrying in {Seconds}s", backoff.TotalSeconds);
            }

            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (TaskCanceledException)
            {
                return;
            }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 300));
        }
    }

    /// <summary>
    /// The shared enrollment token is needed only once. After the agent has its own key the token is removed from
    /// appsettings.json, so it cannot be read there later and used to enroll fake agents (audit findings 5 and 11).
    /// </summary>
    private void RemoveEnrollmentTokenFromSettings()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        try
        {
            if (!File.Exists(file)) return;
            var root = JsonNode.Parse(File.ReadAllText(file), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (root?["Agent"] is not JsonObject agent) return;
            var token = agent["EnrollmentToken"]?.GetValue<string>();
            if (string.IsNullOrEmpty(token)) return;
            agent["EnrollmentToken"] = "";
            File.WriteAllText(file, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            _logger.LogWarning("The enrollment token was removed from {File}: this agent is enrolled and does not need it any more. " +
                               "Put it back only to enroll this agent again.", file);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove the enrollment token from {File}; remove it by hand (Agent:EnrollmentToken = \"\")", file);
        }
    }

    private async Task FlushQueueAsync(CancellationToken ct)
    {
        var sent = 0;
        for (var i = 0; i < MaxBatchesPerFlush; i++)
        {
            var (pending, lines) = _queue.Peek(BatchSize);
            if (lines == 0) break;
            if (pending.Count > 0 && !await _api.SendEventsAsync(new RdpEventBatchRequest { Events = pending }, ct))
            {
                _logger.LogWarning("Server unreachable, {Count} event(s) remain queued locally", _queue.Count());
                break;
            }
            _queue.RemoveFirst(lines);
            sent += pending.Count;
            if (pending.Count < BatchSize) break;
        }
        if (sent > 0) _logger.LogInformation("Sent {Count} event(s) to the server", sent);
    }

    private static string? GetLocalIpAddress()
    {
        try
        {
            var candidate = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            return candidate?.Address.ToString();
        }
        catch
        {
            return null;
        }
    }
}
