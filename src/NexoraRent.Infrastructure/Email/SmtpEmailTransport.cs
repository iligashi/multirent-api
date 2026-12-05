using System.Net;
using System.Net.Mail;
using System.Text;
using NexoraRent.Core.Email;

namespace NexoraRent.Infrastructure.Email;

/// <summary>Where emails go (ADR 22): an SMTP server, or a folder of <c>.eml</c> files in development.</summary>
public sealed record SmtpOptions
{
    public required string From { get; init; }
    public string? FromName { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; } = 587;
    public string? Username { get; init; }
    public string? Password { get; init; }

    /// <summary>STARTTLS. On unless turned off on purpose (a local test server).</summary>
    public bool EnableSsl { get; init; } = true;

    /// <summary>When set, emails are written here as <c>.eml</c> files instead of being sent.</summary>
    public string? PickupDirectory { get; init; }
}

/// <summary>
/// Sends plain-text email with <see cref="SmtpClient"/>: STARTTLS on port 587 by default, or
/// writes each email to <see cref="SmtpOptions.PickupDirectory"/>. A new client per email, so no
/// connection is shared between threads.
/// </summary>
public sealed class SmtpEmailTransport(SmtpOptions options) : IEmailTransport
{
    public async Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        using var message = new MailMessage
        {
            From = new MailAddress(options.From, options.FromName),
            Subject = email.Subject,
            Body = email.Body,
            IsBodyHtml = false,
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8,
        };
        message.To.Add(new MailAddress(email.To));

        using var client = options.PickupDirectory is { Length: > 0 } directory
            ? Pickup(directory)
            : new SmtpClient(options.Host, options.Port)
            {
                DeliveryMethod = SmtpDeliveryMethod.Network,
                EnableSsl = options.EnableSsl,
                Credentials = options.Username is { Length: > 0 } ? new NetworkCredential(options.Username, options.Password) : null,
            };
        await client.SendMailAsync(message, cancellationToken);
    }

    private static SmtpClient Pickup(string directory)
    {
        Directory.CreateDirectory(directory);
        return new SmtpClient { DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = directory };
    }
}
