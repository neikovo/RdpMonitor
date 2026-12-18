using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QRCoder;
using RdpMonitor.Server.Data;
using RdpMonitor.Server.Services;

namespace RdpMonitor.Server.Pages;

/// <summary>Two-step sign-in (authenticator app) and sessions.</summary>
public class SecurityModel : PageModel
{
    private const string Issuer = "RDP Monitor";

    private readonly AppDbContext _db;
    private readonly SessionStamp _stamp;
    private readonly AdminOptions _admin;
    private readonly ILogger<SecurityModel> _logger;
    private readonly ChangeLog _changes;

    public SecurityModel(AppDbContext db, SessionStamp stamp, IOptions<AdminOptions> admin, ILogger<SecurityModel> logger, ChangeLog changes)
    {
        _db = db;
        _stamp = stamp;
        _admin = admin.Value;
        _logger = logger;
        _changes = changes;
    }

    public List<ChangeLogEntry> Changes { get; set; } = new();

    public bool Enabled { get; set; }
    public int RecoveryLeft { get; set; }

    /// <summary>Set while setting up: the QR code (data: URI) and the key for typing it by hand.</summary>
    public string? SetupQr { get; set; }
    public string? SetupKey { get; set; }

    /// <summary>Shown once, right after they are made.</summary>
    public List<string>? NewRecoveryCodes { get; set; }

    [TempData] public string? Message { get; set; }
    public string? Error { get; set; }

    public async Task OnGetAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        Enabled = await TwoStepStore.IsEnabledAsync(_db, HttpContext.RequestAborted);
        Changes = await _db.ChangeLog.AsNoTracking().OrderByDescending(c => c.Id).Take(200).ToListAsync(HttpContext.RequestAborted);
        RecoveryLeft = Enabled ? await TwoStepStore.RecoveryCodesLeftAsync(_db, HttpContext.RequestAborted) : 0;
    }

    public async Task<IActionResult> OnPostBeginAsync()
    {
        await LoadAsync();
        if (Enabled) return RedirectToPage();
        ShowSetup(await TwoStepStore.BeginSetupAsync(_db, HttpContext.RequestAborted));
        return Page();
    }

    public async Task<IActionResult> OnPostConfirmAsync(string? code)
    {
        var ct = HttpContext.RequestAborted;
        var codes = await TwoStepStore.ConfirmSetupAsync(_db, code, ct);
        if (codes is null)
        {
            await LoadAsync();
            var pending = await TwoStepStore.PendingSecretAsync(_db, ct);
            if (pending is null) return RedirectToPage();
            ShowSetup(pending);
            Error = "The code did not match. Check that the phone's time is set automatically and enter the code that is shown now.";
            return Page();
        }

        await RenewOwnSignInAsync();
        await _changes.RecordAsync("Two-step sign-in turned ON (all other sessions ended)");
        await LoadAsync();
        NewRecoveryCodes = codes;
        return Page();
    }

    public async Task<IActionResult> OnPostNewRecoveryAsync(string? code)
    {
        var ct = HttpContext.RequestAborted;
        var (ok, _) = await TwoStepStore.VerifyAsync(_db, code, ct);
        await LoadAsync();
        if (!ok)
        {
            Error = "Wrong code - no new recovery codes were made.";
            return Page();
        }
        NewRecoveryCodes = await TwoStepStore.NewRecoveryCodesAsync(_db, ct);
        await _changes.RecordAsync("New two-step recovery codes made (the old ones stopped working)");
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostDisableAsync(string? password, string? code)
    {
        var ct = HttpContext.RequestAborted;
        var passOk = SecretCompare.Matches(password, _admin.Password);
        var (codeOk, _) = passOk ? await TwoStepStore.VerifyAsync(_db, code, ct) : (false, false);
        if (!passOk || !codeOk)
        {
            _logger.LogWarning("SECURITY: attempt to turn two-step sign-in OFF from {Ip} refused (wrong password or code)", HttpContext.Connection.RemoteIpAddress);
            await LoadAsync();
            Error = "Wrong password or code - two-step sign-in stays ON.";
            return Page();
        }

        await TwoStepStore.DisableAsync(_db, ct);
        await RenewOwnSignInAsync();
        await _changes.RecordAsync("Two-step sign-in turned OFF (all other sessions ended)");
        Message = "Two-step sign-in is off. All other sessions were ended.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSignOutEverywhereAsync()
    {
        await TwoStepStore.RotateSessionStampAsync(_db, HttpContext.RequestAborted);
        await RenewOwnSignInAsync();
        await _changes.RecordAsync("\"Sign out all other browsers\" used", notify: false);
        Message = "All other sessions (other browsers and computers) were ended. You stay signed in here.";
        return RedirectToPage();
    }

    /// <summary>The session stamp changed: give this browser a new cookie so only the others are signed out.</summary>
    private async Task RenewOwnSignInAsync()
    {
        _stamp.Forget();
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, await _stamp.PrincipalAsync(HttpContext.RequestAborted),
            new AuthenticationProperties { IsPersistent = false });
    }

    private void ShowSetup(string secret)
    {
        var uri = Totp.OtpAuthUri(secret, $"{_admin.Username}@{Environment.MachineName}", Issuer);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data).GetGraphic(5);
        SetupQr = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
        SetupKey = Totp.Grouped(secret);
    }
}
