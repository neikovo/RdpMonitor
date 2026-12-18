using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RdpMonitor.Server.Data;
using RdpMonitor.Shared;

namespace RdpMonitor.Server.Services;

/// <summary>
/// Telegram settings, kept in the AppSettings table of the database (its folder is readable only by
/// SYSTEM and Administrators). The admin changes them on the Settings page; the bot token is never shown back.
/// </summary>
public class TelegramSettings
{
    private const string KeyEnabled = "Telegram.Enabled";
    private const string KeyToken = "Telegram.BotToken";
    private const string KeyChatId = "Telegram.ChatId";
    private const string KeyProxy = "Telegram.Proxy";
    private const string KeyBotName = "Telegram.BotName";

    public bool Enabled { get; set; }
    public string BotToken { get; set; } = "";
    public string ChatId { get; set; } = "";
    public string Proxy { get; set; } = "";
    /// <summary>The bot's @username as Telegram reported it when the token was saved (display only).</summary>
    public string BotName { get; set; } = "";

    public bool HasToken => !string.IsNullOrWhiteSpace(BotToken);
    public bool IsReady => Enabled && HasToken && !string.IsNullOrWhiteSpace(ChatId);

    public static async Task<TelegramSettings> LoadAsync(AppDbContext db, CancellationToken ct)
    {
        var rows = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith("Telegram."))
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

