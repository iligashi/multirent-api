using System.Text;
using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Messages;

/// <summary>A row of <c>contact_messages</c>.</summary>
public sealed record ContactMessage
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }
    public string? Phone { get; init; }
    public string? Subject { get; init; }
    public required string Message { get; init; }
    public bool? IsRead { get; init; }
    public DateTime? CreatedAt { get; init; }
}

public sealed record NewContactMessage(string Name, string Email, string? Phone, string? Subject, string Message);

/// <summary>
/// Reads a <c>POST /contact</c> body with the rules of <c>contactSchema</c> in Express. The
/// lengths zod does not check are the columns' limits, which Express leaves to MySQL (a 500);
/// the <c>TEXT</c> message is measured in UTF-8 bytes.
/// </summary>
public static class ContactRequest
{
    private const int MaxNameLength = 200;
    private const int MaxEmailLength = 255;
    private const int MaxPhoneLength = 30;
    private const int MaxSubjectLength = 300;

    public static (NewContactMessage? Message, IReadOnlyList<ValidationIssue> Issues) Read(JsonElement body)
    {
        var v = new JsonValidator();

        var name = v.ReadString(body, "name", new StringRules { MinLength = 1, MaxLength = MaxNameLength });
        var email = v.ReadString(body, "email", new StringRules { Format = StringFormat.Email, MaxLength = MaxEmailLength });
        var phone = v.ReadString(body, "phone", new StringRules { Required = false, MaxLength = MaxPhoneLength });
        var subject = v.ReadString(body, "subject", new StringRules { Required = false, MaxLength = MaxSubjectLength });
        var message = v.ReadString(body, "message", new StringRules
        {
            MinLength = 1,
            Refine = text => Encoding.UTF8.GetByteCount(text) <= BodyReader.TextColumnBytes,
            RefineMessage = $"Too big: expected string to have <={BodyReader.TextColumnBytes} bytes",
        });

        // Express stores `phone || null` and `subject || null`.
        return v.IsValid
            ? (new NewContactMessage(name!, email!, EmptyToNull(phone), EmptyToNull(subject), message!), v.Issues)
            : (null, v.Issues);
    }

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

/// <summary>Mirrors <c>contact.routes.js</c> and the message routes of <c>admin.routes.js</c>.</summary>
public interface IContactMessageRepository
{
    /// <returns>The new message's id.</returns>
    Task<string> CreateAsync(string tenantId, NewContactMessage message, CancellationToken cancellationToken);

    /// <summary>Every message, newest first.</summary>
    Task<IReadOnlyList<ContactMessage>> ListAsync(string tenantId, CancellationToken cancellationToken);

    /// <returns>False when there is no such message.</returns>
    Task<bool> MarkReadAsync(string tenantId, string id, CancellationToken cancellationToken);
}
