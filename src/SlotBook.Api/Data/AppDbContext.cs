using Microsoft.EntityFrameworkCore;

namespace SlotBook.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Service> Services => Set<Service>();
    public DbSet<StaffMember> Staff => Set<StaffMember>();
    public DbSet<WorkingHours> WorkingHours => Set<WorkingHours>();
    public DbSet<TimeOff> TimeOff => Set<TimeOff>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<WaitlistEntry> Waitlist => Set<WaitlistEntry>();
    public DbSet<Notification> Notifications => Set<Notification>();

    /// <summary>Name of the Postgres exclusion constraint that makes double-booking impossible.</summary>
    public const string NoOverlapConstraint = "bookings_no_overlap";

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("btree_gist");

        b.Entity<User>(e =>
        {
            e.HasIndex(u => u.Email).IsUnique();
            e.Property(u => u.Email).HasMaxLength(254);
            e.Property(u => u.Name).HasMaxLength(100);
            e.Property(u => u.Role).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<Service>(e =>
        {
            e.Property(s => s.Name).HasMaxLength(100);
            e.Property(s => s.Description).HasMaxLength(1000);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_services_duration", "duration_minutes BETWEEN 5 AND 480");
                t.HasCheckConstraint("ck_services_buffer", "buffer_minutes BETWEEN 0 AND 120");
            });
        });

        b.Entity<StaffMember>(e =>
        {
            e.ToTable("staff");
            e.HasIndex(s => s.UserId).IsUnique();
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId);
            e.HasMany(s => s.Services).WithMany(s => s.Staff).UsingEntity(j => j.ToTable("staff_services"));
            e.HasMany(s => s.Hours).WithOne().HasForeignKey(h => h.StaffId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(s => s.TimeOff).WithOne().HasForeignKey(t => t.StaffId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<WorkingHours>(e =>
            e.ToTable(t => t.HasCheckConstraint("ck_working_hours_order", "\"end\" > start")));

        b.Entity<TimeOff>(e =>
        {
            e.HasIndex(t => new { t.StaffId, t.StartsAt });
            e.ToTable(t => t.HasCheckConstraint("ck_time_off_order", "ends_at > starts_at"));
        });

        b.Entity<Booking>(e =>
        {
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Notes).HasMaxLength(500);
            e.Property(x => x.Version).IsRowVersion(); // maps to Postgres xmin
            e.HasIndex(x => new { x.StaffId, x.StartsAt });
            e.HasIndex(x => new { x.ClientId, x.StartsAt });
            e.HasIndex(x => x.StartsAt).HasFilter("status = 'Confirmed' AND reminder_sent_at IS NULL")
                .HasDatabaseName("ix_bookings_reminder_due");
            e.ToTable(t => t.HasCheckConstraint("ck_bookings_order", "ends_at > starts_at AND blocked_until >= ends_at"));
            // The exclusion constraint itself is added in the migration (EF can't model EXCLUDE).
        });

        b.Entity<WaitlistEntry>(e =>
        {
            e.ToTable("waitlist");
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Version).IsRowVersion();
            e.HasIndex(x => new { x.ServiceId, x.Date, x.Status, x.CreatedAt });
            e.HasIndex(x => new { x.ClientId, x.ServiceId, x.Date })
                .IsUnique().HasFilter("status IN ('Waiting', 'Offered')")
                .HasDatabaseName("ux_waitlist_one_active_per_day");
        });

        b.Entity<Notification>(e =>
        {
            e.Property(n => n.Kind).HasMaxLength(32);
            e.Property(n => n.Subject).HasMaxLength(200);
            e.HasIndex(n => n.NextAttemptAt).HasFilter("sent_at IS NULL AND NOT failed")
                .HasDatabaseName("ix_notifications_pending");
            e.HasIndex(n => new { n.UserId, n.CreatedAt });
        });
    }
}