        return new TelegramSettings
        {
            Enabled = rows.GetValueOrDefault(KeyEnabled) == "true",
            BotToken = rows.GetValueOrDefault(KeyToken) ?? "",
            ChatId = rows.GetValueOrDefault(KeyChatId) ?? "",
            Proxy = rows.GetValueOrDefault(KeyProxy) ?? "",
            BotName = rows.GetValueOrDefault(KeyBotName) ?? "",
        };
    }

    public async Task SaveAsync(AppDbContext db, CancellationToken ct)
    {
        await SetAsync(db, KeyEnabled, Enabled ? "true" : "false", ct);
        await SetAsync(db, KeyToken, BotToken, ct);
        await SetAsync(db, KeyChatId, ChatId, ct);
        await SetAsync(db, KeyProxy, Proxy, ct);
        await SetAsync(db, KeyBotName, BotName, ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task SetAsync(AppDbContext db, string key, string value, CancellationToken ct)
    {
        var row = await db.AppSettings.FindAsync(new object[] { key }, ct);
        if (row is null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }
}

public record TelegramChat(string Id, string Name, string Type);

/// <summary>
/// Sends messages through the Telegram Bot API (https://api.telegram.org). Messages are plain text, so nothing that
/// comes from a monitored machine can add formatting or links. The bot token is part of the request address, so this
/// class uses its own HttpClient (no request logging) and removes the token from every error text it returns.
/// </summary>
public class TelegramService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private const int MaxMessageLength = 4000; // Telegram's limit is 4096 characters

    private readonly ILogger<TelegramService> _logger;
    private readonly object _lock = new();
    private HttpClient? _client;
    private string? _clientProxy;

    private readonly string _apiBase;

    public TelegramService(ILogger<TelegramService> logger, IConfiguration config)
    {
        _logger = logger;
        // Only for testing against a local stand-in for Telegram on this computer; normal installs never set it.
        // Any other address is ignored, so a changed setting cannot send the bot token elsewhere (finding N7).
        _apiBase = "https://api.telegram.org";
        var testBase = config["Telegram:ApiBaseUrl"];
        if (!string.IsNullOrWhiteSpace(testBase))
        {
            if (Uri.TryCreate(testBase, UriKind.Absolute, out var u) && u.IsLoopback && (u.Scheme == "http" || u.Scheme == "https"))
            {
                _apiBase = testBase.TrimEnd('/');
                logger.LogWarning("TEST SETTING: Telegram messages go to {Url} instead of Telegram (Telegram:ApiBaseUrl)", _apiBase);
            }
            else
            {
                logger.LogWarning("Telegram:ApiBaseUrl is ignored: only an address on this computer is allowed (testing only)");
            }
        }
    }

    public record CallResult(bool Ok, string? Error, JsonElement Result, int RetryAfterSeconds = 0);

    public async Task<bool> SendAlertAsync(TelegramSettings s, EventEntity evt, AgentEntity agent, CancellationToken ct)
    {
        var r = await SendTextAsync(s, BuildAlertText(evt, agent), ct);
        if (!r.Ok) _logger.LogError("Failed to send Telegram alert for event {EventId}: {Error}", evt.Id, r.Error);
        return r.Ok;
    }

    public async Task<CallResult> SendTextAsync(TelegramSettings s, string text, CancellationToken ct)
    {
        if (text.Length > MaxMessageLength) text = text[..MaxMessageLength] + "…";
        var payload = new Dictionary<string, object>
        {
            ["chat_id"] = s.ChatId.Trim(),
            ["text"] = text,
            ["disable_web_page_preview"] = true,
        };

        var r = await CallAsync(s.BotToken, s.Proxy, "sendMessage", payload, ct);
        if (!r.Ok && r.RetryAfterSeconds is > 0 and <= 30)
        {
            // Telegram asks us to slow down: wait as told and try once more.
            await Task.Delay(TimeSpan.FromSeconds(r.RetryAfterSeconds), ct);
            r = await CallAsync(s.BotToken, s.Proxy, "sendMessage", payload, ct);
        }
        return r;
    }

    /// <summary>Checks a token. Returns the bot's @username, or an error text.</summary>
    public async Task<(string? BotName, string? Error)> GetMeAsync(string token, string proxy, CancellationToken ct)
    {
        var r = await CallAsync(token, proxy, "getMe", null, ct);
        if (!r.Ok) return (null, r.Error);
        var name = r.Result.TryGetProperty("username", out var u) ? "@" + u.GetString() : "(bot)";
        return (name, null);
    }

    /// <summary>The chats that recently wrote to the bot or added it to a group (Telegram keeps them about 24 hours).</summary>
    public async Task<(List<TelegramChat> Chats, string? Error)> FindChatsAsync(string token, string proxy, CancellationToken ct)
    {
        var r = await CallAsync(token, proxy, "getUpdates", new Dictionary<string, object> { ["timeout"] = 0, ["limit"] = 100 }, ct);
        if (!r.Ok) return (new(), r.Error);

        var chats = new Dictionary<string, TelegramChat>();
        if (r.Result.ValueKind == JsonValueKind.Array)
        {
            foreach (var update in r.Result.EnumerateArray())
            {
                foreach (var field in new[] { "message", "edited_message", "channel_post", "my_chat_member", "chat_member" })
                {
                    if (!update.TryGetProperty(field, out var obj) || !obj.TryGetProperty("chat", out var chat)) continue;
                    if (!chat.TryGetProperty("id", out var idEl)) continue;
                    var id = idEl.GetRawText();
                    var type = chat.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                    var name = Str(chat, "title") ?? JoinName(Str(chat, "first_name"), Str(chat, "last_name")) ?? Str(chat, "username") ?? id;
                    chats[id] = new TelegramChat(id, InputSanitizer.Line(name, 100) ?? id, type);
                }
            }
        }
        return (chats.Values.ToList(), null);
    }

    private async Task<CallResult> CallAsync(string token, string proxy, string method, object? payload, CancellationToken ct)
    {
        token = (token ?? "").Trim();
        if (token.Length == 0) return new CallResult(false, "No bot token is set.", default);

        var url = $"{_apiBase}/bot{token}/{method}";
        try
        {
            var client = GetClient(proxy);
            using var response = payload is null
                ? await client.GetAsync(url, ct)
                : await client.PostAsJsonAsync(url, payload, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException) { return new CallResult(false, $"Unexpected answer from Telegram (HTTP {(int)response.StatusCode}).", default); }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                    return new CallResult(true, null, root.TryGetProperty("result", out var res) ? res.Clone() : default);

                var description = Str(root, "description") ?? "unknown error";
                var retryAfter = root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var ra) && ra.TryGetInt32(out var sec) ? sec : 0;
                var hint = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => " - the bot token is wrong or was revoked in @BotFather.",
                    HttpStatusCode.NotFound => " - the bot token is wrong.",
                    HttpStatusCode.BadRequest when description.Contains("chat not found", StringComparison.OrdinalIgnoreCase)
                        => " - check the chat ID, and write to the bot (or add it to the group) first.",
                    HttpStatusCode.Forbidden => " - the bot was blocked or removed from the chat.",
                    _ => "",
                };
                return new CallResult(false, Scrub($"Telegram answered {(int)response.StatusCode}: {description}{hint}", token), default, retryAfter);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CallResult(false, $"No answer from api.telegram.org within {RequestTimeout.TotalSeconds:0} seconds. Check that this server can reach it on port 443 (firewall/proxy).", default);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var inner = ex.InnerException?.Message is { } m ? $" ({m})" : "";
            return new CallResult(false, Scrub($"Could not reach api.telegram.org: {ex.Message}{inner}", token), default);
        }
    }

    private HttpClient GetClient(string proxy)
    {
        proxy = (proxy ?? "").Trim();
        lock (_lock)
        {
            if (_client is null || _clientProxy != proxy)
            {
                var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) };
                if (proxy.Length > 0) handler.Proxy = new WebProxy(proxy);
                // the previous client is not disposed: a send may still be using it; it is collected later
                _client = new HttpClient(handler) { Timeout = RequestTimeout };
                _clientProxy = proxy;
            }
            return _client;
        }
    }

    public static bool IsValidProxy(string? proxy) =>
        string.IsNullOrWhiteSpace(proxy)
        || (Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));

    public static string BuildAlertText(EventEntity evt, AgentEntity agent)
    {
        var mark = evt.Severity switch
        {
            AlertSeverity.Critical or AlertSeverity.High => "🔴",
            AlertSeverity.Medium => "🟠",
            AlertSeverity.Low => "🟡",
            _ => "⚪",
        };
        var details = evt.Details ?? "-";
        if (details.Length > 1500) details = details[..1500] + "…";

        return $"""
            {mark} {evt.Severity} - {evt.EventType}
            Server: {agent.Hostname} ({agent.IpAddress ?? "-"})
            User: {evt.Username ?? "-"}
            Source IP: {evt.SourceIp ?? "-"}
            Time: {evt.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}
            {details}
            """;
    }

    private static string Scrub(string text, string token) =>
        string.IsNullOrEmpty(token) ? text : text.Replace(token, "***", StringComparison.Ordinal);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? JoinName(string? first, string? last)
    {
        var s = $"{first} {last}".Trim();
        return s.Length == 0 ? null : s;
    }
}
