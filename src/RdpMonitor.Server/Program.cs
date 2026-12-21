using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using RdpMonitor.Server;
using RdpMonitor.Server.Data;
using RdpMonitor.Server.Endpoints;
using RdpMonitor.Server.Services;
using RdpMonitor.Shared;

var builder = WebApplication.CreateBuilder(args);

// HTTPS: only TLS 1.2 and 1.3 (1.0/1.1 are broken and switched off; finding 9 of the 1.3.1 audit).
// If the admin hasn't pointed Kestrel at a real certificate, fall back to a self-signed one
// generated on first run, so HTTPS works without any manual setup.
var useSelfSigned = string.IsNullOrEmpty(builder.Configuration["Kestrel:Endpoints:Https:Certificate:Path"]);
builder.WebHost.ConfigureKestrel(options =>
{
    options.ConfigureHttpsDefaults(https =>
    {
        https.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
        if (useSelfSigned) https.ServerCertificate = CertificateHelper.EnsureSelfSignedCertificate();
    });
});

// Requests are small JSON/forms; refuse anything big before it is read into memory.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 2 * 1024 * 1024);

builder.Services.Configure<AgentEnrollmentOptions>(builder.Configuration.GetSection(AgentEnrollmentOptions.SectionName));
builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection(AdminOptions.SectionName));
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection(SmtpOptions.SectionName));
builder.Services.Configure<AlertOptions>(builder.Configuration.GetSection(AlertOptions.SectionName));

// Slow down password / token guessing. Limits are per client address.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var isPost = HttpMethods.IsPost(ctx.Request.Method);
        var handler = ctx.Request.Query["handler"].ToString();

        // Decide by WHAT the request reaches (the matched page or API route), not by the raw address text:
        // "/Login/", "/LOGIN" or "/api/agents/register/" reach the same code and must share the same limit
        // (finding 1 of the 1.3.1 audit). The limiter runs after routing, so the endpoint is known here.
        var endpoint = ctx.GetEndpoint();
        var target = endpoint?.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.RazorPages.PageActionDescriptor>()?.ViewEnginePath
                     ?? (endpoint as RouteEndpoint)?.RoutePattern.RawText
                     ?? ctx.Request.Path.Value ?? "";
        target = "/" + target.Trim('/');

        static FixedWindowRateLimiterOptions PerMinute(int permits) =>
            new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };

        if (isPost && target.Equals("/Login", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetFixedWindowLimiter("login:" + ip, _ => PerMinute(10));

        if (isPost && target.Equals("/LoginCode", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetFixedWindowLimiter("logincode:" + ip, _ => PerMinute(10));

        if (isPost && target.Equals("/api/agents/register", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetFixedWindowLimiter("enroll:" + ip, _ => PerMinute(30));

        if (isPost && handler.Equals("ClearEvents", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetFixedWindowLimiter("clear:" + ip, _ => PerMinute(10));

        // generous ceiling for everything else (many agents may share one NAT address)
        return RateLimitPartition.GetFixedWindowLimiter("all:" + ip, _ => PerMinute(6000));
    });
});

// C:\ProgramData\RdpMonitor is locked to SYSTEM and Administrators (owned by Administrators), so ordinary users can
// neither read it nor create files there before the server does (audit finding 4).
var dataDir = FileProtection.PrepareDataFolder();
var startupWarnings = new List<string>();

// The database lives in its own folder that only SYSTEM, Administrators and the service account may open.
// Files SQLite creates inside (-wal, -shm) inherit that restriction.
var dbDir = Path.Combine(dataDir, "server-data");
Directory.CreateDirectory(dbDir);
var dbPath = Path.Combine(dbDir, "rdpmonitor.db");
// a database (or folder) created in advance by another user is not used: it could hold that user's settings
foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
{
    if (File.Exists(path) && !FileProtection.HasTrustedOwner(path, out var owner))
    {
        var aside = $"{path}.untrusted-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Move(path, aside);
        startupWarnings.Add($"SECURITY: {path} was created by {owner}, not by SYSTEM or an administrator. It was NOT used (renamed to {aside}); a new database was started.");
    }
}
FileProtection.RestrictDirectory(dbDir);

// Upgrade from versions that kept the database directly in ProgramData\RdpMonitor.
var legacyDb = Path.Combine(dataDir, "rdpmonitor.db");
if (File.Exists(legacyDb) && !File.Exists(dbPath))
{
    foreach (var suffix in new[] { "", "-wal", "-shm" })
    {
        var from = legacyDb + suffix;
        if (File.Exists(from)) File.Move(from, dbPath + suffix);
    }
}

builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlite($"Data Source={dbPath}"));

builder.Services.AddHostedService<RetentionService>();
builder.Services.AddScoped<AlertService>();
builder.Services.AddSingleton<EmailService>();
builder.Services.AddSingleton<TelegramService>();
builder.Services.AddSingleton<SessionStamp>();
builder.Services.AddSingleton<DeliveryStatus>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ChangeLog>();
builder.Services.AddSingleton<PendingSignIn>();
builder.Services.AddSingleton<NotificationQueue>();
builder.Services.AddHostedService<NotificationDispatcher>();
builder.Services.AddHostedService<AgentPresence>();

// the anti-forgery cookie is sent over https only, like the sign-in cookie (audit finding 14)
builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Login");
    options.Conventions.AllowAnonymousToPage("/LoginCode");
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Login";
        options.AccessDeniedPath = "/Login";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        // every request: the cookie must still match the current session stamp (sign-out, two-step change,
        // "sign out everywhere" or a new password end it) and be younger than SessionStamp.MaxAge
        options.Events.OnValidatePrincipal = ctx => ctx.HttpContext.RequestServices.GetRequiredService<SessionStamp>().ValidateAsync(ctx);
    });
builder.Services.AddAuthorization();

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "RdpMonitorServer";
});

