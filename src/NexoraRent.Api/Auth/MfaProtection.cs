using NexoraRent.Core.Users;

namespace NexoraRent.Api.Auth;

/// <summary>
/// The key that encrypts TOTP secrets, MFA_ENCRYPTION_KEY: base64 of 32 random bytes, kept apart
/// from the database and the JWT secrets (docs/adr/0010-staff-mfa.md). Without it the API runs,
/// but two-factor set-up and sign-in answer 503. A key that is set but malformed stops start-up,
/// so a typo is not mistaken for "not configured".
/// </summary>
internal sealed class MfaProtection
{
    public const string KeyVariable = "MFA_ENCRYPTION_KEY";

    private MfaProtection(MfaSecretBox? box) => Box = box;

    /// <summary>Null when no key is configured.</summary>
    public MfaSecretBox? Box { get; }

    public static MfaProtection Load(IConfiguration configuration)
    {
        var value = configuration[KeyVariable];
        if (string.IsNullOrWhiteSpace(value))
        {
            return new MfaProtection(null);
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(value.Trim());
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException($"{KeyVariable} must be base64.", exception);
        }

        return key.Length == MfaSecretBox.KeyBytes
            ? new MfaProtection(new MfaSecretBox(key))
            : throw new InvalidOperationException($"{KeyVariable} must be base64 of {MfaSecretBox.KeyBytes} bytes, not {key.Length}.");
    }
}
