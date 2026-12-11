using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace SlotBook.Api.Notifications;

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string body, CancellationToken ct);
}

/// <summary>Default sender: writes emails to the log. Every email is also kept in the outbox table.</summary>
public sealed class LogEmailSender(ILogger<LogEmailSender> log) : IEmailSender
{
    public Task SendAsync(string to, string subject, string body, CancellationToken ct)
    {
        log.LogInformation("Email to {To}: {Subject}", to, subject);
        return Task.CompletedTask;
    }
}

public sealed class SmtpOptions
{
    public const string Section = "Smtp";
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "SlotBook <no-reply@slotbook.local>";
}

public sealed class SmtpEmailSender(IOptions<SmtpOptions> options) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string body, CancellationToken ct)
    {
        var o = options.Value;
        using var client = new SmtpClient(o.Host, o.Port) { EnableSsl = true };
        if (!string.IsNullOrEmpty(o.User))
            client.Credentials = new NetworkCredential(o.User, o.Password);
        using var message = new MailMessage { From = new MailAddress(o.From), Subject = subject, Body = body };
        message.To.Add(to);
        await client.SendMailAsync(message, ct);
    }
}
