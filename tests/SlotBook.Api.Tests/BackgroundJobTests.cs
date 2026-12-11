using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SlotBook.Api.Data;
using SlotBook.Api.Endpoints;
using SlotBook.Api.Notifications;
using SlotBook.Api.Waitlist;
using static SlotBook.Api.Tests.Seed;

namespace SlotBook.Api.Tests;

[Collection(ApiCollection.Name)]
public class BackgroundJobTests(TestApp app) : IAsyncLifetime
{
    private Seed _s = null!;
    public async Task InitializeAsync() => _s = await app.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private Task<int> ProcessWaitlist() => app.RunAsync(sp => sp.GetRequiredService<WaitlistService>().ProcessAsync(default));
    private Task<int> Dispatch() => app.RunAsync(sp => sp.GetRequiredService<NotificationJobs>().DispatchAsync(default));
    private Task<int> QueueReminders() => app.RunAsync(sp => sp.GetRequiredService<NotificationJobs>().QueueRemindersAsync(default));

    private async Task<BookingDto> Book(User who, DateTime start, Guid staffId, Guid? serviceId = null) =>
        await (await app.ClientFor(who).PostAsJsonAsync("/api/bookings",
            new CreateBookingRequest(serviceId ?? _s.Cut.Id, staffId, start, null))).ReadAsync<BookingDto>();

    /// <summary>Books all of Ben's Tuesday so "Ben on Tuesday" has a waitlist.</summary>
    private async Task<List<BookingDto>> FillBensTuesday() =>
    [
        await Book(_s.Client3, At(8, 9), _s.Ben.Id),
        await Book(_s.Client3, At(8, 10), _s.Ben.Id),
        await Book(_s.Client3, At(8, 11), _s.Ben.Id),
    ];

    private Task<HttpResponseMessage> JoinBen(User who) => app.ClientFor(who).PostAsJsonAsync("/api/waitlist",
        new JoinWaitlistRequest(_s.Cut.Id, new DateOnly(2030, 1, 8), _s.Ben.Id));

    [Fact]
    public async Task Cannot_join_a_waitlist_while_slots_are_open()
    {
        var res = await JoinBen(_s.Client1);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    [Fact]
    public async Task A_cancellation_is_offered_to_the_longest_waiting_client_and_held_for_them()
    {
        var bens = await FillBensTuesday();
        Assert.Equal(HttpStatusCode.Created, (await JoinBen(_s.Client1)).StatusCode);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Created, (await JoinBen(_s.Client2)).StatusCode);

        await app.ClientFor(_s.Client3).PostAsJsonAsync($"/api/bookings/{bens[1].Id}/cancel", new CancelRequest(null));
        Assert.Equal(1, await ProcessWaitlist());

        var c1 = (await app.ClientFor(_s.Client1).GetFromJsonAsync<List<WaitlistDto>>("/api/waitlist/mine"))!.Single();
        var c2 = (await app.ClientFor(_s.Client2).GetFromJsonAsync<List<WaitlistDto>>("/api/waitlist/mine"))!.Single();
        Assert.Equal("Offered", c1.Status);
        Assert.Equal(At(8, 10), c1.OfferedStart);
        Assert.Equal("Waiting", c2.Status);

        // The held slot is hidden from everyone else and can't be sniped.
        var sniper = await app.ClientFor(_s.Client2).PostAsJsonAsync("/api/bookings", new CreateBookingRequest(_s.Cut.Id, _s.Ben.Id, At(8, 10), null));
        Assert.Equal(HttpStatusCode.Conflict, sniper.StatusCode);

        var accept = await app.ClientFor(_s.Client1).PostAsync($"/api/waitlist/{c1.Id}/accept", null);
        Assert.Equal(HttpStatusCode.Created, accept.StatusCode);
        Assert.Equal(At(8, 10), (await accept.ReadAsync<BookingDto>()).StartsAt);
    }

