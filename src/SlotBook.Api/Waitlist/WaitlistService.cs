using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;
using SlotBook.Api.Notifications;

namespace SlotBook.Api.Waitlist;

public sealed class WaitlistService(
    AppDbContext db, ScheduleService schedules, BookingService bookings, Outbox outbox,
    IOptions<BookingOptions> options, NotificationSignal emails, ILogger<WaitlistService> log)
{
    public async Task<WaitlistEntry> JoinAsync(Guid clientId, Guid serviceId, DateOnly date, Guid? staffId, CancellationToken ct)
    {
        var service = await db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.Active, ct)
                      ?? throw ApiException.NotFound("Service");
        if (date < schedules.Today || date > schedules.Today.AddDays(schedules.Rules.MaxDaysAhead))
            throw ApiException.BadRequest("That date can't be booked.");
        if (staffId is not null && !await db.Staff.AnyAsync(s => s.Id == staffId && s.Services.Any(x => x.Id == serviceId), ct))
            throw ApiException.BadRequest("That staff member doesn't offer this service.");

        var open = await schedules.GetSlotsAsync(service, date, staffId, clientId, ct);
        if (open.Count > 0)
            throw ApiException.Conflict("There are open slots that day.", "Book one of those instead of joining the waitlist.");

        var entry = new WaitlistEntry { ClientId = clientId, ServiceId = serviceId, StaffId = staffId, Date = date, CreatedAt = schedules.Now };
        db.Waitlist.Add(entry);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw ApiException.Conflict("You're already on the waitlist for that day.");
        }
        return entry;
    }

    public async Task LeaveAsync(Guid clientId, Guid entryId, CancellationToken ct)
    {
        var entry = await db.Waitlist.FirstOrDefaultAsync(w => w.Id == entryId && w.ClientId == clientId, ct)
                    ?? throw ApiException.NotFound("Waitlist entry");
        if (entry.Status is not (WaitlistStatus.Waiting or WaitlistStatus.Offered))
            throw ApiException.Conflict("This waitlist entry is already closed.");
        entry.Status = WaitlistStatus.Cancelled;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Claims an offered slot. The hold means nobody else could book it in the meantime.</summary>
    public async Task<Booking> AcceptAsync(Guid clientId, Guid entryId, CancellationToken ct)
    {
        var entry = await db.Waitlist.FirstOrDefaultAsync(w => w.Id == entryId && w.ClientId == clientId, ct)
                    ?? throw ApiException.NotFound("Waitlist entry");
        if (entry.Status != WaitlistStatus.Offered || entry.OfferExpiresAt <= schedules.Now)
            throw ApiException.Conflict("There's no open offer on this entry.");

        var booking = await bookings.CreateAsync(clientId, entry.ServiceId, entry.OfferedStaffId, entry.OfferedStart!.Value, "From waitlist", ct);

        // CreateAsync may have cleared the change tracker after a lost race, so reload before updating.
        entry = await db.Waitlist.FirstAsync(w => w.Id == entryId, ct);
        entry.Status = WaitlistStatus.Booked;
        entry.BookingId = booking.Id;
        await db.SaveChangesAsync(ct);
        return booking;
    }

    /// <summary>
    /// One pass of the waitlist: expire stale offers, then offer freed slots to whoever has waited
    /// longest. Returns how many offers were made.
    /// </summary>
    public async Task<int> ProcessAsync(CancellationToken ct)
    {
        var now = schedules.Now;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Only one instance runs a pass at a time, even with several app servers.
        var gotLock = await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(7314) AS \"Value\"").SingleAsync(ct);
        if (!gotLock) return 0;

        var expired = await db.Waitlist.Include(w => w.Client).Include(w => w.Service)
            .Where(w => w.Status == WaitlistStatus.Offered && w.OfferExpiresAt <= now).ToListAsync(ct);
        foreach (var w in expired)
        {
            w.Status = WaitlistStatus.Expired;
            outbox.WaitlistExpired(w.Client, w, w.Service);
        }

        var today = schedules.Today;
        await db.Waitlist.Where(w => w.Status == WaitlistStatus.Waiting && w.Date < today)
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WaitlistStatus.Expired), ct);
        await db.SaveChangesAsync(ct);

        var waiting = await db.Waitlist.Include(w => w.Client).Include(w => w.Service)
            .Where(w => w.Status == WaitlistStatus.Waiting)
            .OrderBy(w => w.CreatedAt)
            .ToListAsync(ct);

        var offers = 0;
        foreach (var group in waiting.GroupBy(w => (w.ServiceId, w.Date)))
        {
            var service = group.First().Service;
            var slots = (await schedules.GetSlotsAsync(service, group.Key.Date, null, null, ct)).ToList();
            foreach (var w in group)
            {
                var slot = slots.FirstOrDefault(s => w.StaffId == null || s.StaffId == w.StaffId);
                if (slot is null) continue;
                // A slot held for one person must not be offered to the next.
                slots.RemoveAll(s => s.StaffId == slot.StaffId && s.Occupied.Overlaps(slot.Occupied));

                w.Status = WaitlistStatus.Offered;
                w.OfferedStaffId = slot.StaffId;
                w.OfferedStart = slot.Start;
                w.OfferExpiresAt = now.AddMinutes(options.Value.WaitlistOfferMinutes);
                var staff = await db.Staff.FirstAsync(s => s.Id == slot.StaffId, ct);
                outbox.WaitlistOffer(w.Client, w, service, staff);
                offers++;
                // Save as we go so the next group's slot search sees this hold.
                await db.SaveChangesAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
        if (offers > 0 || expired.Count > 0)
        {
            emails.Notify();
            log.LogInformation("Waitlist pass: {Offers} offers made, {Expired} offers expired", offers, expired.Count);
        }
        return offers;
    }
}
