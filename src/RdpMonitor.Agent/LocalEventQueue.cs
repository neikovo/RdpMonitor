using System.Text.Json;
using RdpMonitor.Shared;

namespace RdpMonitor.Agent;

/// <summary>
/// Durable on-disk queue so events survive a temporary loss of connectivity to the central server.
/// Events are appended as JSON lines; the worker delivers them in order and trims the file only after the server
/// accepted a batch. The queue holds at most <see cref="MaxEvents"/> events (audit finding 3): further events are
/// counted and reported as one "events dropped" event when there is room again.
/// </summary>
public class LocalEventQueue
{
    public const int MaxEvents = 100_000;

    private readonly string _path;
    private readonly object _lock = new();
    private readonly ILogger<LocalEventQueue> _logger;
    private int _count;
    private int _dropped;
    private DateTimeOffset _firstDropped;

    public LocalEventQueue(ILogger<LocalEventQueue> logger)
    {
        _logger = logger;
        _path = AgentData.PathOf("events.queue.jsonl");
        AgentData.CheckOwner(_path, logger); // a queue planted by another user is not sent
        FileProtection.Restrict(_path);       // also lock a queue file written by an older version
        _count = File.Exists(_path) ? File.ReadLines(_path).Count(l => !string.IsNullOrWhiteSpace(l)) : 0;
    }

    public void Enqueue(RdpEventDto evt)
    {
        lock (_lock)
        {
            if (_count >= MaxEvents)
            {
                if (_dropped++ == 0)
                {
                    _firstDropped = DateTimeOffset.UtcNow;
                    _logger.LogError("The local event queue is full ({Max} events waiting, server unreachable for a long time): new events are NOT recorded until it drains", MaxEvents);
                }
                return;
            }

            if (_dropped > 0 && _count < MaxEvents - 1)
            {
                Append(new RdpEventDto
                {
                    AgentId = evt.AgentId,
                    EventType = RdpEventType.EventsDropped,
                    Timestamp = _firstDropped,
                    Details = $"The agent's local queue was full ({MaxEvents} events waiting for the server): {_dropped} event(s) from {_firstDropped.ToLocalTime():yyyy-MM-dd HH:mm} on were NOT recorded.",
                });
                _dropped = 0;
            }
            Append(evt);
        }
    }

    private void Append(RdpEventDto evt)
    {
        var isNew = !File.Exists(_path);
        File.AppendAllText(_path, JsonSerializer.Serialize(evt) + Environment.NewLine);
        if (isNew) FileProtection.Restrict(_path); // queued events must not be readable or editable by ordinary local users
        _count++;
    }

    /// <summary>Reads up to <paramref name="maxCount"/> queued events without removing them; also returns how many lines that was.</summary>
    public (List<RdpEventDto> Events, int Lines) Peek(int maxCount)
    {
        lock (_lock)
        {
            var result = new List<RdpEventDto>();
            var lines = 0;
            if (!File.Exists(_path)) return (result, 0);

            foreach (var line in File.ReadLines(_path))
            {
                lines++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var evt = JsonSerializer.Deserialize<RdpEventDto>(line);
                    if (evt is not null) result.Add(evt);
                }
                catch
                {
                    // skip malformed line (it is removed together with the batch)
                }
                if (result.Count >= maxCount) break;
            }
            return (result, lines);
        }
    }

    /// <summary>Removes the first <paramref name="lines"/> lines from the queue (call after a successful send).</summary>
    public void RemoveFirst(int lines)
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) return;
            var tmp = _path + ".tmp";
            File.WriteAllLines(tmp, File.ReadLines(_path).Skip(lines));
            FileProtection.Restrict(tmp);
            File.Move(tmp, _path, overwrite: true);
            _count = File.ReadLines(_path).Count(l => !string.IsNullOrWhiteSpace(l));
        }
    }

    public int Count()
    {
        lock (_lock) return _count;
    }
}
