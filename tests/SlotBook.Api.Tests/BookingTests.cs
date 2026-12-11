using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SlotBook.Api.Data;
using SlotBook.Api.Endpoints;
using SlotBook.Api.Infrastructure;
using static SlotBook.Api.Tests.Seed;

namespace SlotBook.Api.Tests;

[Collection(ApiCollection.Name)]
public class BookingTests(TestApp app) : IAsyncLifetime
{
    private Seed _s = null!;
    public async Task InitializeAsync() => _s = await app.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<AvailabilityResponse> Availability(Guid serviceId, string date = "2030-01-08", Guid? staffId = null) =>
        (await app.CreateClient().GetFromJsonAsync<AvailabilityResponse>(
            $"/api/availability?serviceId={serviceId}&date={date}" + (staffId is null ? "" : $"&staffId={staffId}")))!;

    private Task<HttpResponseMessage> Book(User who, Guid serviceId, DateTime start, Guid? staffId = null) =>
        app.ClientFor(who).PostAsJsonAsync("/api/bookings", new CreateBookingRequest(serviceId, staffId, start, null));

    [Fact]
    public async Task Availability_lists_each_staff_members_open_slots()
    {
        var av = await Availability(_s.Cut.Id);
        // 09:00, 09:30, 10:00, 10:30, 11:00 for each of Ana and Ben.
        Assert.Equal(10, av.Slots.Count);
        Assert.Equal(At(8, 9), av.Slots[0].Start);
    }

    [Fact]
    public async Task Booking_a_slot_removes_it_and_overlapping_ones()
    {
        var res = await Book(_s.Client1, _s.Cut.Id, At(8, 10), _s.Ana.Id);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var b = await res.ReadAsync<BookingDto>();
        Assert.Equal("Ana", b.StaffName);
        Assert.Equal(At(8, 11), b.EndsAt);

        var anaSlots = (await Availability(_s.Cut.Id, staffId: _s.Ana.Id)).Slots.Select(s => s.Start);
        Assert.Equal([At(8, 9), At(8, 11)], anaSlots); // 9:30, 10:00 and 10:30 all overlap 10:00-11:00
    }

