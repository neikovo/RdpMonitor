using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RdpMonitor.Server.Data;
using RdpMonitor.Server.Services;

namespace RdpMonitor.Server.Pages;

/// <summary>Second step of the sign-in: the 6-digit code from the authenticator app, or a recovery code.</summary>
[AllowAnonymous]
public class LoginCodeModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly SessionStamp _stamp;
    private readonly PendingSignIn _pending;
    private readonly ILogger<LoginCodeModel> _logger;

    public LoginCodeModel(AppDbContext db, SessionStamp stamp, PendingSignIn pending, ILogger<LoginCodeModel> logger)
    {
        _db = db;
        _stamp = stamp;
        _pending = pending;
        _logger = logger;
    }

    [BindProperty] public string? Code { get; set; }
    public string? ReturnUrl { get; set; }
    public string? Error { get; set; }

    public IActionResult OnGet(string? returnUrl = null)
    {
        if (_pending.Current(HttpContext) is null) return RedirectToPage("/Login", new { returnUrl });
        ReturnUrl = returnUrl;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl = null)
    {
        ReturnUrl = returnUrl;
        var ip = HttpContext.Connection.RemoteIpAddress;
        var id = _pending.Current(HttpContext);
        if (id is null) return RedirectToPage("/Login", new { returnUrl });

        var (ok, usedRecovery) = await TwoStepStore.VerifyAsync(_db, Code, HttpContext.RequestAborted);
        if (!ok)
        {
            var left = _pending.Fail(id);
            _logger.LogWarning("Dashboard two-step code WRONG from {Ip} ({Left} attempt(s) left)", ip, left);
            if (left == 0)
            {
                _pending.End(HttpContext, id);
                return RedirectToPage("/Login", new { returnUrl });
            }
            Error = $"Wrong code. {left} attempt(s) left, then the password is asked again.";
            return Page();
        }

        _pending.End(HttpContext, id);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, await _stamp.PrincipalAsync(HttpContext.RequestAborted),
            new AuthenticationProperties { IsPersistent = false });

        if (usedRecovery)
        {
            var left = await TwoStepStore.RecoveryCodesLeftAsync(_db, HttpContext.RequestAborted);
            _logger.LogWarning("Dashboard sign-in from {Ip} with a RECOVERY code ({Left} left)", ip, left);
            TempData["Message"] = $"You signed in with a recovery code; {left} left. If the phone is lost, set up two-step sign-in again under Security.";
        }
        else
        {
            _logger.LogInformation("Dashboard sign-in succeeded from {Ip} (two-step)", ip);
        }

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return LocalRedirect(returnUrl);
        return RedirectToPage("/Index");
    }
}
