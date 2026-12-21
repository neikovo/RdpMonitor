using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using RdpMonitor.Shared;

namespace RdpMonitor.Server.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<AgentEntity> Agents => Set<AgentEntity>();
    public DbSet<EventEntity> Events => Set<EventEntity>();
    public DbSet<EventTypeSetting> EventTypeSettings => Set<EventTypeSetting>();
    public DbSet<Recipient> Recipients => Set<Recipient>();
    public DbSet<IgnoredSource> IgnoredSources => Set<IgnoredSource>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<TelegramRule> TelegramRules => Set<TelegramRule>();
    public DbSet<ChangeLogEntry> ChangeLog => Set<ChangeLogEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // SQLite has no native DateTimeOffset ordering/comparison support (EF Core throws on
        // ORDER BY / >,>=,<,<= over such columns), so store these as UTC ticks instead.
        var dateTimeOffsetConverter = new ValueConverter<DateTimeOffset, long>(
            v => v.UtcTicks,
            v => new DateTimeOffset(v, TimeSpan.Zero));

        modelBuilder.Entity<AgentEntity>(e =>
        {
            e.HasIndex(a => a.ApiKeyHash);
            e.HasMany(a => a.Events).WithOne(ev => ev.Agent).HasForeignKey(ev => ev.AgentId);
            e.Property(a => a.RegisteredAt).HasConversion(dateTimeOffsetConverter);
            e.Property(a => a.LastSeenAt).HasConversion(dateTimeOffsetConverter);
        });

        modelBuilder.Entity<EventEntity>(e =>
        {
            e.HasIndex(ev => ev.Timestamp);
            e.HasIndex(ev => ev.AgentId);
            e.Property(ev => ev.Timestamp).HasConversion(dateTimeOffsetConverter);
            e.Property(ev => ev.ReceivedAt).HasConversion(dateTimeOffsetConverter);
        });

        modelBuilder.Entity<ChangeLogEntry>(e =>
        {
            e.Property(c => c.At).HasConversion(dateTimeOffsetConverter);
            e.HasIndex(c => c.At);
        });

        // rules for a server are removed together with the server (agent)
        modelBuilder.Entity<TelegramRule>().HasOne(r => r.Agent).WithMany().HasForeignKey(r => r.AgentId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AppSetting>().HasKey(s => s.Key);
        // Events are kept for 7 days by default; 0 in the dashboard means "keep forever".
        modelBuilder.Entity<AppSetting>().HasData(new AppSetting { Key = "EventRetentionDays", Value = "7" });

        modelBuilder.Entity<EventTypeSetting>().HasKey(s => s.EventType);

        // Sensible defaults so the admin doesn't have to configure anything before alerts start working.
        modelBuilder.Entity<EventTypeSetting>().HasData(
            new EventTypeSetting { EventType = RdpEventType.RdpLogonSuccess, Severity = AlertSeverity.Info, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.RdpLogonFailed, Severity = AlertSeverity.High, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.RdpLogoff, Severity = AlertSeverity.Info, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.RdpDisconnect, Severity = AlertSeverity.Low, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.RdpReconnect, Severity = AlertSeverity.Low, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.SessionLocked, Severity = AlertSeverity.Info, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.SessionUnlocked, Severity = AlertSeverity.Info, EmailEnabled = false },
            // 1.8.0: tampering with the monitoring (audit finding 8)
            new EventTypeSetting { EventType = RdpEventType.SecurityLogCleared, Severity = AlertSeverity.Critical, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.AuditPolicyChanged, Severity = AlertSeverity.High, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.AgentStarted, Severity = AlertSeverity.Low, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.AgentStopped, Severity = AlertSeverity.Medium, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.EventsDropped, Severity = AlertSeverity.High, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.AgentOffline, Severity = AlertSeverity.High, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.AgentBackOnline, Severity = AlertSeverity.Medium, EmailEnabled = true },
            new EventTypeSetting { EventType = RdpEventType.ProcessStarted, Severity = AlertSeverity.Medium, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.ProcessStopped, Severity = AlertSeverity.Info, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.FileCreated, Severity = AlertSeverity.Medium, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.FileModified, Severity = AlertSeverity.Medium, EmailEnabled = false },
            new EventTypeSetting { EventType = RdpEventType.FileDeleted, Severity = AlertSeverity.High, EmailEnabled = false }
        );
    }
}
