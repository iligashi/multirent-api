using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Users;

/// <summary>
/// Time-based one-time passwords (RFC 6238, docs/adr/0010-staff-mfa.md): HMAC-SHA1, 6 digits,
/// 30-second steps, one step of drift either way.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int SecretBytes = 20;
    private const int Drift = 1;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    /// <summary>The time step of <paramref name="time"/>.</summary>
    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / PeriodSeconds;

    /// <summary>The code for one time step (RFC 4226 dynamic truncation).</summary>
    public static string Code(byte[] secret, long step)
    {
        ArgumentNullException.ThrowIfNull(secret);
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        // RFC 6238's default, the one every authenticator app supports. HMAC-SHA1 is not weakened
        // by SHA-1 collisions; a code is 6 digits for 30 seconds whatever the hash.
#pragma warning disable CA5350
        HMACSHA1.HashData(secret, counter, hash);
#pragma warning restore CA5350

        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The step <paramref name="code"/> belongs to, within the drift window around
    /// <paramref name="now"/>, or null. Every candidate is compared in constant time.
    /// </summary>
    public static long? Match(byte[] secret, string code, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length != Digits || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        var current = StepAt(now);
        long? matched = null;
        var expected = Encoding.ASCII.GetBytes(code);
        for (var step = current - Drift; step <= current + Drift; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), expected))
            {
                matched ??= step;
            }
        }

        return matched;
    }

    /// <summary>The <c>otpauth://</c> URI authenticator apps read from a QR code.</summary>
    public static string Uri(string issuer, string account, byte[] secret)
    {
        var label = System.Uri.EscapeDataString($"{issuer}:{account}");
        return $"otpauth://totp/{label}?secret={Base32.Encode(secret)}&issuer={System.Uri.EscapeDataString(issuer)}"
            + $"&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";
    }
}

/// <summary>RFC 4648 base32 without padding, as authenticator apps expect secrets.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var output = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            output.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return output.ToString();
    }

    /// <summary>The bytes of <paramref name="text"/>; null when it has a character outside the alphabet.</summary>
    public static byte[]? Decode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var output = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var character in text.TrimEnd('='))
        {
            var index = Alphabet.IndexOf(char.ToUpperInvariant(character), StringComparison.Ordinal);
            if (index < 0)
            {
                return null;
            }

            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xff));
                bits -= 8;
            }
        }

        return [.. output];
    }
}

/// <summary>
/// Single-use recovery codes: 10 of <c>xxxxx-xxxxx</c> (50 random bits each), stored only as
/// SHA-256 hashes. Case, spaces and the hyphen do not matter when one is typed.
/// </summary>
public static class RecoveryCodes
{
    public const int Count = 10;
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    public static IReadOnlyList<string> Generate()
    {
        var codes = new List<string>(Count);
        for (var i = 0; i < Count; i++)
        {
            var characters = new char[10];
            for (var c = 0; c < characters.Length; c++)
            {
                characters[c] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }

            codes.Add($"{new string(characters, 0, 5)}-{new string(characters, 5, 5)}");
        }

        return codes;
    }

    /// <summary>The stored form: lowercase hex SHA-256 of the code without separators, lowercased.</summary>
    public static string Hash(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var normalized = new string(code.Where(character => character is not ('-' or ' ')).ToArray()).ToLowerInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}

/// <summary>
/// Encrypts TOTP secrets at rest (AES-256-GCM, the user id as associated data). Stored as
/// <c>v1:</c> and base64 of nonce, ciphertext and tag.
/// </summary>
public sealed class MfaSecretBox
{
    public const int KeyBytes = 32;
    private const string Version = "v1:";
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly byte[] _key;

    public MfaSecretBox(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeyBytes)
        {
            throw new ArgumentException($"The MFA key must be {KeyBytes} bytes.", nameof(key));
        }

        _key = key;
    }

    public string Seal(string userId, byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var output = new byte[NonceBytes + secret.Length + TagBytes];
        nonce.CopyTo(output, 0);
        using var aes = new AesGcm(_key, TagBytes);
        aes.Encrypt(nonce, secret, output.AsSpan(NonceBytes, secret.Length), output.AsSpan(NonceBytes + secret.Length), Encoding.UTF8.GetBytes(userId));
        return Version + Convert.ToBase64String(output);
    }

