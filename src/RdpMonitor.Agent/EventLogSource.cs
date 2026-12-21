using System.Collections.Concurrent;
using System.Diagnostics.Eventing.Reader;

namespace RdpMonitor.Agent;

/// <summary>
/// Subscribes to Windows event log records. Each subscription has a name under which the last handled record is
/// remembered (<see cref="MonitoringCheckpoint"/>); at start the records written while the agent was not running
/// (at most <see cref="MaxCatchUp"/>, at most 7 days old) are read first, so a stopped agent does not mean lost events.
/// </summary>
public class EventLogSource : IDisposable
{
    public const int MaxCatchUp = 5000;
    private static readonly TimeSpan MaxCatchUpAge = TimeSpan.FromDays(7);

    private readonly MonitoringCheckpoint _checkpoint;
    private readonly ILogger<EventLogSource> _logger;
    private readonly List<EventLogWatcher> _watchers = new();
    private int _caughtUp;

    /// <summary>Raised when more records were missed than are read after a restart: (subscription, records not read).</summary>
    public event Action<string, int>? CatchUpLimited;

    /// <summary>How many missed records were read after the restart (all subscriptions).</summary>
    public int CaughtUp => _caughtUp;

    public EventLogSource(MonitoringCheckpoint checkpoint, ILogger<EventLogSource> logger)
    {
        _checkpoint = checkpoint;
        _logger = logger;
    }

    /// <param name="idFilter">XPath condition on System, e.g. "EventID=4625" or "EventID=4624 or EventID=4625".</param>
    public bool Subscribe(string name, string logName, string idFilter, Action<EventRecord> handler)
    {
        var seen = new ConcurrentDictionary<long, byte>();
        void Process(EventRecord record)
        {
            var id = record.RecordId;
            if (id is long rid)
            {
                if (!seen.TryAdd(rid, 0)) return; // already handled (live and catch-up may overlap)
                if (seen.Count > 20000)
                    foreach (var k in seen.Keys) if (k < rid - 10000) seen.TryRemove(k, out _);
            }
            try { handler(record); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to process an event from {Name}", name); }
            if (id is long done) _checkpoint.Advance(name, done);
        }

        try
        {
            var watcher = new EventLogWatcher(new EventLogQuery(logName, PathType.LogName, $"*[System[({idFilter})]]"));
            watcher.EventRecordWritten += (_, e) =>
            {
                if (e.EventRecord is null) return;
                try { Process(e.EventRecord); }
                finally { e.EventRecord.Dispose(); }
            };
            watcher.Enabled = true;
            _watchers.Add(watcher);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not subscribe to the event log {Log} ({Name}); this source is not monitored", logName, name);
            return false;
        }

        CatchUp(name, logName, idFilter, Process);
        return true;
    }

    private void CatchUp(string name, string logName, string idFilter, Action<EventRecord> process)
    {
        try
        {
            var newest = NewestRecordId(logName);
            var last = _checkpoint.Get(name);
            if (last <= 0)
            {
                // first start with this version: nothing to catch up, but remember where the log is now
                if (newest > 0) _checkpoint.Advance(name, newest);
                return;
            }
            if (newest >= 0 && newest < last)
            {
                _logger.LogWarning("The {Log} log starts again at a lower record number than last time: it was cleared. Reading what it holds now.", logName);
                _checkpoint.Reset(name);
                last = 0;
            }

            var maxAgeMs = (long)MaxCatchUpAge.TotalMilliseconds;
            var query = new EventLogQuery(logName, PathType.LogName,
                $"*[System[({idFilter}) and (EventRecordID > {last}) and TimeCreated[timediff(@SystemTime) <= {maxAgeMs}]]]");
            using var reader = new EventLogReader(query);
            int read = 0, skipped = 0;
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    if (read < MaxCatchUp) { process(record); read++; }
                    else if (++skipped >= 1_000_000) break;
                }
            }
            if (read > 0)
            {
                Interlocked.Add(ref _caughtUp, read);
                _logger.LogInformation("Read {Count} event(s) of {Name} that were written while the agent was not running", read, name);
            }
            if (skipped > 0) CatchUpLimited?.Invoke(name, skipped);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the events of {Name} missed while the agent was not running", name);
        }
    }

    private static long NewestRecordId(string logName)
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(logName, PathType.LogName, "*") { ReverseDirection = true });
            using var record = reader.ReadEvent();
            return record?.RecordId ?? 0;
        }
        catch
        {
            return -1;
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers) { w.Enabled = false; w.Dispose(); }
        _watchers.Clear();
    }
}
