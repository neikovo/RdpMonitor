using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using RdpMonitor.Server.Data;
using RdpMonitor.Server.Services;

namespace RdpMonitor.Server.Pages;

[AllowAnonymous]
public class LoginModel : PageModel
{
    private readonly AdminOptions _admin;
    private readonly ILogger<LoginModel> _logger;
    private readonly AppDbContext _db;
    private readonly SessionStamp _stamp;
    private readonly PendingSignIn _pending;

    public LoginModel(IOptions<AdminOptions> admin, ILogger<LoginModel> logger, AppDbContext db, SessionStamp stamp, PendingSignIn pending)
    {
        _admin = admin.Value;
        _logger = logger;
        _db = db;
        _stamp = stamp;
        _pending = pending;
    }

    [BindProperty]
    public string Username { get; set; } = "";

    [BindProperty]
    public string Password { get; set; } = "";

    public string? ReturnUrl { get; set; }

    /// <summary>True while Admin:Password or Admin:Username still has the placeholder from appsettings.json (public on GitHub).</summary>
    public bool DefaultCredentials => SecretPolicy.IsPlaceholder(_admin.Password) || SecretPolicy.IsPlaceholder(_admin.Username);

    public void OnGet(string? returnUrl = null)
    {
        ReturnUrl = returnUrl;
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl = null)
    {
        var ip = HttpContext.Connection.RemoteIpAddress;

        // Fail closed: the default password is public, so it must never open the dashboard.
        if (DefaultCredentials)
        {
            _logger.LogError("Dashboard login refused: Admin:Username/Admin:Password in appsettings.json still has the default value. Set your own and restart the service.");
            ModelState.AddModelError("", "Sign-in is disabled until the administrator sets a real Admin:Password in appsettings.json.");
            return Page();
        }

        // Both comparisons always run, in constant time, so neither the user name nor the password can be guessed from timing.
        var userOk = SecretCompare.Matches(Username, _admin.Username);
        var passOk = SecretCompare.Matches(Password, _admin.Password);
        if (userOk && passOk)
        {
            if (await TwoStepStore.IsEnabledAsync(_db, HttpContext.RequestAborted))
            {
                // password is right; the code from the phone is asked on the next page
                _pending.Start(HttpContext);
                _logger.LogInformation("Dashboard password accepted from {Ip}; waiting for the two-step code", ip);
                return RedirectToPage("/LoginCode", new { returnUrl });
            }

            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, await _stamp.PrincipalAsync(HttpContext.RequestAborted),
                new AuthenticationProperties { IsPersistent = false });

            _logger.LogInformation("Dashboard sign-in succeeded from {Ip} (two-step sign-in is off)", ip);

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                return LocalRedirect(returnUrl);
            return RedirectToPage("/Index");
        }

        _logger.LogWarning("Dashboard sign-in FAILED for user '{User}' from {Ip}", InputSanitizer.Line(Username, 64), ip);
        ModelState.AddModelError("", "Invalid credentials");
        return Page();
    }
}
