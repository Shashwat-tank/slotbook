using Microsoft.EntityFrameworkCore;
using SlotBook.Api.Auth;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;
using SlotBook.Api.Notifications;
using SlotBook.Core;

namespace SlotBook.Api.Bookings;

public sealed class BookingService(
    AppDbContext db, ScheduleService schedules, Outbox outbox, WaitlistSignal waitlist, ILogger<BookingService> log)
{
    /// <summary>
    /// Books <paramref name="startsAt"/> for a client. With no staff given, the least busy staff member
    /// who is free at that time gets it. Two requests racing for the same slot are settled by the
    /// database's exclusion constraint: exactly one insert succeeds.
    /// </summary>
    public async Task<Booking> CreateAsync(
        Guid clientId, Guid serviceId, Guid? staffId, DateTime startsAt, string? notes, CancellationToken ct)
    {
        startsAt = DateTime.SpecifyKind(startsAt.ToUniversalTime(), DateTimeKind.Utc);
        var service = await db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.Active, ct)
                      ?? throw ApiException.NotFound("Service");
        var client = await db.Users.FindAsync([clientId], ct) ?? throw ApiException.NotFound("User");

        var date = schedules.LocalDate(startsAt);
        var candidates = await schedules.LoadSchedulesAsync(serviceId, date, staffId, clientId, null, ct);
        if (staffId is not null && candidates.Count == 0)
            throw ApiException.BadRequest("That staff member doesn't offer this service.");

        var spec = new ServiceSpec(service.DurationMinutes, service.BufferMinutes);
        // Spread work: try whoever has the fewest bookings that day first.
        var ordered = candidates.OrderBy(c => c.Busy.Count).ThenBy(c => c.StaffId);

        foreach (var candidate in ordered)
        {
            var slot = SlotFinder.FindExact(startsAt, candidate.StaffId, spec, candidate, schedules.Rules, schedules.Now);
            if (slot is null) continue;

            var staff = await db.Staff.FirstAsync(s => s.Id == candidate.StaffId, ct);
            var booking = new Booking
            {
                ServiceId = service.Id,
                StaffId = staff.Id,
                ClientId = clientId,
                StartsAt = slot.Start,
                EndsAt = slot.End,
                BlockedUntil = slot.BlockedUntil,
                Notes = notes?.Trim() ?? "",
                CreatedAt = schedules.Now,
            };
            db.Bookings.Add(booking);
            outbox.BookingConfirmed(client, booking, service, staff);

            try
            {
                await db.SaveChangesAsync(ct);
                log.LogInformation("Booked {BookingId} for {StaffId} at {Start}", booking.Id, staff.Id, slot.Start);
                return booking;
            }
            catch (DbUpdateException ex) when (ex.IsExclusionViolation(AppDbContext.NoOverlapConstraint))
            {
                // Someone else got this staff member's slot between our read and our write.
                log.LogInformation("Lost race for {StaffId} at {Start}", staff.Id, slot.Start);
                db.ChangeTracker.Clear();
                client = (await db.Users.FindAsync([clientId], ct))!;
                service = (await db.Services.FindAsync([serviceId], ct))!;
            }
        }

        throw ApiException.Conflict("That time is no longer available.", "Pick another slot from the latest availability.");
    }

    public async Task<Booking> CancelAsync(CurrentUser user, Guid bookingId, string? reason, CancellationToken ct)
    {
        var b = await LoadForChangeAsync(user, bookingId, ct);
        if (b.Status != BookingStatus.Confirmed)
            throw ApiException.Conflict($"This booking is already {b.Status.ToString().ToLowerInvariant()}.");
        if (user.Role == UserRole.Client && !SlotFinder.CanClientChange(b.StartsAt, schedules.Rules, schedules.Now))
            throw ApiException.Conflict("Too late to cancel online.",
                $"Bookings can be cancelled up to {schedules.Rules.CancellationCutoffHours} hours before they start.");

        b.Status = BookingStatus.Cancelled;
        b.CancelledAt = schedules.Now;
        b.CancelReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        outbox.BookingCancelled(b.Client, b, b.Service, b.CancelReason);
        await SaveAsync(ct);
        waitlist.Notify(); // a slot just opened up
        return b;
    }

    public async Task<Booking> RescheduleAsync(CurrentUser user, Guid bookingId, DateTime startsAt, Guid? staffId, CancellationToken ct)
    {
        startsAt = DateTime.SpecifyKind(startsAt.ToUniversalTime(), DateTimeKind.Utc);
        var b = await LoadForChangeAsync(user, bookingId, ct);
        if (b.Status != BookingStatus.Confirmed)
            throw ApiException.Conflict("Only confirmed bookings can be moved.");
        if (user.Role == UserRole.Client && !SlotFinder.CanClientChange(b.StartsAt, schedules.Rules, schedules.Now))
            throw ApiException.Conflict("Too late to reschedule online.");

        var targetStaff = staffId ?? b.StaffId;
        var date = schedules.LocalDate(startsAt);
        var candidate = (await schedules.LoadSchedulesAsync(b.ServiceId, date, targetStaff, b.ClientId, b.Id, ct)).SingleOrDefault()
                        ?? throw ApiException.BadRequest("That staff member doesn't offer this service.");
        var slot = SlotFinder.FindExact(startsAt, targetStaff,
                       new ServiceSpec(b.Service.DurationMinutes, b.Service.BufferMinutes), candidate, schedules.Rules, schedules.Now)
                   ?? throw ApiException.Conflict("That time is no longer available.");

        b.StaffId = targetStaff;
        b.StartsAt = slot.Start;
        b.EndsAt = slot.End;
        b.BlockedUntil = slot.BlockedUntil;
        b.ReminderSentAt = null;
        var staff = await db.Staff.FirstAsync(s => s.Id == targetStaff, ct);
        outbox.BookingRescheduled(b.Client, b, b.Service, staff);
        await SaveAsync(ct);
        waitlist.Notify(); // the old time is free again
        return b;
    }

    public async Task<Booking> MarkAsync(CurrentUser user, Guid bookingId, BookingStatus outcome, CancellationToken ct)
    {
        if (!user.IsStaffOrAdmin) throw ApiException.Forbidden("Only staff can record attendance.");
        var b = await LoadForChangeAsync(user, bookingId, ct);
        if (b.Status != BookingStatus.Confirmed)
            throw ApiException.Conflict($"This booking is already {b.Status.ToString().ToLowerInvariant()}.");
        if (b.StartsAt > schedules.Now)
            throw ApiException.Conflict("Attendance can only be recorded once the booking has started.");
        b.Status = outcome;
        await SaveAsync(ct);
        return b;
    }

    private async Task<Booking> LoadForChangeAsync(CurrentUser user, Guid id, CancellationToken ct)
    {
        var b = await db.Bookings.Include(x => x.Service).Include(x => x.Client).Include(x => x.Staff)
                    .FirstOrDefaultAsync(x => x.Id == id, ct)
                ?? throw ApiException.NotFound("Booking");

        var allowed = user.Role switch
        {
            UserRole.Admin => true,
            UserRole.Staff => b.Staff.UserId == user.Id,
            _ => b.ClientId == user.Id,
        };
        // Don't reveal that someone else's booking exists.
        if (!allowed) throw ApiException.NotFound("Booking");
        return b;
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw ApiException.Conflict("This booking was changed by someone else. Reload and try again.");
        }
        catch (DbUpdateException ex) when (ex.IsExclusionViolation(AppDbContext.NoOverlapConstraint))
        {
            throw ApiException.Conflict("That time is no longer available.");
        }
    }
}
