using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SlotBook.Api.Data;
using SlotBook.Core;

namespace SlotBook.Api.Bookings;

/// <summary>Loads staff schedules from the database and runs the pure <see cref="SlotFinder"/> over them.</summary>
public sealed class ScheduleService(AppDbContext db, IOptions<BookingOptions> options, TimeProvider clock)
{
    public BookingRules Rules => options.Value.ToRules();
    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Today's date in the business's time zone.</summary>
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Now, Rules.TimeZone));

    public DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, Rules.TimeZone));

    /// <summary>
    /// Open slots for a service on a local date. Slots held for a waitlist offer count as busy,
    /// except for <paramref name="viewerId"/> if the offer is theirs.
    /// </summary>
    public async Task<IReadOnlyList<Slot>> GetSlotsAsync(
        Service service, DateOnly date, Guid? staffId, Guid? viewerId, CancellationToken ct, Guid? ignoreBookingId = null)
    {
        var schedules = await LoadSchedulesAsync(service.Id, date, staffId, viewerId, ignoreBookingId, ct);
        return SlotFinder.FindSlots(date, new ServiceSpec(service.DurationMinutes, service.BufferMinutes), schedules, Rules, Now);
    }

    public async Task<List<StaffSchedule>> LoadSchedulesAsync(
        Guid serviceId, DateOnly date, Guid? staffId, Guid? viewerId, Guid? ignoreBookingId, CancellationToken ct)
    {
        var zone = Rules.TimeZone;
        // Pad by a day either side so windows that cross UTC midnight are covered.
        var from = SlotFinder.ToUtc(date.AddDays(-1), TimeOnly.MinValue, zone);
        var to = SlotFinder.ToUtc(date.AddDays(2), TimeOnly.MinValue, zone);

        var staff = await db.Staff.AsNoTracking()
            .Where(s => s.Active && s.Services.Any(x => x.Id == serviceId))
            .Where(s => staffId == null || s.Id == staffId)
            .Select(s => new { s.Id, s.Hours, TimeOff = s.TimeOff.Where(t => t.StartsAt < to && t.EndsAt > from).ToList() })
            .ToListAsync(ct);
        var ids = staff.Select(s => s.Id).ToList();

        var busy = await db.Bookings.AsNoTracking()
            .Where(b => ids.Contains(b.StaffId) && b.Status == BookingStatus.Confirmed
                        && b.StartsAt < to && b.BlockedUntil > from && b.Id != ignoreBookingId)
            .Select(b => new { b.StaffId, b.StartsAt, b.BlockedUntil })
            .ToListAsync(ct);

        var now = Now;
        var holds = await db.Waitlist.AsNoTracking()
            .Where(w => w.Status == WaitlistStatus.Offered && w.OfferExpiresAt > now && w.ClientId != viewerId
                        && w.OfferedStaffId != null && ids.Contains(w.OfferedStaffId.Value)
                        && w.OfferedStart < to && w.OfferedStart > from.AddDays(-1))
            .Select(w => new { StaffId = w.OfferedStaffId!.Value, Start = w.OfferedStart!.Value, w.Service.DurationMinutes, w.Service.BufferMinutes })
            .ToListAsync(ct);

        return staff.Select(s => new StaffSchedule(
            s.Id,
            s.Hours.Select(h => new WorkingWindow(h.Day, h.Start, h.End)).ToList(),
            s.TimeOff.Select(t => new TimeRange(t.StartsAt, t.EndsAt)).ToList(),
            busy.Where(b => b.StaffId == s.Id).Select(b => new TimeRange(b.StartsAt, b.BlockedUntil))
                .Concat(holds.Where(h => h.StaffId == s.Id)
                    .Select(h => new TimeRange(h.Start, h.Start.AddMinutes(h.DurationMinutes + h.BufferMinutes))))
                .ToList()))
            .ToList();
    }
}
