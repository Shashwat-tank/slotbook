using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SlotBook.Api.Auth;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;
using SlotBook.Api.Infrastructure;
using SlotBook.Api.Notifications;
using SlotBook.Api.Waitlist;
using SlotBook.Core;

namespace SlotBook.Api.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin").WithTags("Admin").RequireAuthorization(Policies.Admin);

        // ---- Services ----
        g.MapPost("/services", async (ServiceRequest req, AppDbContext db, CancellationToken ct) =>
        {
            var s = new Service { Name = req.Name.Trim(), Description = req.Description?.Trim() ?? "", DurationMinutes = req.DurationMinutes,
                BufferMinutes = req.BufferMinutes, PriceCents = req.PriceCents, Active = req.Active };
            db.Services.Add(s);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/services/{s.Id}", ToDto(s));
        }).Validate<ServiceRequest>();

        g.MapPut("/services/{id:guid}", async (Guid id, ServiceRequest req, AppDbContext db, CancellationToken ct) =>
        {
            var s = await db.Services.Include(x => x.Staff).FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiException.NotFound("Service");
            (s.Name, s.Description, s.DurationMinutes, s.BufferMinutes, s.PriceCents, s.Active) =
                (req.Name.Trim(), req.Description?.Trim() ?? "", req.DurationMinutes, req.BufferMinutes, req.PriceCents, req.Active);
            await db.SaveChangesAsync(ct);
            return ToDto(s);
        }).Validate<ServiceRequest>();

        g.MapGet("/services", async (AppDbContext db, CancellationToken ct) =>
            (await db.Services.AsNoTracking().Include(s => s.Staff).OrderBy(s => s.Name).ToListAsync(ct)).Select(ToDto));

        // ---- Staff ----
        g.MapPost("/staff", async (CreateStaffRequest req, AppDbContext db, IPasswordHasher<User> hasher, TimeProvider clock, CancellationToken ct) =>
        {
            var email = req.Email.Trim().ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.Email == email, ct)) throw ApiException.Conflict("An account with that email already exists.");
            var user = new User { Email = email, Name = req.Name.Trim(), Role = UserRole.Staff, CreatedAt = clock.GetUtcNow().UtcDateTime };
            user.PasswordHash = hasher.HashPassword(user, req.Password);
            var staff = new StaffMember { User = user, DisplayName = user.Name, Title = req.Title?.Trim() ?? "" };
            await ApplyAsync(db, staff, req.ServiceIds, req.Hours, ct);
            db.Staff.Add(staff);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/staff/{staff.Id}", ToDto(staff));
        }).Validate<CreateStaffRequest>();

        g.MapPut("/staff/{id:guid}", async (Guid id, UpdateStaffRequest req, AppDbContext db, WaitlistSignal waitlist, CancellationToken ct) =>
        {
            var staff = await db.Staff.Include(s => s.Services).Include(s => s.Hours).FirstOrDefaultAsync(s => s.Id == id, ct)
                        ?? throw ApiException.NotFound("Staff member");
            if (req.Title is not null) staff.Title = req.Title.Trim();
            if (req.Active is not null) staff.Active = req.Active.Value;
            await ApplyAsync(db, staff, req.ServiceIds, req.Hours, ct);
            await db.SaveChangesAsync(ct);
            waitlist.Notify(); // new hours may open slots
            return ToDto(staff);
        }).Validate<UpdateStaffRequest>();

        // ---- Bookings & reports ----
        g.MapGet("/bookings", async (DateTime from, DateTime to, BookingStatus? status, Guid? staffId, AppDbContext db, CancellationToken ct) =>
        {
            if (to <= from || to - from > TimeSpan.FromDays(92)) throw ApiException.BadRequest("Use a range of up to 92 days.");
            var (f, t) = (from.ToUniversalTime(), to.ToUniversalTime());
            var q = BookingEndpoints.Query(db).Where(b => b.StartsAt >= f && b.StartsAt < t);
            if (status is not null) q = q.Where(b => b.Status == status);
            if (staffId is not null) q = q.Where(b => b.StaffId == staffId);
            return (await q.OrderBy(b => b.StartsAt).Take(1000).ToListAsync(ct)).Select(BookingDto.From);
        });

        g.MapGet("/stats", async (DateOnly from, DateOnly to, AppDbContext db, ScheduleService schedules, CancellationToken ct) =>
        {
            if (to < from || to.DayNumber - from.DayNumber > 92) throw ApiException.BadRequest("Use a range of up to 92 days.");
            var zone = schedules.Rules.TimeZone;
            var (f, t) = (SlotFinder.ToUtc(from, TimeOnly.MinValue, zone), SlotFinder.ToUtc(to.AddDays(1), TimeOnly.MinValue, zone));

            var rows = await db.Bookings.AsNoTracking()
                .Where(b => b.StartsAt >= f && b.StartsAt < t)
                .Select(b => new { b.StartsAt, b.EndsAt, b.Status, b.ServiceId, ServiceName = b.Service.Name, b.Service.PriceCents })
                .ToListAsync(ct);

            var days = rows.GroupBy(r => schedules.LocalDate(r.StartsAt)).OrderBy(g => g.Key)
                .Select(g => new DayStat(g.Key,
                    g.Count(r => r.Status != BookingStatus.Cancelled), g.Count(r => r.Status == BookingStatus.Cancelled),
                    g.Count(r => r.Status == BookingStatus.Completed), g.Count(r => r.Status == BookingStatus.NoShow)))
                .ToList();

            var kept = rows.Where(r => r.Status != BookingStatus.Cancelled).ToList();
            var attended = rows.Count(r => r.Status is BookingStatus.Completed or BookingStatus.NoShow);
            var services = kept.GroupBy(r => (r.ServiceId, r.ServiceName))
                .Select(g => new ServiceStat(g.Key.ServiceId, g.Key.ServiceName, g.Count(),
                    g.Where(r => r.Status != BookingStatus.NoShow).Sum(r => (long)r.PriceCents)))
                .OrderByDescending(s => s.Bookings).ToList();

            // Utilization = booked minutes / scheduled working minutes across active staff.
            var hours = await db.WorkingHours.AsNoTracking()
                .Where(h => db.Staff.Any(s => s.Id == h.StaffId && s.Active)).ToListAsync(ct);
            double workingMinutes = 0;
            for (var d = from; d <= to; d = d.AddDays(1))
                workingMinutes += hours.Where(h => h.Day == d.DayOfWeek).Sum(h => (h.End - h.Start).TotalMinutes);
            var bookedMinutes = kept.Sum(r => (r.EndsAt - r.StartsAt).TotalMinutes);

            return new StatsResponse(from, to, rows.Count,
                attended == 0 ? 0 : Math.Round((double)rows.Count(r => r.Status == BookingStatus.NoShow) / attended, 3),
                rows.Count == 0 ? 0 : Math.Round((double)rows.Count(r => r.Status == BookingStatus.Cancelled) / rows.Count, 3),
                workingMinutes == 0 ? 0 : Math.Round(bookedMinutes / workingMinutes, 3),
                days, services);
        });

        g.MapGet("/notifications", async (AppDbContext db, CancellationToken ct) =>
            await db.Notifications.AsNoTracking().OrderByDescending(n => n.Id).Take(100)
                .Select(n => new NotificationDto(n.Id, n.Kind, n.Subject, n.Body, n.CreatedAt, n.SentAt, n.Attempts, n.Failed, n.ToEmail))
                .ToListAsync(ct));

        g.MapGet("/waitlist", async (AppDbContext db, CancellationToken ct) =>
            (await db.Waitlist.AsNoTracking().Include(w => w.Service)
                .Where(w => w.Status == WaitlistStatus.Waiting || w.Status == WaitlistStatus.Offered)
                .OrderBy(w => w.CreatedAt).Take(200).ToListAsync(ct)).Select(WaitlistDto.From));
    }

    private static async Task ApplyAsync(AppDbContext db, StaffMember staff, IReadOnlyList<Guid>? serviceIds, IReadOnlyList<HoursDto>? hours, CancellationToken ct)
    {
        if (serviceIds is not null)
        {
            var services = await db.Services.Where(s => serviceIds.Contains(s.Id)).ToListAsync(ct);
            if (services.Count != serviceIds.Distinct().Count()) throw ApiException.BadRequest("Unknown service id.");
            staff.Services = services;
        }
        if (hours is not null)
        {
            foreach (var h in hours)
                if (h.End <= h.Start) throw ApiException.BadRequest($"Working hours on {h.Day} must end after they start.");
            foreach (var day in hours.GroupBy(h => h.Day))
            {
                var sorted = day.OrderBy(h => h.Start).ToList();
                for (var i = 1; i < sorted.Count; i++)
                    if (sorted[i].Start < sorted[i - 1].End) throw ApiException.BadRequest($"Working hours on {day.Key} overlap.");
            }
            if (staff.Hours.Count > 0) db.WorkingHours.RemoveRange(staff.Hours);
            staff.Hours = hours.Select(h => new WorkingHours { Day = h.Day, Start = h.Start, End = h.End }).ToList();
        }
    }

    private static ServiceDto ToDto(Service s) =>
        new(s.Id, s.Name, s.Description, s.DurationMinutes, s.BufferMinutes, s.PriceCents, s.Active, s.Staff.Select(x => x.Id).ToList());

    private static StaffDto ToDto(StaffMember s) =>
        new(s.Id, s.DisplayName, s.Title, s.Active, s.Services.Select(x => x.Id).ToList(),
            s.Hours.OrderBy(h => h.Day).ThenBy(h => h.Start).Select(h => new HoursDto(h.Day, h.Start, h.End)).ToList());
}
