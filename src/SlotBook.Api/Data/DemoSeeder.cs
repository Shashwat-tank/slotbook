using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SlotBook.Api.Bookings;
using SlotBook.Core;

namespace SlotBook.Api.Data;

/// <summary>
/// Fills an empty database with a demo clinic: staff, services, hours, and a few weeks of
/// made-up bookings so the calendar and reports have something to show. Runs only when there
/// are no users yet and Seed:Demo is true.
/// </summary>
public sealed class DemoSeeder(AppDbContext db, IPasswordHasher<User> hasher, IOptions<BookingOptions> options, TimeProvider clock, ILogger<DemoSeeder> log)
{
    public const string Password = "demo1234";

    public async Task SeedAsync(CancellationToken ct = default)
    {
        if (await db.Users.AnyAsync(ct)) return;

        var now = clock.GetUtcNow().UtcDateTime;
        var zone = options.Value.Zone;
        var rng = new Random(42);

        User NewUser(string email, string name, UserRole role)
        {
            var u = new User { Email = email, Name = name, Role = role, CreatedAt = now.AddDays(-40) };
            u.PasswordHash = hasher.HashPassword(u, Password);
            return u;
        }

        var admin = NewUser("admin@slotbook.dev", "Avery Admin", UserRole.Admin);
        var demoClient = NewUser("client@slotbook.dev", "Jordan Lee", UserRole.Client);
        var clients = new[] { demoClient }
            .Concat(new[] { "Priya Sharma", "Noah Martin", "Emma Tremblay", "Lucas Wong", "Olivia Brown", "Ethan Singh", "Chloe Roy", "Mason Nguyen" }
                .Select(n => NewUser($"{n.Split(' ')[0].ToLowerInvariant()}@example.com", n, UserRole.Client)))
            .ToList();

        var assessment = new Service { Name = "Physio assessment", Description = "First visit: history, movement screen and a treatment plan.", DurationMinutes = 60, BufferMinutes = 15, PriceCents = 12000 };
        var followUp = new Service { Name = "Physio follow-up", Description = "Treatment session for existing patients.", DurationMinutes = 30, BufferMinutes = 10, PriceCents = 7500 };
        var massage60 = new Service { Name = "Massage therapy (60 min)", Description = "Registered massage therapy.", DurationMinutes = 60, BufferMinutes = 15, PriceCents = 11000 };
        var massage90 = new Service { Name = "Massage therapy (90 min)", Description = "Longer session for full-body work.", DurationMinutes = 90, BufferMinutes = 15, PriceCents = 15000 };
        var consult = new Service { Name = "Free 15-min consult", Description = "Not sure what you need? Talk to us first.", DurationMinutes = 15, BufferMinutes = 0, PriceCents = 0 };
        var services = new[] { assessment, followUp, massage60, massage90, consult };

        static List<WorkingHours> Weekdays(int startHour, int endHour, bool lunch) =>
            Enumerable.Range(1, 5).SelectMany(d => lunch
                ? new[] { new WorkingHours { Day = (DayOfWeek)d, Start = new(startHour, 0), End = new(12, 0) },
                          new WorkingHours { Day = (DayOfWeek)d, Start = new(13, 0), End = new(endHour, 0) } }
                : [new WorkingHours { Day = (DayOfWeek)d, Start = new(startHour, 0), End = new(endHour, 0) }]).ToList();

        var maya = new StaffMember { User = NewUser("maya@slotbook.dev", "Maya Chen", UserRole.Staff), DisplayName = "Maya Chen", Title = "Physiotherapist",
            Services = [assessment, followUp, consult], Hours = Weekdays(9, 17, lunch: true) };
        var sofia = new StaffMember { User = NewUser("sofia@slotbook.dev", "Sofia Ruiz", UserRole.Staff), DisplayName = "Sofia Ruiz", Title = "Physiotherapist",
            Services = [assessment, followUp], Hours = [.. Weekdays(10, 18, lunch: false), new WorkingHours { Day = DayOfWeek.Saturday, Start = new(10, 0), End = new(14, 0) }] };
        var liam = new StaffMember { User = NewUser("liam@slotbook.dev", "Liam Patel", UserRole.Staff), DisplayName = "Liam Patel", Title = "Registered Massage Therapist",
            Services = [massage60, massage90, consult], Hours = Weekdays(11, 19, lunch: false) };
        var staff = new[] { maya, sofia, liam };

        db.Users.AddRange([admin, .. clients]);
        db.Services.AddRange(services);
        db.Staff.AddRange(staff);

        // Fake history and upcoming bookings: walk each staff member's hours and fill some of the
        // slots. Liam is fully booked on the next weekday after tomorrow, so the waitlist can be tried.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
        var fullDay = today.AddDays(2);
        while (fullDay.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) fullDay = fullDay.AddDays(1);

        var bookings = new List<Booking>();
        for (var date = today.AddDays(-28); date <= today.AddDays(14); date = date.AddDays(1))
        {
            foreach (var member in staff)
            {
                var full = member == liam && date == fullDay;
                foreach (var window in member.Hours.Where(h => h.Day == date.DayOfWeek))
                {
                    var cursor = SlotFinder.ToUtc(date, window.Start, zone);
                    var end = SlotFinder.ToUtc(date, window.End, zone);
                    while (true)
                    {
                        var service = member.Services[rng.Next(member.Services.Count)];
                        if (full) service = massage60;
                        var start = cursor;
                        if (!full && rng.NextDouble() < 0.45) start = start.AddMinutes(15 * rng.Next(1, 5)); // leave gaps
                        if (start.AddMinutes(service.DurationMinutes) > end) break;
                        var booking = new Booking
                        {
                            Service = service, Staff = member, Client = clients[rng.Next(1, clients.Count)], // the demo client gets a few on purpose below
                            StartsAt = start, EndsAt = start.AddMinutes(service.DurationMinutes),
                            BlockedUntil = start.AddMinutes(service.DurationMinutes + service.BufferMinutes),
                            CreatedAt = start.AddDays(-rng.Next(1, 10)),
                        };
                        cursor = booking.BlockedUntil;
                        if (cursor.Minute % 15 != 0) cursor = cursor.AddMinutes(15 - cursor.Minute % 15); // stay on the quarter hour
                        var r = rng.NextDouble();
                        if (start < now)
                        {
                            booking.Status = r < 0.08 ? BookingStatus.NoShow : r < 0.18 ? BookingStatus.Cancelled : BookingStatus.Completed;
                            booking.ReminderSentAt = start.AddHours(-24);
                        }
                        else if (start < now.AddMinutes(options.Value.MinNoticeMinutes) || (!full && r < 0.5))
                        {
                            continue; // keep the near future and plenty of upcoming slots open
                        }
                        if (booking.Status == BookingStatus.Cancelled) booking.CancelledAt = booking.CreatedAt.AddDays(1);
                        bookings.Add(booking);
                    }
                }
            }
        }

        // Give the demo client a short history and a couple of upcoming bookings to play with.
        foreach (var b in bookings.Where(b => b.StartsAt > now.AddDays(1) && b.Status == BookingStatus.Confirmed).Take(2))
            b.Client = demoClient;
        foreach (var b in bookings.Where(b => b.StartsAt < now).OrderByDescending(b => b.StartsAt).Where((_, i) => i % 40 == 0).Take(3))
            b.Client = demoClient;

        db.Bookings.AddRange(bookings);
        await db.SaveChangesAsync(ct);
        log.LogInformation("Seeded demo data: {Staff} staff, {Services} services, {Bookings} bookings", staff.Length, services.Length, bookings.Count);
    }
}