var app = builder.Build();
CertificateHelper.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Certificate");
foreach (var w in startupWarnings) app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup").LogError("{Warning}", w);

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();

    // Agents updated in place (1.8.0 and newer) report their version only in "Agent X started": correct the
    // version shown for agents whose last start says something else than what was stored at registration.
    var starts = db.Events.AsNoTracking().Where(e => e.EventType == RdpMonitor.Shared.RdpEventType.AgentStarted)
        .GroupBy(e => e.AgentId).Select(g => g.OrderByDescending(e => e.Id).Select(e => new { e.AgentId, e.Details }).First()).ToList();
    foreach (var s in starts)
    {
        var version = RdpMonitor.Server.Endpoints.AgentEndpoints.AgentVersionFromStart(s.Details);
        var agent = version is null ? null : db.Agents.Find(s.AgentId);
        if (agent is not null && agent.AgentVersion != version) agent.AgentVersion = version!;
    }
    db.SaveChanges();
}

// Emergency: the admin lost the phone AND the recovery codes. Run once on the server, as administrator:
//   C:\RdpMonitor.Server\RdpMonitorServer.exe --reset-two-step
// It turns two-step sign-in off and ends all sessions; sign in with the password and set it up again.
if (args.Any(a => a.Equals("--reset-two-step", StringComparison.OrdinalIgnoreCase)))
{
    using var scope = app.Services.CreateScope();
    var resetDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await TwoStepStore.DisableAsync(resetDb, CancellationToken.None);
    await ChangeLog.AddAsync(resetDb, null, "Two-step sign-in turned OFF with the --reset-two-step command on the server");
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup")
        .LogWarning("SECURITY: two-step sign-in was turned off with --reset-two-step; all dashboard sessions were ended.");
    Console.WriteLine("Two-step sign-in is now OFF and all sessions were ended (a running service notices within 15 seconds).");
    Console.WriteLine("Sign in to the dashboard with the password and set it up again under Security.");
    return;
}

// The database holds every recorded event: keep it away from ordinary local users.
foreach (var file in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
    FileProtection.Restrict(file);

// Loud warnings (also in the Windows event log) when a shipped placeholder secret was never replaced.
{
    var startupLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    var admin = app.Configuration.GetSection(AdminOptions.SectionName).Get<AdminOptions>() ?? new AdminOptions();
    var enrollment = app.Configuration.GetSection(AgentEnrollmentOptions.SectionName).Get<AgentEnrollmentOptions>() ?? new AgentEnrollmentOptions();
    if (SecretPolicy.IsPlaceholder(admin.Password) || SecretPolicy.IsPlaceholder(admin.Username))
        startupLog.LogWarning("SECURITY: Admin:Username/Admin:Password still have the default value - dashboard sign-in is DISABLED until you set your own in appsettings.json.");
    if (SecretPolicy.IsPlaceholder(enrollment.EnrollmentToken))
        startupLog.LogWarning("SECURITY: Agent:EnrollmentToken still has the default value - NEW agents cannot register until you set your own in appsettings.json.");
    else if (enrollment.EnrollmentToken.Length < 16)
        startupLog.LogWarning("SECURITY: Agent:EnrollmentToken is short ({Length} characters). Use at least 16 random characters.", enrollment.EnrollmentToken.Length);
    if (!SecretPolicy.IsPlaceholder(admin.Password) && admin.Password.Length < 12)
        startupLog.LogWarning("SECURITY: Admin:Password is short ({Length} characters). Use at least 12.", admin.Password.Length);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// Defensive browser headers: no framing (clickjacking), no MIME sniffing, no external resources, no referrer leaks.
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Cross-Origin-Opener-Policy"] = "same-origin";
    h["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
    // dashboard pages contain event data: do not let browsers or proxies cache them
    if (!ctx.Request.Path.StartsWithSegments("/lib") && !ctx.Request.Path.StartsWithSegments("/css") && !ctx.Request.Path.StartsWithSegments("/js"))
        h["Cache-Control"] = "no-store";
    await next();
});

app.UseStaticFiles();

app.UseRouting();
// after routing: the limiter needs to know which page / API route the request reaches
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapAgentEndpoints();

app.Run();
