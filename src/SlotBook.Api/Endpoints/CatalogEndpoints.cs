using Microsoft.EntityFrameworkCore;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;

namespace SlotBook.Api.Endpoints;

/// <summary>Public, read-only: what can be booked, by whom, and when.</summary>
public static class CatalogEndpoints
{
    public static void MapCatalog(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api").WithTags("Catalog").AllowAnonymous();

        g.MapGet("/services", async (AppDbContext db, CancellationToken ct) =>
            await db.Services.AsNoTracking().Where(s => s.Active).OrderBy(s => s.Name)
                .Select(s => new ServiceDto(s.Id, s.Name, s.Description, s.DurationMinutes, s.BufferMinutes, s.PriceCents, s.Active,
                    s.Staff.Where(x => x.Active).Select(x => x.Id).ToList()))
                .ToListAsync(ct));

        g.MapGet("/staff", async (AppDbContext db, CancellationToken ct) =>
            await db.Staff.AsNoTracking().Where(s => s.Active).OrderBy(s => s.DisplayName)
                .Select(s => new StaffDto(s.Id, s.DisplayName, s.Title, s.Active,
                    s.Services.Select(x => x.Id).ToList(),
                    s.Hours.OrderBy(h => h.Day).ThenBy(h => h.Start).Select(h => new HoursDto(h.Day, h.Start, h.End)).ToList()))
                .ToListAsync(ct));

        g.MapGet("/availability", async (Guid serviceId, DateOnly date, Guid? staffId, HttpContext http,
            AppDbContext db, ScheduleService schedules, CancellationToken ct) =>
        {
            var service = await db.Services.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serviceId && s.Active, ct)
                          ?? throw ApiException.NotFound("Service");
            Guid? viewer = Guid.TryParse(http.User.FindFirst("sub")?.Value, out var id) ? id : null;
            var slots = await schedules.GetSlotsAsync(service, date, staffId, viewer, ct);
            var names = await db.Staff.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.DisplayName, ct);
            return new AvailabilityResponse(serviceId, date, schedules.Rules.TimeZone.Id,
                slots.Select(s => new SlotDto(s.Start, s.End, s.StaffId, names[s.StaffId])).ToList());
        });

        g.MapGet("/info", (Microsoft.Extensions.Options.IOptions<BookingOptions> o, TimeProvider clock) => new
        {
            o.Value.BusinessName,
            o.Value.TimeZone,
            // Lets browsers with an older time zone database still show the right local times.
            UtcOffsetMinutes = (int)o.Value.Zone.GetUtcOffset(clock.GetUtcNow()).TotalMinutes,
            o.Value.SlotStepMinutes,
            o.Value.MinNoticeMinutes,
            o.Value.MaxDaysAhead,
            o.Value.CancellationCutoffHours,
            o.Value.WaitlistOfferMinutes,
        });
    }
}
