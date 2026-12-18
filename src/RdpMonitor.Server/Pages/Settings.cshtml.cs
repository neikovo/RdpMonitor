using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RdpMonitor.Server.Data;
using RdpMonitor.Server.Services;
using RdpMonitor.Shared;

namespace RdpMonitor.Server.Pages;

public class SettingsModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ILogger<SettingsModel> _logger;
    private readonly TelegramService _telegram;
    private readonly ChangeLog _changes;

    public SettingsModel(AppDbContext db, ILogger<SettingsModel> logger, TelegramService telegram, ChangeLog changes)
    {
        _db = db;
        _logger = logger;
        _telegram = telegram;
        _changes = changes;
    }

    public TelegramSettings Telegram { get; set; } = new();
    /// <summary>Chats found by "Find chat ID" (shown once, not stored).</summary>
    public List<TelegramChat>? FoundChats { get; set; }

    [BindProperty] public bool TgEnabled { get; set; }
    [BindProperty] public string? TgToken { get; set; }
    [BindProperty] public string? TgChatId { get; set; }

    public List<TelegramRule> TelegramRules { get; set; } = new();
    public List<AgentEntity> AgentList { get; set; } = new();
    [BindProperty] public Guid? NewRuleAgentId { get; set; }
    [BindProperty] public RdpEventType? NewRuleEventType { get; set; }
    [BindProperty] public string? TgProxy { get; set; }

    public int RetentionDaysCurrent { get; set; }
    public int StoredEventCount { get; set; }
    public DateTimeOffset? OldestEvent { get; set; }

    [BindProperty]
    public int RetentionDays { get; set; }

    public List<EventTypeSetting> TypeSettings { get; set; } = new();
    public List<Recipient> Recipients { get; set; } = new();
    public List<IgnoredSource> IgnoredSources { get; set; } = new();

    [BindProperty]
    public string NewRecipientEmail { get; set; } = "";
    [BindProperty]
    public string? NewRecipientName { get; set; }

    [BindProperty]
    public string NewIgnoreAddress { get; set; } = "";
    [BindProperty]
    public string? NewIgnoreNote { get; set; }
    [BindProperty]
    public bool NewIgnoreFailedLogons { get; set; }

    [TempData]
    public string? Message { get; set; }

    [TempData]
    public string? Error { get; set; }

    public async Task OnGetAsync()
    {
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        Telegram = await TelegramSettings.LoadAsync(_db, HttpContext.RequestAborted);
        TgEnabled = Telegram.Enabled;
        TgChatId = Telegram.ChatId;
        AgentList = await _db.Agents.AsNoTracking().OrderBy(a => a.Hostname).ToListAsync();
        TelegramRules = await _db.TelegramRules.AsNoTracking().Include(r => r.Agent).ToListAsync();
        TelegramRules = TelegramRules
            .OrderBy(r => r.Agent is null ? "" : r.Agent.Hostname)
            .ThenBy(r => r.EventType.HasValue ? (int)r.EventType.Value : -1).ToList();
        TgProxy = Telegram.Proxy;

        TypeSettings = await _db.EventTypeSettings.OrderBy(s => s.EventType).ToListAsync();
        Recipients = await _db.Recipients.OrderBy(r => r.Email).ToListAsync();
        IgnoredSources = await _db.IgnoredSources.OrderBy(s => s.Address).ToListAsync();

        RetentionDaysCurrent = await RetentionService.GetDaysAsync(_db, HttpContext.RequestAborted);
        RetentionDays = RetentionDaysCurrent;
        StoredEventCount = await _db.Events.CountAsync();
        OldestEvent = StoredEventCount == 0
            ? null
            : await _db.Events.AsNoTracking().OrderBy(e => e.ReceivedAt).Select(e => (DateTimeOffset?)e.ReceivedAt).FirstOrDefaultAsync();
    }

    public async Task<IActionResult> OnPostSaveRetentionAsync()
    {
        // Read the raw text: a value that is not a whole number must be refused, never silently turned into 0 ("keep forever").
        var raw = Request.Form["RetentionDays"].ToString().Trim();
        if (!int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var days)
            || days < 0 || days > RetentionService.MaxDays)
        {
            Error = $"Enter a whole number of days between 1 and {RetentionService.MaxDays}, or 0 to keep events forever. Nothing was changed.";
            return RedirectToPage();
        }

        await RetentionService.SetDaysAsync(_db, days, HttpContext.RequestAborted);
        await _changes.RecordAsync(days == 0 ? "Event retention set to: keep forever" : $"Event retention set to {days} day(s)");
        _logger.LogWarning("Event retention was set to {Days} day(s) from the dashboard by {Ip}", days, HttpContext.Connection.RemoteIpAddress);
        Message = days == 0
            ? "Events are now kept forever."
            : $"Events older than {days} day(s) are deleted automatically (the cleanup runs every hour, or press \"Clean up now\").";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCleanNowAsync()
    {
        var days = await RetentionService.GetDaysAsync(_db, HttpContext.RequestAborted);
        if (days == 0)
        {
            Error = "Nothing was deleted: events are kept forever (retention is 0).";
            return RedirectToPage();
        }

        var removed = await RetentionService.PurgeAsync(_db, _logger, HttpContext.RequestAborted);
        await _changes.RecordAsync($"\"Clean up now\": {removed} event(s) older than {days} day(s) deleted");
        Message = $"Deleted {removed} event(s) older than {days} day(s).";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAddIgnoredAsync()
    {
        var rule = IpFilter.ParseRule(NewIgnoreAddress, out var error);
        if (rule is null)
        {
            Error = error;
            return RedirectToPage();
        }

        if (IpFilter.IsTooBroad(rule))
        {
            Error = $"{rule} is too wide: it would hide attacks from a large part of the network. At most a /{IpFilter.MinPrefixV4} network "
                  + $"(65,536 addresses) for IPv4 or /{IpFilter.MinPrefixV6} for IPv6 can be ignored. Nothing was added.";
            return RedirectToPage();
        }

        var normalized = rule.ToString();
        if (await _db.IgnoredSources.AnyAsync(s => s.Address == normalized))
        {
            Error = $"{normalized} is already in the list.";
            return RedirectToPage();
        }

        _db.IgnoredSources.Add(new IgnoredSource
        {
            Address = normalized,
            Note = string.IsNullOrWhiteSpace(NewIgnoreNote) ? null : NewIgnoreNote.Trim(),
            IgnoreFailedLogons = NewIgnoreFailedLogons,
            Enabled = true,
        });
        await _db.SaveChangesAsync();
        await _changes.RecordAsync($"Ignored source address added: {normalized}" + (NewIgnoreFailedLogons ? " (also failed logons)" : " (failed logons still recorded)"));
        Message = $"Events from {normalized} will no longer be recorded.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostToggleIgnoredAsync(int id)
    {
        var s = await _db.IgnoredSources.FindAsync(id);
        if (s is not null)
        {
            s.Enabled = !s.Enabled;
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"Ignored source address {s.Address} {(s.Enabled ? "activated (its events are no longer recorded)" : "deactivated")}");
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteIgnoredAsync(int id)
    {
        var s = await _db.IgnoredSources.FindAsync(id);
        if (s is not null)
        {
            _db.IgnoredSources.Remove(s);
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"Ignored source address {s.Address} removed");
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostUpdateTypeAsync(RdpEventType eventType, AlertSeverity severity, bool emailEnabled)
    {
        var setting = await _db.EventTypeSettings.FindAsync(eventType);
        if (setting is not null && Enum.IsDefined(severity))
        {
            var before = $"{setting.Severity}, e-mail {(setting.EmailEnabled ? "on" : "off")}";
            setting.Severity = severity;
            setting.EmailEnabled = emailEnabled;
            await _db.SaveChangesAsync();
            var after = $"{setting.Severity}, e-mail {(setting.EmailEnabled ? "on" : "off")}";
            if (before != after) await _changes.RecordAsync($"Event type {eventType}: {before} -> {after}");
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAddRecipientAsync()
    {
        if (!string.IsNullOrWhiteSpace(NewRecipientEmail))
        {
            if (!EmailService.IsValidAddress(NewRecipientEmail))
            {
                Error = $"\"{NewRecipientEmail.Trim()}\" is not a valid e-mail address. Nothing was added.";
                return RedirectToPage();
            }
            _db.Recipients.Add(new Recipient { Email = NewRecipientEmail.Trim(), DisplayName = NewRecipientName, Enabled = true });
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"E-mail recipient added: {NewRecipientEmail.Trim()}");
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostToggleRecipientAsync(int id)
    {
        var r = await _db.Recipients.FindAsync(id);
        if (r is not null)
        {
            r.Enabled = !r.Enabled;
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"E-mail recipient {r.Email} {(r.Enabled ? "activated" : "deactivated")}");
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteRecipientAsync(int id)
    {
        var r = await _db.Recipients.FindAsync(id);
        if (r is not null)
        {
            _db.Recipients.Remove(r);
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"E-mail recipient {r.Email} removed");
        }
        return RedirectToPage();
    }

    // ---------------- Telegram ----------------

    public async Task<IActionResult> OnPostSaveTelegramAsync()
    {
        var ct = HttpContext.RequestAborted;
        var s = await TelegramSettings.LoadAsync(_db, ct);

        var proxy = (TgProxy ?? "").Trim();
        if (!TelegramService.IsValidProxy(proxy))
        {
            Error = "Proxy must look like http://proxy.company.local:8080 (or stay empty). Nothing was changed.";
            return RedirectToPage(null, null, "telegram");
        }

        var chatId = (TgChatId ?? "").Trim();
        if (chatId.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(chatId, @"^(-?\d{1,20}|@[A-Za-z0-9_]{5,64})$"))
        {
            Error = "Chat ID is a number such as 123456789 or -1001234567890 (use \"Find chat ID\"). Nothing was changed.";
            return RedirectToPage(null, null, "telegram");
        }

        var newToken = (TgToken ?? "").Trim();
        if (newToken.Length > 0)
        {
            // check the token before keeping it, so a typo is noticed now and not at the first real alert
            var (botName, error) = await _telegram.GetMeAsync(newToken, proxy, ct);
            if (botName is null)
            {
                Error = "The bot token was not accepted: " + error + " Nothing was changed.";
                return RedirectToPage(null, null, "telegram");
            }
            s.BotToken = newToken;
            s.BotName = botName;
        }

        s.Enabled = TgEnabled;
        s.ChatId = chatId;
        s.Proxy = proxy;
        await s.SaveAsync(_db, ct);

        await _changes.RecordAsync($"Telegram settings saved: alerts {(s.Enabled ? "on" : "OFF")}, chat {(s.ChatId.Length == 0 ? "(none)" : s.ChatId)}"
            + (newToken.Length > 0 ? $", new bot token ({s.BotName})" : "") + (s.Proxy.Length > 0 ? $", proxy {s.Proxy}" : ""));

        Message = !s.HasToken ? "Saved. Enter the bot token from @BotFather to finish."
            : s.ChatId.Length == 0 ? $"Saved. Bot {s.BotName} is set; now write to it in Telegram and press \"Find chat ID\"."
            : !s.Enabled ? "Saved. Telegram alerts are switched off."
            : "Saved. Telegram alerts are on - press \"Send test message\" to check.";
        return RedirectToPage(null, null, "telegram");
    }

    public async Task<IActionResult> OnPostFindTelegramChatAsync()
    {
        var ct = HttpContext.RequestAborted;
        var s = await TelegramSettings.LoadAsync(_db, ct);
        if (!s.HasToken)
        {
            Error = "Save the bot token first.";
            return RedirectToPage(null, null, "telegram");
        }

        var (chats, error) = await _telegram.FindChatsAsync(s.BotToken, s.Proxy, ct);
        if (error is not null)
        {
            Error = error;
            return RedirectToPage(null, null, "telegram");
        }

        await LoadAsync();
        FoundChats = chats;
        return Page();
    }

    public async Task<IActionResult> OnPostUseTelegramChatAsync(string chatId)
    {
        var ct = HttpContext.RequestAborted;
        var s = await TelegramSettings.LoadAsync(_db, ct);
        chatId = (chatId ?? "").Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(chatId, @"^-?\d{1,20}$"))
        {
            Error = "Invalid chat ID.";
            return RedirectToPage(null, null, "telegram");
        }
        s.ChatId = chatId;
        await s.SaveAsync(_db, ct);
        await _changes.RecordAsync($"Telegram chat set to {chatId}");
        Message = $"Chat {chatId} will receive the alerts." + (s.Enabled ? " Press \"Send test message\" to check." : " Tick \"Send alerts to Telegram\" and save to switch them on.");
        return RedirectToPage(null, null, "telegram");
    }

    public async Task<IActionResult> OnPostTestTelegramAsync()
    {
        var ct = HttpContext.RequestAborted;
        var s = await TelegramSettings.LoadAsync(_db, ct);
        if (!s.HasToken || s.ChatId.Length == 0)
        {
            Error = "Set the bot token and the chat ID first.";
            return RedirectToPage(null, null, "telegram");
        }

        var r = await _telegram.SendTextAsync(s, $"✅ RDP Monitor test message from {Environment.MachineName} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}. Telegram alerts work.", ct);
        if (r.Ok) Message = "Test message sent. Check Telegram." + (s.Enabled ? "" : " (Alerts are still switched off - tick \"Send alerts to Telegram\" and save.)");
        else Error = "Test message was not sent: " + r.Error;
        return RedirectToPage(null, null, "telegram");
    }

    public async Task<IActionResult> OnPostRemoveTelegramTokenAsync()
    {
        var ct = HttpContext.RequestAborted;
        var s = await TelegramSettings.LoadAsync(_db, ct);
        s.BotToken = "";
        s.BotName = "";
        s.Enabled = false;
        await s.SaveAsync(_db, ct);
        await _changes.RecordAsync("Telegram bot token removed; Telegram alerts are OFF");
        Message = "Bot token removed; Telegram alerts are off.";
        return RedirectToPage(null, null, "telegram");
    }

    // ---------------- Telegram rules: which events from which servers ----------------

    public async Task<IActionResult> OnPostAddTelegramRuleAsync()
    {
        var ct = HttpContext.RequestAborted;
        // a value that was sent but could not be read must never become "all events" / "all servers" (finding N5)
        var typeSent = !string.IsNullOrEmpty(Request.Form[nameof(NewRuleEventType)].ToString());
        var agentSent = !string.IsNullOrEmpty(Request.Form[nameof(NewRuleAgentId)].ToString());
        if ((typeSent && NewRuleEventType is null) || (agentSent && NewRuleAgentId is null))
        {
            Error = "Unknown server or event type. Nothing was added.";
            return RedirectToPage(null, null, "telegram-rules");
        }
        if (NewRuleEventType.HasValue && !Enum.IsDefined(NewRuleEventType.Value))
        {
            Error = "Unknown event type.";
            return RedirectToPage(null, null, "telegram-rules");
        }

        string serverName = "all servers";
        if (NewRuleAgentId.HasValue)
        {
            var agent = await _db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == NewRuleAgentId.Value, ct);
            if (agent is null)
            {
                Error = "Server not found.";
                return RedirectToPage(null, null, "telegram-rules");
            }
            serverName = agent.Hostname;
        }

        var what = NewRuleEventType?.ToString() ?? "all events";
        if (await _db.TelegramRules.AnyAsync(r => r.AgentId == NewRuleAgentId && r.EventType == NewRuleEventType, ct))
        {
            Error = $"\"{what} from {serverName}\" is already in the list.";
            return RedirectToPage(null, null, "telegram-rules");
        }

        _db.TelegramRules.Add(new TelegramRule { AgentId = NewRuleAgentId, EventType = NewRuleEventType, Enabled = true });
        await _db.SaveChangesAsync(ct);
        await _changes.RecordAsync($"Telegram rule added: {what} from {serverName}");
        Message = $"Telegram will now receive {what} from {serverName}.";
        return RedirectToPage(null, null, "telegram-rules");
    }

    public async Task<IActionResult> OnPostToggleTelegramRuleAsync(int id)
    {
        var r = await _db.TelegramRules.Include(x => x.Agent).FirstOrDefaultAsync(x => x.Id == id);
        if (r is not null)
        {
            r.Enabled = !r.Enabled;
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"Telegram rule \"{RuleText(r)}\" {(r.Enabled ? "activated" : "deactivated")}");
        }
        return RedirectToPage(null, null, "telegram-rules");
    }

    private static string RuleText(TelegramRule r) =>
        $"{r.EventType?.ToString() ?? "all events"} from {r.Agent?.Hostname ?? "all servers"}";

    public async Task<IActionResult> OnPostDeleteTelegramRuleAsync(int id)
    {
        var r = await _db.TelegramRules.Include(x => x.Agent).FirstOrDefaultAsync(x => x.Id == id);
        if (r is not null)
        {
            _db.TelegramRules.Remove(r);
            await _db.SaveChangesAsync();
            await _changes.RecordAsync($"Telegram rule \"{RuleText(r)}\" removed");
        }
        return RedirectToPage(null, null, "telegram-rules");
    }
}