    [Fact]
    public async Task Unclaimed_offers_expire_and_pass_to_the_next_client()
    {
        var bens = await FillBensTuesday();
        await JoinBen(_s.Client1);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        await JoinBen(_s.Client2);
        await app.ClientFor(_s.Client3).PostAsJsonAsync($"/api/bookings/{bens[0].Id}/cancel", new CancelRequest(null));
        await ProcessWaitlist();

        app.Clock.Advance(TimeSpan.FromMinutes(31)); // offers last 30 minutes
        Assert.Equal(1, await ProcessWaitlist());

        var c1 = (await app.ClientFor(_s.Client1).GetFromJsonAsync<List<WaitlistDto>>("/api/waitlist/mine"))!.Single();
        var c2 = (await app.ClientFor(_s.Client2).GetFromJsonAsync<List<WaitlistDto>>("/api/waitlist/mine"))!.Single();
        Assert.Equal("Expired", c1.Status);
        Assert.Equal("Offered", c2.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await app.ClientFor(_s.Client1).PostAsync($"/api/waitlist/{c1.Id}/accept", null)).StatusCode);
    }

    [Fact]
    public async Task Reminders_are_queued_once_per_booking()
    {
        await Book(_s.Client1, At(8, 9), _s.Ana.Id);   // tomorrow, within 24h of now+1h
        await Book(_s.Client1, At(10, 9), _s.Ana.Id);  // Thursday, too far out
        app.Clock.Advance(TimeSpan.FromHours(2));

        Assert.Equal(1, await QueueReminders());
        Assert.Equal(0, await QueueReminders());

        var kinds = await app.RunAsync(sp => sp.GetRequiredService<AppDbContext>().Notifications.Select(n => n.Kind).ToListAsync());
        Assert.Single(kinds, k => k == "booking_reminder");
    }

    [Fact]
    public async Task Outbox_emails_are_sent_and_failures_retry_with_backoff()
    {
        await Book(_s.Client1, At(8, 9), _s.Ana.Id); // queues a confirmation
        app.Emails.FailuresLeft = 2;

        Assert.Equal(0, await Dispatch());          // attempt 1 fails
        Assert.Equal(0, await Dispatch());          // not due yet (30s backoff)
        app.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(0, await Dispatch());          // attempt 2 fails
        app.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await Dispatch());          // attempt 3 succeeds

        var sent = Assert.Single(app.Emails.Sent);
        Assert.Equal("client1@test.dev", sent.To);
        Assert.StartsWith("Booked: Cut", sent.Subject);
        var n = await app.RunAsync(sp => sp.GetRequiredService<AppDbContext>().Notifications.SingleAsync());
        Assert.Equal(3, n.Attempts);
        Assert.NotNull(n.SentAt);
    }

    [Fact]
    public async Task Emails_give_up_after_max_attempts()
    {
        await Book(_s.Client1, At(8, 9), _s.Ana.Id);
        app.Emails.FailuresLeft = 100;
        for (var i = 0; i < NotificationJobs.MaxAttempts; i++)
        {
            await Dispatch();
            app.Clock.Advance(TimeSpan.FromHours(1));
        }
        var n = await app.RunAsync(sp => sp.GetRequiredService<AppDbContext>().Notifications.SingleAsync());
        Assert.True(n.Failed);
        Assert.Equal(NotificationJobs.MaxAttempts, n.Attempts);
        Assert.Equal("SMTP is down", n.LastError);
    }

    [Fact]
    public async Task Inbox_shows_a_users_own_emails()
    {
        await Book(_s.Client1, At(8, 9), _s.Ana.Id);
        var mine = await app.ClientFor(_s.Client1).GetFromJsonAsync<List<NotificationDto>>("/api/me/notifications");
        var theirs = await app.ClientFor(_s.Client2).GetFromJsonAsync<List<NotificationDto>>("/api/me/notifications");
        Assert.Single(mine!);
        Assert.Empty(theirs!);
    }
}
