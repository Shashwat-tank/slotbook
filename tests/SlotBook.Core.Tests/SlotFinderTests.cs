using SlotBook.Core;

namespace SlotBook.Core.Tests;

public class SlotFinderTests
{
    // A fixed custom zone (UTC-7 with US/Canada DST rules) so tests don't depend on the machine's
    // tz database. Real zones change: Alberta itself moved to permanent UTC-6 in 2026.
    private static readonly TimeZoneInfo Edmonton = TimeZoneInfo.CreateCustomTimeZone(
        "Test/Mountain", TimeSpan.FromHours(-7), "Test Mountain", "MST", "MDT",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday))]);
    private static readonly BookingRules Rules = new(Edmonton, SlotStepMinutes: 30, MinNoticeMinutes: 60, MaxDaysAhead: 30);
    private static readonly Guid Ana = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Ben = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    // Monday 2026-12-14. Edmonton is UTC-7 in December, so 09:00 local = 16:00 UTC.
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateTime SundayNoonUtc = new(2026, 12, 13, 19, 0, 0, DateTimeKind.Utc);

    private static StaffSchedule NineToTwelve(Guid id, TimeRange[]? busy = null, TimeRange[]? off = null) =>
        new(id, [new WorkingWindow(DayOfWeek.Monday, new(9, 0), new(12, 0))], off ?? [], busy ?? []);

    private static DateTime Utc(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void Steps_through_the_window_and_only_offers_slots_that_fit()
    {
        var slots = SlotFinder.FindSlots(Monday, new ServiceSpec(60, 0), [NineToTwelve(Ana)], Rules, SundayNoonUtc);

        // 9:00, 9:30, 10:00, 10:30, 11:00 local. 11:30 would end after 12:00.
        Assert.Equal(5, slots.Count);
        Assert.Equal(Utc(14, 16), slots[0].Start);
        Assert.Equal(Utc(14, 18), slots[^1].Start);
        Assert.All(slots, s => Assert.Equal(TimeSpan.FromHours(1), s.End - s.Start));
    }

    [Fact]
    public void Existing_bookings_block_overlapping_slots()
    {
        var busy = new[] { new TimeRange(Utc(14, 17), Utc(14, 18)) }; // 10:00-11:00 local
        var slots = SlotFinder.FindSlots(Monday, new ServiceSpec(60, 0), [NineToTwelve(Ana, busy)], Rules, SundayNoonUtc);

        Assert.Equal([Utc(14, 16), Utc(14, 18)], slots.Select(s => s.Start));
    }

    [Fact]
    public void Buffer_after_a_service_must_not_run_into_the_next_booking()
    {
        var busy = new[] { new TimeRange(Utc(14, 17), Utc(14, 18)) };
        // 30 minute service + 30 minute buffer: 9:30 would be busy until 10:30 and clash.
        var slots = SlotFinder.FindSlots(Monday, new ServiceSpec(30, 30), [NineToTwelve(Ana, busy)], Rules, SundayNoonUtc);

        Assert.DoesNotContain(slots, s => s.Start == Utc(14, 16, 30));
        Assert.Contains(slots, s => s.Start == Utc(14, 16));
        Assert.Equal(Utc(14, 17), slots.First(s => s.Start == Utc(14, 16)).BlockedUntil);
    }

    [Fact]
    public void Time_off_removes_slots()
    {
        var off = new[] { new TimeRange(Utc(14, 15), Utc(14, 18)) }; // until 11:00 local
        var slots = SlotFinder.FindSlots(Monday, new ServiceSpec(60, 0), [NineToTwelve(Ana, off: off)], Rules, SundayNoonUtc);

        Assert.Equal([Utc(14, 18)], slots.Select(s => s.Start));
    }

    [Fact]
    public void Slots_inside_the_minimum_notice_are_hidden()
    {
        var now = Utc(14, 16, 10); // 9:10 local, so nothing before 10:10
        var slots = SlotFinder.FindSlots(Monday, new ServiceSpec(30, 0), [NineToTwelve(Ana)], Rules, now);

        Assert.Equal(Utc(14, 17, 30), slots[0].Start);
    }

    [Fact]
    public void Days_in_the_past_or_beyond_the_horizon_have_no_slots()
    {
        var service = new ServiceSpec(30, 0);
        Assert.Empty(SlotFinder.FindSlots(Monday.AddDays(-7), service, [NineToTwelve(Ana)], Rules, SundayNoonUtc));
        Assert.Empty(SlotFinder.FindSlots(Monday.AddDays(35), service, [NineToTwelve(Ana)], Rules, SundayNoonUtc));
    }

    [Fact]
    public void Merges_staff_and_sorts_by_time()
    {
        var anaBusy = new[] { new TimeRange(Utc(14, 16), Utc(14, 19)) }; // Ana booked all morning
        var slots = SlotFinder.FindSlots(Monday, new ServiceSpec(60, 0), [NineToTwelve(Ana, anaBusy), NineToTwelve(Ben)], Rules, SundayNoonUtc);

        Assert.All(slots, s => Assert.Equal(Ben, s.StaffId));
        Assert.Equal(slots.OrderBy(s => s.Start), slots);
    }

    [Fact]
    public void Handles_daylight_saving_spring_forward()
    {
        // 2027-03-14 is the spring-forward Sunday in Edmonton (02:00 -> 03:00).
        var sunday = new DateOnly(2027, 3, 14);
        var schedule = new StaffSchedule(Ana, [new WorkingWindow(DayOfWeek.Sunday, new(1, 0), new(5, 0))], [], []);
        var rules = Rules with { MaxDaysAhead = 365 };

        var slots = SlotFinder.FindSlots(sunday, new ServiceSpec(60, 0), [schedule], rules, SundayNoonUtc);

        // The window is really 3 hours long (01:00 MST to 05:00 MDT), so 60 minute slots at
        // 30 minute steps start at 01:00, 01:30, 02:00(=03:00 MDT)... all must be distinct and fit.
        Assert.Equal(slots.Count, slots.Select(s => s.Start).Distinct().Count());
        Assert.All(slots, s => Assert.True(s.End <= SlotFinder.ToUtc(sunday, new(5, 0), Edmonton)));
        Assert.Equal(5, slots.Count);
    }

    [Fact]
    public void FindExact_accepts_only_real_slots()
    {
        var service = new ServiceSpec(60, 0);
        Assert.NotNull(SlotFinder.FindExact(Utc(14, 16), Ana, service, NineToTwelve(Ana), Rules, SundayNoonUtc));
        Assert.Null(SlotFinder.FindExact(Utc(14, 16, 10), Ana, service, NineToTwelve(Ana), Rules, SundayNoonUtc)); // off-grid
        Assert.Null(SlotFinder.FindExact(Utc(14, 23), Ana, service, NineToTwelve(Ana), Rules, SundayNoonUtc)); // after hours
    }

    [Theory]
    [InlineData(13, true)]
    [InlineData(12, true)]
    [InlineData(11, false)]
    public void Clients_can_change_bookings_until_the_cutoff(int hoursBefore, bool allowed)
    {
        var start = Utc(14, 16);
        Assert.Equal(allowed, SlotFinder.CanClientChange(start, Rules with { CancellationCutoffHours = 12 }, start.AddHours(-hoursBefore)));
    }
}