    /// <summary>The secret, or null when the value was not sealed with this key for this user.</summary>
    public byte[]? Open(string userId, string sealedSecret)
    {
        ArgumentNullException.ThrowIfNull(sealedSecret);
        if (!sealedSecret.StartsWith(Version, StringComparison.Ordinal))
        {
            return null;
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(sealedSecret[Version.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }

        if (data.Length <= NonceBytes + TagBytes)
        {
            return null;
        }

        var secret = new byte[data.Length - NonceBytes - TagBytes];
        try
        {
            using var aes = new AesGcm(_key, TagBytes);
            aes.Decrypt(data.AsSpan(0, NonceBytes), data.AsSpan(NonceBytes, secret.Length), data.AsSpan(NonceBytes + secret.Length), secret, Encoding.UTF8.GetBytes(userId));
            return secret;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }
}

/// <summary>A staff user's two-factor settings. <see cref="EnabledAt"/> is null while set-up is pending.</summary>
public sealed record StaffMfa(string SealedSecret, DateTime? EnabledAt, long? LastUsedStep, int RecoveryCodesLeft)
{
    public bool Enabled => EnabledAt is not null;
}

/// <summary>Who changed their two-factor settings, for the <c>platform_audit_events</c> row.</summary>
public sealed record MfaActor(string UserId, string RequestId);

/// <summary>A second sign-in step: proof of the code, or of a recovery code.</summary>
public sealed record MfaProof(string? Code, string? RecoveryCode);

public sealed record MfaLoginInput(string Token, MfaProof Proof);

public sealed record MfaDisableInput(string Password, MfaProof Proof);

/// <summary>Reads the bodies of the two-factor routes.</summary>
public static class MfaRequest
{
    private static readonly StringRules Code = new() { Required = false, Trim = true, MinLength = 1, MaxLength = 20 };
    private static readonly StringRules Token = new() { MinLength = 1, MaxLength = 100 };

    public static (string? Code, IReadOnlyList<ValidationIssue> Issues) ReadCode(JsonElement body)
    {
        var v = new JsonValidator();
        var code = v.ReadString(body, "code", Code with { Required = true });
        return v.IsValid ? (code, v.Issues) : (null, v.Issues);
    }

    public static (MfaLoginInput? Input, IReadOnlyList<ValidationIssue> Issues) ReadLogin(JsonElement body)
    {
        var v = new JsonValidator();
        var token = v.ReadString(body, "mfa_token", Token);
        var proof = ReadProof(v, body);
        return v.IsValid ? (new MfaLoginInput(token!, proof!), v.Issues) : (null, v.Issues);
    }

    public static (MfaDisableInput? Input, IReadOnlyList<ValidationIssue> Issues) ReadDisable(JsonElement body)
    {
        var v = new JsonValidator();
        var password = v.ReadString(body, "password", new StringRules { MinLength = 1, MaxLength = 72 });
        var proof = ReadProof(v, body);
        return v.IsValid ? (new MfaDisableInput(password!, proof!), v.Issues) : (null, v.Issues);
    }

    /// <summary>
    /// A re-authentication (ADR 19): the password, and a code or a recovery code, which is needed
    /// only when two-factor sign-in is on (null when neither is sent).
    /// </summary>
    public static (string? Password, MfaProof? Proof, IReadOnlyList<ValidationIssue> Issues) ReadReauthenticate(JsonElement body)
    {
        var v = new JsonValidator();
        var password = v.ReadString(body, "password", new StringRules { MinLength = 1, MaxLength = 72 });
        var code = v.ReadString(body, "code", Code);
        var recovery = v.ReadString(body, "recovery_code", Code);
        if (!v.Aborted && !string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(recovery))
        {
            v.AddIssue("code", "Send either code or recovery_code");
        }

        if (!v.IsValid)
        {
            return (null, null, v.Issues);
        }

        var proof = string.IsNullOrEmpty(code) && string.IsNullOrEmpty(recovery)
            ? null
            : new MfaProof(string.IsNullOrEmpty(code) ? null : code, string.IsNullOrEmpty(recovery) ? null : recovery);
        return (password, proof, v.Issues);
    }

    private static MfaProof? ReadProof(JsonValidator v, JsonElement body)
    {
        var code = v.ReadString(body, "code", Code);
        var recovery = v.ReadString(body, "recovery_code", Code);
        if (!v.Aborted && string.IsNullOrEmpty(code) == string.IsNullOrEmpty(recovery))
        {
            v.AddIssue("code", "Send either code or recovery_code");
            return null;
        }

        return new MfaProof(string.IsNullOrEmpty(code) ? null : code, string.IsNullOrEmpty(recovery) ? null : recovery);
    }
}

/// <summary>Two-factor settings, recovery codes and pending sign-in challenges of staff users.</summary>
public interface IStaffMfaRepository
{
    Task<StaffMfa?> GetAsync(string userId, CancellationToken cancellationToken);

    /// <summary>Stores a new pending secret; false when two-factor sign-in is already on.</summary>
    Task<bool> SavePendingAsync(string userId, string sealedSecret, CancellationToken cancellationToken);

    /// <summary>
    /// Turns on the pending secret, marks <paramref name="timeStep"/> used and stores the recovery
    /// codes, with its audit row. False when it is already on or there is nothing pending.
    /// </summary>
    Task<bool> EnableAsync(MfaActor actor, long timeStep, IReadOnlyList<string> recoveryCodeHashes, CancellationToken cancellationToken);

    /// <summary>Marks a code's step used; false when that step or a later one was used already.</summary>
    Task<bool> UseStepAsync(string userId, long timeStep, CancellationToken cancellationToken);

    /// <summary>Uses up a recovery code; false when it is unknown or used.</summary>
    Task<bool> UseRecoveryCodeAsync(string userId, string codeHash, CancellationToken cancellationToken);

    Task ReplaceRecoveryCodesAsync(MfaActor actor, IReadOnlyList<string> recoveryCodeHashes, CancellationToken cancellationToken);

    /// <summary>Removes the secret and the recovery codes, with its audit row.</summary>
    Task DisableAsync(MfaActor actor, CancellationToken cancellationToken);

    Task CreateChallengeAsync(string userId, string tokenHash, DateTime expiresAt, CancellationToken cancellationToken);

    /// <summary>
    /// Counts an attempt on an open challenge and returns its id and user; null when it is unknown,
    /// used, expired or out of attempts.
    /// </summary>
    Task<(string Id, string UserId)?> AttemptChallengeAsync(string tokenHash, int maxAttempts, CancellationToken cancellationToken);

    /// <summary>Closes a challenge; false when another request closed it first.</summary>
    Task<bool> CompleteChallengeAsync(string challengeId, CancellationToken cancellationToken);
}
