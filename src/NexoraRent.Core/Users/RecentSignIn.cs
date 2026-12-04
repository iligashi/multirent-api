namespace NexoraRent.Core.Users;

/// <summary>
/// Sensitive actions need a recent sign-in (ADR 19): a password check, with the second factor when
/// it is on, no longer ago than <see cref="Window"/>.
/// </summary>
public static class RecentSignIn
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    /// <summary>Allowance for a clock that runs slightly ahead of the one that signed the token.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    /// <summary>Whether a sign-in at <paramref name="signedInAt"/> is recent at <paramref name="now"/>; never without one.</summary>
    public static bool IsRecent(DateTimeOffset? signedInAt, DateTimeOffset now) =>
        signedInAt is { } at && at <= now + Skew && now - at <= Window;
}
