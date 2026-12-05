namespace NexoraRent.Core.Email;

/// <summary>A plain-text email. Plain text only: nothing a company typed can become markup or a link it did not write.</summary>
public sealed record OutgoingEmail(string To, string Subject, string Body);

/// <summary>Hands an email to the mail server (SMTP), or writes it to a folder in development (ADR 22).</summary>
public interface IEmailTransport
{
    Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken);
}

public enum EmailDelivery
{
    /// <summary>Nothing was due (sent already, or another instance has it).</summary>
    None,
    Sent,

    /// <summary>The transport failed; the email is tried again later.</summary>
    Retry,

    /// <summary>The transport failed the last allowed time; the email is given up.</summary>
    Failed,
}

/// <summary>
/// The email outbox (ADR 22): emails are written in the same transaction as what they tell, and a
/// background sender delivers them, so a rolled-back change sends nothing and a mail server that is
/// down delays an email instead of losing it.
/// </summary>
public interface IEmailOutbox
{
    /// <summary>Ids of queued emails whose time has come, oldest first.</summary>
    Task<IReadOnlyList<string>> DueAsync(DateTime now, int limit, CancellationToken cancellationToken);

    /// <summary>Sends one queued email under a row lock that other instances skip, and records the outcome.</summary>
    Task<EmailDelivery> DeliverAsync(string id, IEmailTransport transport, DateTime now, CancellationToken cancellationToken);
}

/// <summary>When a failed send is tried again: after 1 minute, 5, 30 and 2 hours; then it is given up.</summary>
public static class EmailRetry
{
    private static readonly TimeSpan[] Delays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2)];

    public static int MaxAttempts => Delays.Length + 1;

    /// <summary>The wait after the <paramref name="attempts"/>-th failed attempt; null when it was the last.</summary>
    public static TimeSpan? After(int attempts) => attempts >= 1 && attempts <= Delays.Length ? Delays[attempts - 1] : null;

    /// <summary>An error as stored: one line, at most 500 characters.</summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var text = $"{exception.GetType().Name}: {exception.Message}".ReplaceLineEndings(" ");
        return text.Length <= 500 ? text : text[..500];
    }
}
