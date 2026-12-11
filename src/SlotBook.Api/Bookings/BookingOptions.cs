using System.ComponentModel.DataAnnotations;
using SlotBook.Core;

namespace SlotBook.Api.Bookings;

public sealed class BookingOptions
{
    public const string Section = "Booking";

    [Required] public string BusinessName { get; set; } = "SlotBook Studio";
    /// <summary>IANA zone the business runs in. Working hours and "days" are in this zone.</summary>
    [Required] public string TimeZone { get; set; } = "America/Edmonton";
    [Range(5, 120)] public int SlotStepMinutes { get; set; } = 15;
    [Range(0, 10080)] public int MinNoticeMinutes { get; set; } = 60;
    [Range(1, 365)] public int MaxDaysAhead { get; set; } = 60;
    [Range(0, 168)] public int CancellationCutoffHours { get; set; } = 12;
    [Range(1, 168)] public int ReminderHoursBefore { get; set; } = 24;
    [Range(1, 1440)] public int WaitlistOfferMinutes { get; set; } = 30;

    public TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById(TimeZone);

    public BookingRules ToRules() =>
        new(Zone, SlotStepMinutes, MinNoticeMinutes, MaxDaysAhead, CancellationCutoffHours);
}
