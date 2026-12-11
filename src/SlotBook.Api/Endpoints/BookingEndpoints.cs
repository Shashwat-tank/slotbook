using Microsoft.EntityFrameworkCore;
using SlotBook.Api.Auth;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;
using SlotBook.Api.Waitlist;

namespace SlotBook.Api.Endpoints;

public static class BookingEndpoints
{
    public static void MapBookings(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/bookings").WithTags("Bookings").RequireAuthorization();

        g.MapPost("/", async (CreateBookingRequest req, HttpContext http, BookingService svc, AppDbContext db, CancellationToken ct) =>
        {
            var me = CurrentUser.From(http.User);
            var b = await svc.CreateAsync(me.Id, req.ServiceId, req.StaffId, req.StartsAt, req.Notes, ct);
            var dto = BookingDto.From(await LoadAsync(db, b.Id, ct));
            return Results.Created($"/api/bookings/{b.Id}", dto);
        }).Validate<CreateBookingRequest>().RequireRateLimiting("writes");

        g.MapGet("/mine", async (HttpContext http, AppDbContext db, TimeProvider clock, bool? upcoming, CancellationToken ct) =>
        {
            var me = CurrentUser.From(http.User);
            var now = clock.GetUtcNow().UtcDateTime;
            var q = Query(db).Where(b => b.ClientId == me.Id);
            q = upcoming == true ? q.Where(b => b.EndsAt >= now).OrderBy(b => b.StartsAt) : q.OrderByDescending(b => b.StartsAt);
            return (await q.Take(100).ToListAsync(ct)).Select(BookingDto.From);
        });

        g.MapGet("/{id:guid}", async (Guid id, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = CurrentUser.From(http.User);
            var b = await Query(db).FirstOrDefaultAsync(x => x.Id == id, ct);
            var visible = b is not null && (me.IsAdmin || b.ClientId == me.Id || (me.Role == UserRole.Staff && b.Staff.UserId == me.Id));
            return visible ? Results.Ok(BookingDto.From(b!)) : throw ApiException.NotFound("Booking");
        });

        g.MapPost("/{id:guid}/cancel", async (Guid id, CancelRequest? req, HttpContext http, BookingService svc, CancellationToken ct) =>
            BookingDto.From(await svc.CancelAsync(CurrentUser.From(http.User), id, req?.Reason, ct)));

        g.MapPost("/{id:guid}/reschedule", async (Guid id, RescheduleRequest req, HttpContext http, BookingService svc, AppDbContext db, CancellationToken ct) =>
        {
            var b = await svc.RescheduleAsync(CurrentUser.From(http.User), id, req.StartsAt, req.StaffId, ct);
            return BookingDto.From(await LoadAsync(db, b.Id, ct));
        }).RequireRateLimiting("writes");

        g.MapPost("/{id:guid}/complete", async (Guid id, HttpContext http, BookingService svc, CancellationToken ct) =>
            BookingDto.From(await svc.MarkAsync(CurrentUser.From(http.User), id, BookingStatus.Completed, ct)))
            .RequireAuthorization(Policies.Staff);

        g.MapPost("/{id:guid}/no-show", async (Guid id, HttpContext http, BookingService svc, CancellationToken ct) =>
            BookingDto.From(await svc.MarkAsync(CurrentUser.From(http.User), id, BookingStatus.NoShow, ct)))
            .RequireAuthorization(Policies.Staff);

        var w = app.MapGroup("/api/waitlist").WithTags("Waitlist").RequireAuthorization();

        w.MapPost("/", async (JoinWaitlistRequest req, HttpContext http, WaitlistService svc, AppDbContext db, CancellationToken ct) =>
        {
            var entry = await svc.JoinAsync(CurrentUser.From(http.User).Id, req.ServiceId, req.Date, req.StaffId, ct);
            await db.Entry(entry).Reference(e => e.Service).LoadAsync(ct);
            return Results.Created($"/api/waitlist/{entry.Id}", WaitlistDto.From(entry));
        });

        w.MapGet("/mine", async (HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            var me = CurrentUser.From(http.User);
            return (await db.Waitlist.AsNoTracking().Include(x => x.Service).Where(x => x.ClientId == me.Id)
                .OrderByDescending(x => x.CreatedAt).Take(50).ToListAsync(ct)).Select(WaitlistDto.From);
        });

        w.MapPost("/{id:guid}/accept", async (Guid id, HttpContext http, WaitlistService svc, AppDbContext db, CancellationToken ct) =>
        {
            var b = await svc.AcceptAsync(CurrentUser.From(http.User).Id, id, ct);
            return Results.Created($"/api/bookings/{b.Id}", BookingDto.From(await LoadAsync(db, b.Id, ct)));
        });

        w.MapDelete("/{id:guid}", async (Guid id, HttpContext http, WaitlistService svc, CancellationToken ct) =>
        {
            await svc.LeaveAsync(CurrentUser.From(http.User).Id, id, ct);
            return Results.NoContent();
        });
    }

    internal static IQueryable<Booking> Query(AppDbContext db) =>
        db.Bookings.AsNoTracking().Include(b => b.Service).Include(b => b.Staff).Include(b => b.Client);

    internal static Task<Booking> LoadAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        Query(db).FirstAsync(b => b.Id == id, ct);
}
