using System.Globalization;
using Microsoft.Extensions.Options;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;

namespace SlotBook.Api.Notifications;

/// <summary>
/// Adds emails to the outbox on the current DbContext. They are saved by the caller's SaveChanges,
/// so they commit (or roll back) together with the booking change that caused them.
/// <see cref="OutboxInterceptor"/> wakes the dispatcher once they're saved.
/// </summary>
public sealed class Outbox(AppDbContext db, IOptions<BookingOptions> options, TimeProvider clock)
{
    private BookingOptions O => options.Value;

    public string Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(utc, O.Zone).ToString("dddd, MMMM d 'at' h:mm tt", CultureInfo.InvariantCulture);

    public void Add(User to, string kind, string subject, string body)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        db.Notifications.Add(new Notification
        {
            UserId = to.Id,
            ToEmail = to.Email,
            Kind = kind,
            Subject = subject,
            Body = $"Hi {to.Name},\n\n{body}\n\n{O.BusinessName}",
            CreatedAt = now,
            NextAttemptAt = now,
        });
    }

    public void BookingConfirmed(User client, Booking b, Service s, StaffMember staff) =>
        Add(client, "booking_confirmed", $"Booked: {s.Name} on {Local(b.StartsAt)}",
            $"You're booked for {s.Name} with {staff.DisplayName} on {Local(b.StartsAt)} ({s.DurationMinutes} min).");

    public void BookingRescheduled(User client, Booking b, Service s, StaffMember staff) =>
        Add(client, "booking_rescheduled", $"Moved: {s.Name} is now {Local(b.StartsAt)}",
            $"Your {s.Name} with {staff.DisplayName} has moved to {Local(b.StartsAt)}.");

    public void BookingCancelled(User client, Booking b, Service s, string? reason) =>
        Add(client, "booking_cancelled", $"Cancelled: {s.Name} on {Local(b.StartsAt)}",
            $"Your {s.Name} on {Local(b.StartsAt)} was cancelled." + (string.IsNullOrWhiteSpace(reason) ? "" : $" Reason: {reason}"));

    public void Reminder(User client, Booking b, Service s, StaffMember staff) =>
        Add(client, "booking_reminder", $"Reminder: {s.Name} {Local(b.StartsAt)}",
            $"See you soon! {s.Name} with {staff.DisplayName} on {Local(b.StartsAt)}.");

    public void WaitlistOffer(User client, WaitlistEntry w, Service s, StaffMember staff) =>
        Add(client, "waitlist_offer", $"A spot opened up: {s.Name} {Local(w.OfferedStart!.Value)}",
            $"Good news: {s.Name} with {staff.DisplayName} on {Local(w.OfferedStart!.Value)} is free. " +
            $"It's held for you until {Local(w.OfferExpiresAt!.Value)}. Open SlotBook to claim it.");

    public void WaitlistExpired(User client, WaitlistEntry w, Service s) =>
        Add(client, "waitlist_expired", $"Offer expired: {s.Name}",
            $"The spot we held for {s.Name} wasn't claimed in time, so it went back on the calendar.");
}
