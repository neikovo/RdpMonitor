using System.Diagnostics.Eventing.Reader;
using System.Xml.Linq;
using RdpMonitor.Shared;

namespace RdpMonitor.Agent;

/// <summary>
/// Watches the two Windows event logs that carry RDP session activity and turns matching
/// records into <see cref="RdpEventDto"/> instances via <see cref="OnEvent"/>.
///
/// - Microsoft-Windows-TerminalServices-LocalSessionManager/Operational: session logon/logoff/
///   disconnect/reconnect (event IDs 21, 23, 24, 25) — reliable session lifecycle signal.
/// - Security log: 4624 (successful logon, LogonType 10 = RemoteInteractive) and 4625 (failed logon,
///   LogonType 10) — captures failed RDP attempts and gives us the source IP for successful ones.
/// </summary>
public class RdpSessionMonitor
{
    private readonly ILogger<RdpSessionMonitor> _logger;
    private readonly EventLogSource _source;

    public event Action<RdpEventDto>? OnEvent;

    public RdpSessionMonitor(ILogger<RdpSessionMonitor> logger, EventLogSource source)
    {
        _logger = logger;
        _source = source;
    }

    public void Start()
    {
        if (_source.Subscribe("TS:21-25", "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational",
                "EventID=21 or EventID=23 or EventID=24 or EventID=25", HandleTerminalServicesEvent))
            _logger.LogInformation("Subscribed to the RDP session log");

        if (_source.Subscribe("Security:4625", "Security", "EventID=4625", HandleSecurityEvent))
            _logger.LogInformation("Subscribed to failed logons (Security 4625)");

        // tampering with the monitoring itself (audit finding 8)
        _source.Subscribe("Security:1102", "Security", "EventID=1102", HandleSecurityLogCleared);
        _source.Subscribe("Security:4719", "Security", "EventID=4719", HandleAuditPolicyChanged);
        _source.Subscribe("System:104", "System", "EventID=104", HandleOtherLogCleared);
    }

    private void HandleSecurityLogCleared(EventRecord record)
    {
        var data = ExtractEventData(record);
        var user = Account(data, "SubjectDomainName", "SubjectUserName");
        Raise(RdpEventType.SecurityLogCleared, user, null, null, record.TimeCreated, "The Security event log was cleared (event 1102)");
    }

    private void HandleOtherLogCleared(EventRecord record)
    {
        var data = ExtractEventData(record);
        data.TryGetValue("Channel", out var channel);
        var user = Account(data, "SubjectDomainName", "SubjectUserName");
        Raise(RdpEventType.SecurityLogCleared, user, null, null, record.TimeCreated, $"The event log '{channel}' was cleared (System event 104)");
    }

    private void HandleAuditPolicyChanged(EventRecord record)
    {
        var data = ExtractEventData(record);
        var user = Account(data, "SubjectDomainName", "SubjectUserName");
        string? text = null;
        try { text = record.FormatDescription(); } catch { /* message files missing */ }
        text = string.IsNullOrWhiteSpace(text)
            ? $"CategoryId={data.GetValueOrDefault("CategoryId")}; SubcategoryId={data.GetValueOrDefault("SubcategoryId")}; Changes={data.GetValueOrDefault("AuditPolicyChanges")}"
            : string.Join(" ", text.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()));
        if (text.Length > 600) text = text[..600];
        Raise(RdpEventType.AuditPolicyChanged, user, null, null, record.TimeCreated, "Audit policy changed (event 4719): " + text);
    }

    private static string? Account(Dictionary<string, string> data, string domainKey, string userKey)
    {
        data.TryGetValue(userKey, out var user);
        data.TryGetValue(domainKey, out var domain);
        if (string.IsNullOrEmpty(user) || user == "-") return null;
        return string.IsNullOrEmpty(domain) || domain == "-" ? user : $"{domain}\\{user}";
    }

    private void HandleTerminalServicesEvent(EventRecord record)
    {
        var data = ExtractEventData(record);
        var eventType = record.Id switch
        {
            21 => RdpEventType.RdpLogonSuccess,
            23 => RdpEventType.RdpLogoff,
            24 => RdpEventType.RdpDisconnect,
            25 => RdpEventType.RdpReconnect,
            _ => (RdpEventType?)null
        };
        if (eventType is null) return;

        data.TryGetValue("User", out var user);
        data.TryGetValue("Address", out var address);
        int? sessionId = data.TryGetValue("SessionID", out var sid) && int.TryParse(sid, out var s) ? s : null;

        Raise(eventType.Value, user, address, sessionId, record.TimeCreated);
    }

    private void HandleSecurityEvent(EventRecord record)
    {
        var data = ExtractEventData(record);

        // 4625 = failed logon. With NLA enabled (default on Server 2022) a failed RDP attempt is logged
        // as LogonType 3 (network); without NLA it is LogonType 10 (RemoteInteractive).
        data.TryGetValue("LogonType", out var logonType);
        if (logonType != "3" && logonType != "10") return;

        data.TryGetValue("TargetUserName", out var user);
        data.TryGetValue("IpAddress", out var ip);
        data.TryGetValue("Status", out var status);
        data.TryGetValue("SubStatus", out var subStatus);

        // Skip empty names and machine-account noise
        if (string.IsNullOrEmpty(user) || user == "-" || user.EndsWith("$")) return;

        var details = $"LogonType={logonType}; Status={status}; SubStatus={subStatus}";
        Raise(RdpEventType.RdpLogonFailed, user, string.IsNullOrEmpty(ip) || ip == "-" ? null : ip, null, record.TimeCreated, details);
    }

    private void Raise(RdpEventType type, string? user, string? sourceIp, int? sessionId, DateTime? timeCreated, string? details = null)
    {
        OnEvent?.Invoke(new RdpEventDto
        {
            EventType = type,
            Username = user,
            SourceIp = sourceIp,
            SessionId = sessionId,
            Details = details,
            Timestamp = timeCreated.HasValue ? new DateTimeOffset(timeCreated.Value.ToUniversalTime()) : DateTimeOffset.UtcNow,
        });
    }

    internal static Dictionary<string, string> ExtractEventData(EventRecord record)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // DTDs are never part of a Windows event: refuse them outright (no entity expansion, no external resolver)
            using var reader = System.Xml.XmlReader.Create(new StringReader(record.ToXml()),
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            var xml = XDocument.Load(reader);
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            foreach (var dataNode in xml.Descendants(ns + "Data"))
            {
                var name = dataNode.Attribute("Name")?.Value;
                if (name is not null)
                    result[name] = dataNode.Value;
            }

            // TerminalServices-LocalSessionManager events (21/23/24/25) keep User, Address and SessionID
            // as plain child elements of <UserData><EventXML>, not as <Data Name="..."> nodes.
            var userData = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "UserData");
            if (userData is not null)
            {
                foreach (var leaf in userData.Descendants().Where(e => !e.HasElements))
                {
                    var name = leaf.Name.LocalName;
                    if (!result.ContainsKey(name))
                        result[name] = leaf.Value;
                }
            }
        }
        catch
        {
            // ignore malformed XML; caller will just see missing fields
        }
        return result;
    }
}
