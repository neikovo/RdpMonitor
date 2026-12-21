using System.Text.Json;

namespace RdpMonitor.Agent;

public class AgentIdentity
{
    public Guid AgentId { get; set; }
    public string ApiKey { get; set; } = "";
}

/// <summary>
/// Persists the agent's identity (its GUID and the API key issued by the server on first registration)
/// so re-registration isn't needed after a service restart.
/// </summary>
public class AgentIdentityStore
{
    private readonly string _path;
    private readonly object _lock = new();

    public AgentIdentityStore(ILogger<AgentIdentityStore> logger)
    {
        _path = AgentData.PathOf("agent-state.json");
        // a file created in advance by another user (to learn the API key later) is not used (audit finding 4)
        AgentData.CheckOwner(_path, logger);
    }

    public AgentIdentity LoadOrCreate()
    {
        lock (_lock)
        {
            if (File.Exists(_path))
            {
                try
                {
                    var json = File.ReadAllText(_path);
                    var existing = JsonSerializer.Deserialize<AgentIdentity>(json);
                    if (existing is not null && existing.AgentId != Guid.Empty)
                    {
                        RdpMonitor.Shared.FileProtection.Restrict(_path); // also lock a file written by an older version
                        return existing;
                    }
                }
                catch
                {
                    // corrupt file — fall through and regenerate
                }
            }

            var identity = new AgentIdentity { AgentId = Guid.NewGuid(), ApiKey = "" };
            Save(identity);
            return identity;
        }
    }

    public void Save(AgentIdentity identity)
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(identity, new JsonSerializerOptions { WriteIndented = true });
            // holds this agent's API key: written to a new file that is locked BEFORE the key goes in, then moved in place
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, "");
            RdpMonitor.Shared.FileProtection.Restrict(tmp);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
    }
}
