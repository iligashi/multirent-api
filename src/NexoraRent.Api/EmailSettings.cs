using System.Net.Mail;
using NexoraRent.Api.Http;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Email;
using NexoraRent.Infrastructure.Email;

namespace NexoraRent.Api;

/// <summary>
/// How the API sends email (ADR 22), from <c>Email:*</c> (<c>Email__Transport</c>, …):
/// <list type="bullet">
/// <item><c>smtp</c>: <c>Email:Smtp:Host</c>, <c>:Port</c> (587), <c>:Username</c>, <c>:Password</c>,
/// <c>:EnableSsl</c> (true), and <c>Email:From</c>. Chosen by default when a host is set.</item>
/// <item><c>pickup</c>: each email is written as an <c>.eml</c> file to <c>Email:PickupDirectory</c>
/// (the system temp folder's <c>multirent-mail</c> by default). The default in Development.</item>
/// <item><c>none</c>: nothing is queued or sent. The default elsewhere when no host is set.</item>
/// </list>
/// Links in emails point at <c>Email:AppUrl</c>, or the first <c>CLIENT_URL</c>.
/// </summary>
internal sealed class EmailSettings(IEmailTransport? transport, string? appUrl)
{
    private const string DevelopmentFrom = "no-reply@multirent.localhost";

    public IEmailTransport? Transport { get; } = transport;

    public bool On => Transport is not null;

    /// <summary>What the billing cycle needs to email owners; null when email is off or there is no app address to link to.</summary>
    public BillingMail? BillingMail { get; } = transport is not null && appUrl is { Length: > 0 } ? new BillingMail(appUrl) : null;

    public static EmailSettings Load(IConfiguration configuration, IHostEnvironment environment)
    {
        var host = Text(configuration["Email:Smtp:Host"]);
        var name = Text(configuration["Email:Transport"])?.ToLowerInvariant()
            ?? (host is not null ? "smtp" : environment.IsDevelopment() ? "pickup" : "none");
        var origins = LegacyEnvironment.ClientOrigins(configuration);
        var appUrl = Text(configuration["Email:AppUrl"]) ?? (origins.Count > 0 ? origins[0] : null);
        var from = Text(configuration["Email:From"]);
        var fromName = Text(configuration["Email:FromName"]) ?? BillingSeller.DefaultName;

        IEmailTransport? transport = name switch
        {
            "none" => null,
            "pickup" => new SmtpEmailTransport(new SmtpOptions
            {
                From = Address(from ?? DevelopmentFrom),
                FromName = fromName,
                PickupDirectory = Text(configuration["Email:PickupDirectory"]) ?? Path.Combine(Path.GetTempPath(), "multirent-mail"),
            }),
            "smtp" => new SmtpEmailTransport(new SmtpOptions
            {
                From = Address(from ?? throw new InvalidOperationException("Email:From is required to send email over SMTP")),
                FromName = fromName,
                Host = host ?? throw new InvalidOperationException("Email:Smtp:Host is required to send email over SMTP"),
                Port = configuration.GetValue("Email:Smtp:Port", 587),
                Username = Text(configuration["Email:Smtp:Username"]),
                Password = configuration["Email:Smtp:Password"],
                EnableSsl = configuration.GetValue("Email:Smtp:EnableSsl", true),
            }),
            _ => throw new InvalidOperationException($"Unknown Email:Transport \"{name}\": use \"smtp\", \"pickup\" or \"none\""),
        };

        return new EmailSettings(transport, appUrl);
    }

    // Refuses a sender that is not one address at start-up, rather than at the first email.
    private static string Address(string value) => new MailAddress(value).Address;

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
