namespace SlotBook.Api.Data;

public enum UserRole { Client, Staff, Admin }

public enum BookingStatus { Confirmed, Cancelled, Completed, NoShow }

public enum WaitlistStatus { Waiting, Offered, Booked, Expired, Cancelled }

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Email { get; set; }
    public required string Name { get; set; }
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; } = UserRole.Client;
    public DateTime CreatedAt { get; set; }
}

public class Service
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string Description { get; set; } = "";
    public int DurationMinutes { get; set; }
    public int BufferMinutes { get; set; }
    public int PriceCents { get; set; }
    public bool Active { get; set; } = true;
    public List<StaffMember> Staff { get; set; } = [];
}

public class StaffMember
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public required string DisplayName { get; set; }
    public string Title { get; set; } = "";
    public bool Active { get; set; } = true;
    public List<Service> Services { get; set; } = [];
    public List<WorkingHours> Hours { get; set; } = [];
    public List<TimeOff> TimeOff { get; set; } = [];
}

public class WorkingHours
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StaffId { get; set; }
    public DayOfWeek Day { get; set; }
    public TimeOnly Start { get; set; }
    public TimeOnly End { get; set; }
}

public class TimeOff
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StaffId { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
    public string Reason { get; set; } = "";
}

public class Booking
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServiceId { get; set; }
    public Service Service { get; set; } = null!;
    public Guid StaffId { get; set; }
    public StaffMember Staff { get; set; } = null!;
    public Guid ClientId { get; set; }
    public User Client { get; set; } = null!;
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
    /// <summary>EndsAt plus the service's buffer. The no-overlap constraint uses [StartsAt, BlockedUntil).</summary>
    public DateTime BlockedUntil { get; set; }
    public BookingStatus Status { get; set; } = BookingStatus.Confirmed;
    public string Notes { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
    public DateTime? ReminderSentAt { get; set; }
    public uint Version { get; set; }
}

public class WaitlistEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClientId { get; set; }
    public User Client { get; set; } = null!;
    public Guid ServiceId { get; set; }
    public Service Service { get; set; } = null!;
    /// <summary>Optional: only wait for this staff member.</summary>
    public Guid? StaffId { get; set; }
    /// <summary>The day wanted, in the business's time zone.</summary>
    public DateOnly Date { get; set; }
    public WaitlistStatus Status { get; set; } = WaitlistStatus.Waiting;
    public DateTime CreatedAt { get; set; }
    public Guid? OfferedStaffId { get; set; }
    public DateTime? OfferedStart { get; set; }
    public DateTime? OfferExpiresAt { get; set; }
    public Guid? BookingId { get; set; }
    public uint Version { get; set; }
}

/// <summary>
/// Transactional outbox: emails are written in the same transaction as the change that causes them,
/// then sent by <c>NotificationDispatcher</c> with retries. A crash can never lose or invent an email.
/// </summary>
public class Notification
{
    public long Id { get; set; }
    public Guid? UserId { get; set; }
    public required string ToEmail { get; set; }
    public required string Kind { get; set; }
    public required string Subject { get; set; }
    public required string Body { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? SentAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public bool Failed { get; set; }
}
