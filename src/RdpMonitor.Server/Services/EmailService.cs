using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;
using RdpMonitor.Server.Data;

namespace RdpMonitor.Server.Services;

public class EmailService
{
    private readonly SmtpOptions _smtp;
    private readonly ILogger<EmailService> _logger;

    public EmailService(IOptions<SmtpOptions> smtp, ILogger<EmailService> logger)
    {
        _smtp = smtp.Value;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_smtp.Host) && !string.IsNullOrWhiteSpace(_smtp.FromAddress);

    public static bool IsValidAddress(string? address) =>
        !string.IsNullOrWhiteSpace(address) && MailAddress.TryCreate(address.Trim(), out var m) && m.Address == address.Trim();

    public async Task<bool> SendAlertAsync(IEnumerable<string> recipients, EventEntity evt, AgentEntity agent, TimeSpan timeout, CancellationToken ct)
    {
        // the host name comes from the monitored machine: strip control characters so it cannot inject mail headers
        var subject = $"[RDP Monitor] {evt.Severity} - {evt.EventType} on {InputSanitizer.Line(agent.Hostname, 100)}";
        var ok = await SendTextAsync(recipients, subject, BuildBody(evt, agent), timeout, ct);
        if (!ok) _logger.LogError("Alert e-mail for event {EventId} was not sent", evt.Id);
        return ok;
    }

    /// <summary>
    /// Sends one plain-text message. Addresses that are not valid are skipped (and logged) instead of stopping the
    /// mail to everyone; the whole send is given up after <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> SendTextAsync(IEnumerable<string> recipients, string subject, string body, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsConfigured) return false;

        var valid = new List<string>();
        foreach (var r in recipients)
        {
            if (IsValidAddress(r)) valid.Add(r.Trim());
            else _logger.LogWarning("Skipping recipient {Address}: not a valid e-mail address (fix it in Settings)", r);
        }
        if (valid.Count == 0) return false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var client = new SmtpClient(_smtp.Host, _smtp.Port)
            {
                EnableSsl = _smtp.UseSsl,
                Timeout = (int)timeout.TotalMilliseconds,
            };
            if (!string.IsNullOrEmpty(_smtp.Username))
                client.Credentials = new NetworkCredential(_smtp.Username, _smtp.Password);

            using var message = new MailMessage
            {
                From = new MailAddress(_smtp.FromAddress, _smtp.FromName),
                Subject = subject,
                Body = body,
                IsBodyHtml = false,
            };
            foreach (var to in valid) message.To.Add(to);

            await client.SendMailAsync(message, timeoutCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Mail server {Host}:{Port} did not finish within {Seconds} seconds; e-mail not sent", _smtp.Host, _smtp.Port, timeout.TotalSeconds);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to send e-mail \"{Subject}\"", subject);
            return false;
        }
    }

    private static string BuildBody(EventEntity evt, AgentEntity agent)
    {
        return $"""
            An event with priority {evt.Severity} was detected.

            Server (agent):  {agent.Hostname} ({agent.IpAddress})
            Event type:      {evt.EventType}
            User:            {evt.Username ?? "-"}
            Source IP:       {evt.SourceIp ?? "-"}
            Session:         {evt.SessionId?.ToString() ?? "-"}
            Time:            {evt.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}
            Details:
            {evt.Details ?? "-"}

            --
            RDP Monitor Server
            """;
    }
}
