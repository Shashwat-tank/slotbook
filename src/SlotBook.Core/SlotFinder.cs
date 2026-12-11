namespace SlotBook.Core;

public static class SlotFinder
{
    /// <summary>
    /// Every slot on <paramref name="date"/> (a day in the business's time zone) where the service
    /// fits inside a working window and its time plus buffer clashes with no booking or time off.
    /// Slots are returned sorted by start time, then staff.
    /// </summary>
    public static IReadOnlyList<Slot> FindSlots(
        DateOnly date, ServiceSpec service, IEnumerable<StaffSchedule> staff, BookingRules rules, DateTime nowUtc)
    {
        var earliest = nowUtc.AddMinutes(rules.MinNoticeMinutes);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, rules.TimeZone));
        if (date < today || date > today.AddDays(rules.MaxDaysAhead))
            return [];

        var step = TimeSpan.FromMinutes(rules.SlotStepMinutes);
        var slots = new List<Slot>();

        foreach (var member in staff)
        {
            foreach (var window in member.Hours.Where(h => h.Day == date.DayOfWeek))
            {
                var windowStart = ToUtc(date, window.Start, rules.TimeZone);
                var windowEnd = ToUtc(date, window.End, rules.TimeZone);

                for (var start = windowStart; start + service.Duration <= windowEnd; start += step)
                {
                    if (start < earliest) continue;
                    var slot = new Slot(member.StaffId, start, start + service.Duration, start + service.Duration + service.Buffer);
                    if (IsFree(slot.Occupied, member))
                        slots.Add(slot);
                }
            }
        }

        return slots.OrderBy(s => s.Start).ThenBy(s => s.StaffId).ToList();
    }

    /// <summary>True when <paramref name="startUtc"/> is exactly one of the slots offered for that staff member.</summary>
    public static Slot? FindExact(
        DateTime startUtc, Guid staffId, ServiceSpec service, StaffSchedule schedule, BookingRules rules, DateTime nowUtc)
    {
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(startUtc, rules.TimeZone));
        return FindSlots(localDate, service, [schedule], rules, nowUtc)
            .FirstOrDefault(s => s.StaffId == staffId && s.Start == startUtc);
    }

    public static bool IsFree(TimeRange occupied, StaffSchedule member) =>
        !member.Busy.Any(b => b.Overlaps(occupied)) && !member.TimeOff.Any(t => t.Overlaps(occupied));

    /// <summary>
    /// Converts a local wall-clock time to UTC. Times skipped by a DST jump move forward by the gap;
    /// ambiguous times (the repeated hour in the fall) use the first occurrence.
    /// </summary>
    public static DateTime ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1);
        if (zone.IsAmbiguousTime(local))
        {
            var offset = zone.GetAmbiguousTimeOffsets(local).Max();
            return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
        }
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>Clients may cancel or reschedule up to the cutoff; staff and admins any time.</summary>
    public static bool CanClientChange(DateTime bookingStartUtc, BookingRules rules, DateTime nowUtc) =>
        bookingStartUtc - nowUtc >= TimeSpan.FromHours(rules.CancellationCutoffHours);
}
