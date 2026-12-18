using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RdpMonitor.Server.Data;
using RdpMonitor.Server.Services;

namespace RdpMonitor.Server.Pages;

/// <summary>
/// Sign-out is a POST (with the anti-forgery token), so another web site cannot sign you out. It also ends every other
/// sign-in of the admin account: a copied cookie stops working too.
/// </summary>
public class LogoutModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly SessionStamp _stamp;

    public LogoutModel(AppDbContext db, SessionStamp stamp)
    {
        _db = db;
        _stamp = stamp;
    }

    public IActionResult OnGet() => RedirectToPage("/Index");

    public async Task<IActionResult> OnPostAsync()
    {
        await TwoStepStore.RotateSessionStampAsync(_db, HttpContext.RequestAborted);
        _stamp.Forget();
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/Login");
    }
}
