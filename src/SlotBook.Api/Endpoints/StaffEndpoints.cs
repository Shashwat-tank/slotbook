using Microsoft.EntityFrameworkCore;
using SlotBook.Api.Auth;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;
using SlotBook.Api.Waitlist;
using SlotBook.Api.Notifications;

namespace SlotBook.Api.Endpoints;

/// <summary>For staff members: their own calendar and time off.</summary>
public static class StaffEndpoints
{
    public static void MapStaffSelfService(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/staff/me").WithTags("Staff").RequireAuthorization(Policies.Staff);

        g.MapGet("/schedule", async (DateTime from, DateTime to, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var staff = await MeAsync(http, db, ct);
            if (to <= from || to - from > TimeSpan.FromDays(62)) throw ApiException.BadRequest("Use a range of up to 62 days.");
            var (f, t) = (from.ToUniversalTime(), to.ToUniversalTime());
            var bookings = await BookingEndpoints.Query(db)
                .Where(b => b.StaffId == staff.Id && b.StartsAt < t && b.EndsAt > f && b.Status != BookingStatus.Cancelled)
                .OrderBy(b => b.StartsAt).ToListAsync(ct);
            return bookings.Select(BookingDto.From);
        });

        g.MapGet("/time-off", async (HttpContext http, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var staff = await MeAsync(http, db, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            return await db.TimeOff.AsNoTracking().Where(t => t.StaffId == staff.Id && t.EndsAt > now)
                .OrderBy(t => t.StartsAt).Select(t => new TimeOffDto(t.Id, t.StartsAt, t.EndsAt, t.Reason)).ToListAsync(ct);
        });

        g.MapPost("/time-off", async (TimeOffRequest req, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var staff = await MeAsync(http, db, ct);
            var (start, end) = (req.StartsAt.ToUniversalTime(), req.EndsAt.ToUniversalTime());
            if (end <= start) throw ApiException.BadRequest("Time off must end after it starts.");
            // Time off can't silently strand clients: existing bookings must be moved or cancelled first.
            var clashes = await db.Bookings.CountAsync(b => b.StaffId == staff.Id && b.Status == BookingStatus.Confirmed
                                                             && b.StartsAt < end && b.BlockedUntil > start, ct);
            if (clashes > 0)
                throw ApiException.Conflict("You have bookings in that time.", $"{clashes} booking(s) need to be moved or cancelled first.");
            var off = new TimeOff { StaffId = staff.Id, StartsAt = start, EndsAt = end, Reason = req.Reason?.Trim() ?? "" };
            db.TimeOff.Add(off);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/staff/me/time-off/{off.Id}", new TimeOffDto(off.Id, off.StartsAt, off.EndsAt, off.Reason));
        }).Validate<TimeOffRequest>();

        g.MapDelete("/time-off/{id:guid}", async (Guid id, HttpContext http, AppDbContext db, WaitlistSignal waitlist, CancellationToken ct) =>
        {
            var staff = await MeAsync(http, db, ct);
            var deleted = await db.TimeOff.Where(t => t.Id == id && t.StaffId == staff.Id).ExecuteDeleteAsync(ct);
            if (deleted == 0) throw ApiException.NotFound("Time off");
            waitlist.Notify(); // freed time may satisfy someone waiting
            return Results.NoContent();
        });
    }

    private static async Task<StaffMember> MeAsync(HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var me = CurrentUser.From(http.User);
        return await db.Staff.FirstOrDefaultAsync(s => s.UserId == me.Id, ct)
               ?? throw ApiException.Forbidden("Your account isn't linked to a staff profile.");
    }
}