    [Fact]
    public async Task Off_grid_or_out_of_hours_times_are_rejected()
    {
        Assert.Equal(HttpStatusCode.Conflict, (await Book(_s.Client1, _s.Cut.Id, At(8, 9, 10), _s.Ana.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Book(_s.Client1, _s.Cut.Id, At(8, 15), _s.Ana.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Book(_s.Client1, _s.Cut.Id, At(7, 8, 30), _s.Ana.Id)).StatusCode); // inside min notice
    }

    [Fact]
    public async Task Concurrent_requests_for_the_same_slot_produce_exactly_one_booking()
    {
        // Ten clients hit "book" for Ana at 10:00 at the same moment. The app-level check passes for
        // all of them (they all read the slot as free), so only the Postgres constraint can stop this.
        var users = Enumerable.Range(0, 10).Select(_ => _s.Client1).ToList();
        var results = await Task.WhenAll(users.Select(u => Book(u, _s.Cut.Id, At(8, 10), _s.Ana.Id)));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var count = await app.RunAsync(sp => sp.GetRequiredService<AppDbContext>().Bookings.CountAsync());
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task The_database_itself_refuses_overlapping_bookings()
    {
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => app.RunAsync<int>(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            Booking Make(DateTime start) => new()
            {
                ServiceId = _s.Cut.Id, StaffId = _s.Ana.Id, ClientId = _s.Client1.Id,
                StartsAt = start, EndsAt = start.AddHours(1), BlockedUntil = start.AddHours(1), CreatedAt = start,
            };
            db.Bookings.AddRange(Make(At(8, 10)), Make(At(8, 10, 30)));
            return await db.SaveChangesAsync();
        }));
        Assert.True(ex.IsExclusionViolation(AppDbContext.NoOverlapConstraint));
    }

    [Fact]
    public async Task Cancelled_bookings_free_the_time_at_the_database_level_too()
    {
        var first = await (await Book(_s.Client1, _s.Cut.Id, At(8, 10), _s.Ana.Id)).ReadAsync<BookingDto>();
        await app.ClientFor(_s.Client1).PostAsJsonAsync($"/api/bookings/{first.Id}/cancel", new CancelRequest("changed my mind"));
        Assert.Equal(HttpStatusCode.Created, (await Book(_s.Client2, _s.Cut.Id, At(8, 10), _s.Ana.Id)).StatusCode);
    }

    [Fact]
    public async Task Without_a_staff_choice_the_free_staff_member_is_assigned()
    {
        var a = await (await Book(_s.Client1, _s.Cut.Id, At(8, 10))).ReadAsync<BookingDto>();
        var b = await (await Book(_s.Client2, _s.Cut.Id, At(8, 10))).ReadAsync<BookingDto>();
        Assert.NotEqual(a.StaffId, b.StaffId);
        Assert.Equal(HttpStatusCode.Conflict, (await Book(_s.Client3, _s.Cut.Id, At(8, 10))).StatusCode);
    }

    [Fact]
    public async Task Buffer_time_blocks_the_next_slot()
    {
        // Long = 90 min + 30 min buffer. Booked 09:00, Ana is busy until 11:00.
        await Book(_s.Client1, _s.Long.Id, At(8, 9), _s.Ana.Id);
        var anaCut = (await Availability(_s.Cut.Id, staffId: _s.Ana.Id)).Slots.Select(s => s.Start);
        Assert.Equal([At(8, 11)], anaCut);
    }

    [Fact]
    public async Task Clients_cannot_cancel_inside_the_cutoff_but_staff_can()
    {
        var b = await (await Book(_s.Client1, _s.Cut.Id, At(8, 10), _s.Ana.Id)).ReadAsync<BookingDto>();
        app.Clock.SetUtcNow(new DateTimeOffset(At(8, 0)));   // 10 hours before, cutoff is 12

        var asClient = await app.ClientFor(_s.Client1).PostAsJsonAsync($"/api/bookings/{b.Id}/cancel", new CancelRequest(null));
        Assert.Equal(HttpStatusCode.Conflict, asClient.StatusCode);

        var asStaff = await app.ClientFor(_s.AnaUser).PostAsJsonAsync($"/api/bookings/{b.Id}/cancel", new CancelRequest("sick"));
        Assert.Equal(HttpStatusCode.OK, asStaff.StatusCode);
    }

    [Fact]
    public async Task Other_peoples_bookings_are_invisible()
    {
        var b = await (await Book(_s.Client1, _s.Cut.Id, At(8, 10), _s.Ana.Id)).ReadAsync<BookingDto>();
        Assert.Equal(HttpStatusCode.NotFound, (await app.ClientFor(_s.Client2).GetAsync($"/api/bookings/{b.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await app.ClientFor(_s.Client2).PostAsJsonAsync($"/api/bookings/{b.Id}/cancel", new CancelRequest(null))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.ClientFor(_s.BenUser).GetAsync($"/api/bookings/{b.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.ClientFor(_s.AnaUser).GetAsync($"/api/bookings/{b.Id}")).StatusCode);
    }

    [Fact]
    public async Task Reschedule_moves_the_booking_and_frees_the_old_time()
    {
        var b = await (await Book(_s.Client1, _s.Cut.Id, At(8, 9), _s.Ana.Id)).ReadAsync<BookingDto>();
        var moved = await app.ClientFor(_s.Client1).PostAsJsonAsync($"/api/bookings/{b.Id}/reschedule", new RescheduleRequest(At(8, 9, 30), null));
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode); // overlaps its own old time, which is fine
        Assert.Equal(At(8, 9, 30), (await moved.ReadAsync<BookingDto>()).StartsAt);

        var other = await Book(_s.Client2, _s.Long.Id, At(8, 10, 30), _s.Ana.Id); // 10:30-12:00, clashes? no: Cut now ends 10:30
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);

        var clash = await app.ClientFor(_s.Client1).PostAsJsonAsync($"/api/bookings/{b.Id}/reschedule", new RescheduleRequest(At(8, 11), null));
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
    }

    [Fact]
    public async Task Staff_record_attendance_only_after_the_start()
    {
        var b = await (await Book(_s.Client1, _s.Cut.Id, At(8, 10), _s.Ana.Id)).ReadAsync<BookingDto>();
        var ana = app.ClientFor(_s.AnaUser);
        Assert.Equal(HttpStatusCode.Conflict, (await ana.PostAsync($"/api/bookings/{b.Id}/no-show", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.ClientFor(_s.Client1).PostAsync($"/api/bookings/{b.Id}/complete", null)).StatusCode);

        app.Clock.SetUtcNow(new DateTimeOffset(At(8, 11)));
        ana = app.ClientFor(_s.AnaUser); // the old token expired overnight
        var done = await ana.PostAsync($"/api/bookings/{b.Id}/complete", null);
        Assert.True(done.IsSuccessStatusCode, await done.Content.ReadAsStringAsync());
        Assert.Equal("Completed", (await done.ReadAsync<BookingDto>()).Status);
    }

    [Fact]
    public async Task Time_off_hides_slots_and_cannot_cover_existing_bookings()
    {
        var ana = app.ClientFor(_s.AnaUser);
        var off = await ana.PostAsJsonAsync("/api/staff/me/time-off", new TimeOffRequest(At(8, 9), At(8, 11), "Dentist"));
        Assert.Equal(HttpStatusCode.Created, off.StatusCode);
        Assert.Equal([At(8, 11)], (await Availability(_s.Cut.Id, staffId: _s.Ana.Id)).Slots.Select(s => s.Start));

        await Book(_s.Client1, _s.Cut.Id, At(9, 10), _s.Ana.Id);
        var clash = await ana.PostAsJsonAsync("/api/staff/me/time-off", new TimeOffRequest(At(9, 9), At(9, 12), null));
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
    }

    [Fact]
    public async Task Admin_can_add_staff_whose_hours_become_bookable()
    {
        var admin = app.ClientFor(_s.Admin);
        var res = await admin.PostAsJsonAsync("/api/admin/staff", new CreateStaffRequest(
            "cara@test.dev", "password123", "Cara", "Stylist", [_s.Cut.Id],
            [new HoursDto(DayOfWeek.Tuesday, new(13, 0), new(15, 0))]));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var cara = await res.ReadAsync<StaffDto>();

        var slots = (await Availability(_s.Cut.Id, staffId: cara.Id)).Slots.Select(s => s.Start);
        Assert.Equal([At(8, 13), At(8, 13, 30), At(8, 14)], slots);

        var overlapping = await admin.PutAsJsonAsync($"/api/admin/staff/{cara.Id}", new UpdateStaffRequest(null, null, null,
            [new HoursDto(DayOfWeek.Monday, new(9, 0), new(12, 0)), new HoursDto(DayOfWeek.Monday, new(11, 0), new(13, 0))]));
        Assert.Equal(HttpStatusCode.BadRequest, overlapping.StatusCode);
    }

    [Fact]
    public async Task Stats_report_no_shows_and_revenue()
    {
        var b1 = await (await Book(_s.Client1, _s.Cut.Id, At(8, 9), _s.Ana.Id)).ReadAsync<BookingDto>();
        var b2 = await (await Book(_s.Client2, _s.Cut.Id, At(8, 9), _s.Ben.Id)).ReadAsync<BookingDto>();
        app.Clock.SetUtcNow(new DateTimeOffset(At(8, 12)));
        await app.ClientFor(_s.AnaUser).PostAsync($"/api/bookings/{b1.Id}/complete", null);
        await app.ClientFor(_s.BenUser).PostAsync($"/api/bookings/{b2.Id}/no-show", null);

        var stats = await app.ClientFor(_s.Admin).GetFromJsonAsync<StatsResponse>("/api/admin/stats?from=2030-01-08&to=2030-01-08");
        Assert.Equal(2, stats!.TotalBookings);
        Assert.Equal(0.5, stats.NoShowRate);
        Assert.Equal(5000, stats.Services.Single().RevenueCents); // the no-show isn't revenue
        Assert.Equal(Math.Round(120.0 / 360, 3), stats.Utilization); // 2 hours of 6 staffed hours
    }
}
