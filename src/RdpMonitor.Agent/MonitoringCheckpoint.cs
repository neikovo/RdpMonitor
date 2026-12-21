using System.Text.Json;
using RdpMonitor.Shared;

namespace RdpMonitor.Agent;

/// <summary>
/// Remembers, per watched event log query, the last event record that was handled, and whether the agent stopped
/// normally. After a restart (update, reboot, crash or someone stopping the service) the agent reads the events it
/// missed from the Windows logs instead of starting from "now" (audit finding 8).
/// </summary>
public class MonitoringCheckpoint
{
    private sealed class State
    {
        public Dictionary<string, long> Positions { get; set; } = new();
        public bool Running { get; set; }
        public DateTimeOffset? LastAlive { get; set; }
        public DateTimeOffset? StoppedAt { get; set; }
    }

    private readonly string _path;
    private readonly object _lock = new();
    private readonly ILogger<MonitoringCheckpoint> _logger;
    private State _state = new();
    private bool _dirty;
    private DateTime _lastAliveWrite = DateTime.MinValue;

    /// <summary>False on the very first start (no earlier run known).</summary>
    public bool HadPreviousRun { get; }
    public bool PreviousStopWasClean { get; }
    public DateTimeOffset? PreviousLastAlive { get; }
    public DateTimeOffset? PreviousStoppedAt { get; }

    public MonitoringCheckpoint(ILogger<MonitoringCheckpoint> logger)
    {
        _logger = logger;
        _path = AgentData.PathOf("agent-checkpoint.json");
        if (AgentData.CheckOwner(_path, logger) && File.Exists(_path))
        {
            try
            {
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? new State();
                HadPreviousRun = true;
                PreviousStopWasClean = !_state.Running;
                PreviousLastAlive = _state.LastAlive;
                PreviousStoppedAt = _state.StoppedAt;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The checkpoint file could not be read; events missed while the agent was stopped cannot be read this time");
                _state = new State();
            }
        }
    }

    public long Get(string name)
    {
        lock (_lock) return _state.Positions.GetValueOrDefault(name);
    }

    public void Advance(string name, long recordId)
    {
        lock (_lock)
        {
            if (recordId <= _state.Positions.GetValueOrDefault(name)) return;
            _state.Positions[name] = recordId;
            _dirty = true;
        }
    }

    /// <summary>The log was cleared: its record numbers started again.</summary>
    public void Reset(string name)
    {
        lock (_lock) { _state.Positions[name] = 0; _dirty = true; }
    }

    public void MarkRunning()
    {
        lock (_lock) { _state.Running = true; _state.LastAlive = DateTimeOffset.UtcNow; _dirty = true; }
        Save();
    }

    public void MarkStopped()
    {
        lock (_lock) { _state.Running = false; _state.StoppedAt = DateTimeOffset.UtcNow; _state.LastAlive = DateTimeOffset.UtcNow; _dirty = true; }
        Save();
    }

    /// <summary>Called every few seconds by the worker: writes positions that moved, and a sign of life once a minute.</summary>
    public void SaveIfDirty()
    {
        if (DateTime.UtcNow - _lastAliveWrite >= TimeSpan.FromMinutes(1))
        {
            lock (_lock) { _state.LastAlive = DateTimeOffset.UtcNow; _dirty = true; }
            _lastAliveWrite = DateTime.UtcNow;
        }
        Save();
    }

    private void Save()
    {
        string json;
        lock (_lock)
        {
            if (!_dirty) return;
            json = JsonSerializer.Serialize(_state);
            _dirty = false;
        }
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            FileProtection.Restrict(tmp);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the checkpoint file");
            lock (_lock) _dirty = true;
        }
    }
}
