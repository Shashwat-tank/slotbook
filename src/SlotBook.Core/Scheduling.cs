namespace SlotBook.Core;

/// <summary>Half-open UTC interval [Start, End).</summary>
public readonly record struct TimeRange(DateTime Start, DateTime End)
{
    public bool Overlaps(TimeRange other) => Start < other.End && other.Start < End;
    public TimeSpan Duration => End - Start;
}

/// <summary>A recurring weekly working window in the business's local time, e.g. Monday 09:00-17:00.</summary>
public sealed record WorkingWindow(DayOfWeek Day, TimeOnly Start, TimeOnly End);

/// <summary>What the slot finder needs to know about one staff member.</summary>
public sealed record StaffSchedule(
    Guid StaffId,
    IReadOnlyList<WorkingWindow> Hours,
    IReadOnlyList<TimeRange> TimeOff,
    IReadOnlyList<TimeRange> Busy);

public sealed record ServiceSpec(int DurationMinutes, int BufferMinutes)
{
    public TimeSpan Duration => TimeSpan.FromMinutes(DurationMinutes);
    public TimeSpan Buffer => TimeSpan.FromMinutes(BufferMinutes);
}

public sealed record BookingRules(
    TimeZoneInfo TimeZone,
    int SlotStepMinutes = 15,
    int MinNoticeMinutes = 60,
    int MaxDaysAhead = 60,
    int CancellationCutoffHours = 12);

/// <summary>A bookable opening. <see cref="Occupied"/> includes the buffer after the service.</summary>
public sealed record Slot(Guid StaffId, DateTime Start, DateTime End, DateTime BlockedUntil)
{
    public TimeRange Occupied => new(Start, BlockedUntil);
}
