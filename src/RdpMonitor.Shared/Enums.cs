namespace RdpMonitor.Shared;

public enum RdpEventType
{
    RdpLogonSuccess,
    RdpLogonFailed,
    RdpLogoff,
    RdpDisconnect,
    RdpReconnect,
    SessionLocked,
    SessionUnlocked,
    // Reserved for future process/file audit phase
    ProcessStarted,
    ProcessStopped,
    FileCreated,
    FileModified,
    FileDeleted,
    // 1.8.0: tampering with the monitoring itself (audit finding 8)
    /// <summary>The Security event log was cleared (event 1102).</summary>
    SecurityLogCleared,
    /// <summary>The audit policy was changed (event 4719), e.g. failed-logon auditing switched off.</summary>
    AuditPolicyChanged,
    /// <summary>The agent started (after a restart, an update, or a crash/kill: see Details).</summary>
    AgentStarted,
    /// <summary>The agent service was stopped.</summary>
    AgentStopped,
    /// <summary>The agent had to drop events (flood protection or full queue): some activity is not recorded.</summary>
    EventsDropped,
    /// <summary>Made by the server: the agent has not reported for several minutes.</summary>
    AgentOffline,
    /// <summary>Made by the server: an agent that was offline reports again.</summary>
    AgentBackOnline,
}

public enum AlertSeverity
{
    Info = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4,
}

public enum AgentStatus
{
    Unknown = 0,
    Online = 1,
    Offline = 2,
}
