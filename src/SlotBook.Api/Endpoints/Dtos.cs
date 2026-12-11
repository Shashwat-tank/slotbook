using System.ComponentModel.DataAnnotations;
using SlotBook.Api.Data;

namespace SlotBook.Api.Endpoints;

public sealed record RegisterRequest(
    [property: Required, EmailAddress, MaxLength(254)] string Email,
    [property: Required, MinLength(8), MaxLength(128)] string Password,
    [property: Required, MaxLength(100)] string Name);

public sealed record LoginRequest([property: Required] string Email, [property: Required] string Password);

public sealed record UserDto(Guid Id, string Email, string Name, string Role, Guid? StaffId);
public sealed record AuthResponse(string Token, DateTime ExpiresAt, UserDto User);

public sealed record ServiceDto(Guid Id, string Name, string Description, int DurationMinutes, int BufferMinutes, int PriceCents, bool Active, IReadOnlyList<Guid> StaffIds);

public sealed record ServiceRequest(
    [property: Required, MaxLength(100)] string Name,
    [property: MaxLength(1000)] string? Description,
    [property: Range(5, 480)] int DurationMinutes,
    [property: Range(0, 120)] int BufferMinutes,
    [property: Range(0, 10_000_000)] int PriceCents,
    bool Active = true);

public sealed record HoursDto(DayOfWeek Day, TimeOnly Start, TimeOnly End);
public sealed record StaffDto(Guid Id, string Name, string Title, bool Active, IReadOnlyList<Guid> ServiceIds, IReadOnlyList<HoursDto> Hours);

public sealed record CreateStaffRequest(
    [property: Required, EmailAddress] string Email,
    [property: Required, MinLength(8)] string Password,
    [property: Required, MaxLength(100)] string Name,
    [property: MaxLength(100)] string? Title,
    IReadOnlyList<Guid>? ServiceIds,
    IReadOnlyList<HoursDto>? Hours);

public sealed record UpdateStaffRequest(
    [property: MaxLength(100)] string? Title,
    bool? Active,
    IReadOnlyList<Guid>? ServiceIds,
    IReadOnlyList<HoursDto>? Hours);

public sealed record SlotDto(DateTime Start, DateTime End, Guid StaffId, string StaffName);
public sealed record AvailabilityResponse(Guid ServiceId, DateOnly Date, string TimeZone, IReadOnlyList<SlotDto> Slots);

public sealed record CreateBookingRequest(Guid ServiceId, Guid? StaffId, DateTime StartsAt, [property: MaxLength(500)] string? Notes);
public sealed record RescheduleRequest(DateTime StartsAt, Guid? StaffId);
public sealed record CancelRequest([property: MaxLength(300)] string? Reason);

public sealed record BookingDto(
    Guid Id, Guid ServiceId, string ServiceName, Guid StaffId, string StaffName, Guid ClientId, string ClientName,
    DateTime StartsAt, DateTime EndsAt, string Status, string Notes, DateTime CreatedAt, string? CancelReason)
{
    public static BookingDto From(Booking b) => new(
        b.Id, b.ServiceId, b.Service.Name, b.StaffId, b.Staff.DisplayName, b.ClientId, b.Client.Name,
        b.StartsAt, b.EndsAt, b.Status.ToString(), b.Notes, b.CreatedAt, b.CancelReason);
}

public sealed record TimeOffRequest(DateTime StartsAt, DateTime EndsAt, [property: MaxLength(200)] string? Reason);
public sealed record TimeOffDto(Guid Id, DateTime StartsAt, DateTime EndsAt, string Reason);

public sealed record JoinWaitlistRequest(Guid ServiceId, DateOnly Date, Guid? StaffId);
public sealed record WaitlistDto(
    Guid Id, Guid ServiceId, string ServiceName, DateOnly Date, Guid? StaffId, string Status,
    DateTime? OfferedStart, Guid? OfferedStaffId, DateTime? OfferExpiresAt, Guid? BookingId, DateTime CreatedAt)
{
    public static WaitlistDto From(WaitlistEntry w) => new(
        w.Id, w.ServiceId, w.Service.Name, w.Date, w.StaffId, w.Status.ToString(),
        w.OfferedStart, w.OfferedStaffId, w.OfferExpiresAt, w.BookingId, w.CreatedAt);
}

public sealed record NotificationDto(long Id, string Kind, string Subject, string Body, DateTime CreatedAt, DateTime? SentAt, int Attempts, bool Failed, string? ToEmail = null);

public sealed record DayStat(DateOnly Date, int Booked, int Cancelled, int Completed, int NoShow);
public sealed record StatsResponse(
    DateOnly From, DateOnly To, int TotalBookings, double NoShowRate, double CancellationRate,
    double Utilization, IReadOnlyList<DayStat> Days, IReadOnlyList<ServiceStat> Services);
public sealed record ServiceStat(Guid ServiceId, string Name, int Bookings, long RevenueCents);
