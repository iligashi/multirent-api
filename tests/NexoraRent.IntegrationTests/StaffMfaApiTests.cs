using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Users;

namespace NexoraRent.IntegrationTests;

/// <summary>Setting up two-factor sign-in and signing in with it (docs/adr/0010-staff-mfa.md).</summary>
public class StaffMfaApiTests(ApiFixture api)
{
    private const string Password = "correct horse battery staple";
    private const string PasswordHash = "$2a$12$PSPRUFzAiMBKknv4s/E7oO6mniEytDIPCmM/hxiNHQt0sdvCdANLC";
    private const string StaffCookie = "staffRefreshToken";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HttpClient Client { get; } = api.CreateClientWithoutCookies();

    [Fact]
    public async Task Staff_set_it_up_and_then_sign_in_with_a_code()
    {
        await using var db = await api.OpenDatabaseAsync();
        var (userId, email) = await CreateStaffAsync(db);
        try
        {
            // Before: a password signs in, and the session is not a two-factor one.
            var plain = await PostAsync("/api/v1/auth/staff/login", new { email, password = Password });
            Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
            var token = (await JsonAsync(plain)).GetProperty("accessToken").GetString()!;
            var status = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/v1/auth/staff/mfa", token));
            Assert.False(status.GetProperty("enabled").GetBoolean());
            Assert.True(status.GetProperty("available").GetBoolean());
            Assert.False(status.GetProperty("signed_in_with_mfa").GetBoolean());

            // Enabling needs a set-up, then a right code.
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/enable", token, new { code = "123456" })).StatusCode);
            var setup = await JsonAsync(await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/setup", token));
            var secret = Base32.Decode(setup.GetProperty("secret").GetString()!)!;
            Assert.StartsWith("otpauth://totp/NexoraRent%3A", setup.GetProperty("otpauth_uri").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(setup.GetProperty("secret").GetString()!, await db.ExecuteScalarAsync<string>(
                "SELECT secret_sealed FROM staff_mfa WHERE user_id = @userId", new { userId }), StringComparison.Ordinal);

            var step = Totp.StepAt(DateTimeOffset.UtcNow);
            var wrong = Totp.Code(secret, step - 5);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/enable", token, new { code = wrong })).StatusCode);

            var enabled = await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/enable", token, new { code = Totp.Code(secret, step) });
            Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
            var enabledBody = await JsonAsync(enabled);
            var recovery = enabledBody.GetProperty("recovery_codes").EnumerateArray().Select(code => code.GetString()!).ToList();
            Assert.Equal(RecoveryCodes.Count, recovery.Count);
            Assert.True(HasMfa(enabledBody.GetProperty("accessToken").GetString()!));
            // Only the new code was checked, not the password: not a recent sign-in (ADR 19).
            Assert.False(Payload(enabledBody.GetProperty("accessToken").GetString()!).TryGetProperty("auth_time", out _));
            Assert.Contains(StaffCookie, CookieHeader(enabled), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/setup", token)).StatusCode);

            // Now a password alone only opens the second step: no session, no cookie.
            var first = await PostAsync("/api/v1/auth/staff/login", new { email, password = Password });
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var challenge = await JsonAsync(first);
            Assert.True(challenge.GetProperty("mfa_required").GetBoolean());
            Assert.False(challenge.TryGetProperty("accessToken", out _));
            Assert.False(first.Headers.Contains("Set-Cookie"));
            var mfaToken = challenge.GetProperty("mfa_token").GetString()!;

            // The code used to enable it cannot be used again.
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = mfaToken, code = Totp.Code(secret, step) })).StatusCode);

            var signedIn = await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = mfaToken, code = Totp.Code(secret, step + 1) });
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
            var signedInToken = (await JsonAsync(signedIn)).GetProperty("accessToken").GetString()!;
            Assert.True(HasMfa(signedInToken));
            Assert.True(Payload(signedInToken).TryGetProperty("auth_time", out _));

            // A challenge is used once, and a refresh keeps the second factor.
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = mfaToken, recovery_code = recovery[0] })).StatusCode);
            var refreshed = await RefreshAsync(RefreshToken(signedIn));
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
            Assert.True(HasMfa((await JsonAsync(refreshed)).GetProperty("accessToken").GetString()!));

            // A recovery code works once.
            var byRecovery = await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = await ChallengeAsync(email), recovery_code = recovery[0].ToUpperInvariant() });
            Assert.Equal(HttpStatusCode.OK, byRecovery.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = await ChallengeAsync(email), recovery_code = recovery[0] })).StatusCode);

            // Five wrong codes close a challenge, even for the right code after them.
            var guessed = await ChallengeAsync(email);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = guessed, code = wrong });
            }

            var closed = await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = guessed, recovery_code = recovery[1] });
            Assert.Equal(HttpStatusCode.Unauthorized, closed.StatusCode);
            Assert.Equal("mfa_expired", (await JsonAsync(closed)).GetProperty("code").GetString());

            // Turning it off needs the password and a second factor.
            var mfaSession = (await JsonAsync(byRecovery)).GetProperty("accessToken").GetString()!;
            Assert.Equal(HttpStatusCode.BadRequest,
                (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/disable", mfaSession, new { password = "wrong", recovery_code = recovery[1] })).StatusCode);
            Assert.Equal(9, (await JsonAsync(await SendAsync(HttpMethod.Get, "/api/v1/auth/staff/mfa", mfaSession))).GetProperty("recovery_codes_left").GetInt32());
            Assert.Equal(HttpStatusCode.NoContent,
                (await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/disable", mfaSession, new { password = Password, recovery_code = recovery[1] })).StatusCode);

            var after = await JsonAsync(await PostAsync("/api/v1/auth/staff/login", new { email, password = Password }));
            Assert.True(after.TryGetProperty("accessToken", out _));
            Assert.Equal(
                ["staff_mfa.disabled", "staff_mfa.enabled"],
                (await db.QueryAsync<string>("SELECT action FROM platform_audit_events WHERE target_id = @userId", new { userId })).Order(StringComparer.Ordinal));
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM platform_audit_events WHERE target_id = @userId; DELETE FROM users WHERE id = @userId", new { userId });
        }
    }

    [Fact]
    public async Task New_recovery_codes_replace_the_old_ones()
    {
        await using var db = await api.OpenDatabaseAsync();
        var (userId, email) = await CreateStaffAsync(db);
        try
        {
            var token = TestData.AccessToken(userId);
            var secret = Base32.Decode((await JsonAsync(await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/setup", token))).GetProperty("secret").GetString()!)!;
            var step = Totp.StepAt(DateTimeOffset.UtcNow);
            var old = (await JsonAsync(await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/enable", token, new { code = Totp.Code(secret, step) })))
                .GetProperty("recovery_codes")[0].GetString()!;

            var replaced = await SendAsync(HttpMethod.Post, "/api/v1/auth/staff/mfa/recovery-codes", token, new { code = Totp.Code(secret, step + 1) });
            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            var fresh = (await JsonAsync(replaced)).GetProperty("recovery_codes")[0].GetString()!;

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = await ChallengeAsync(email), recovery_code = old })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/v1/auth/staff/login/mfa", new { mfa_token = await ChallengeAsync(email), recovery_code = fresh })).StatusCode);

            // Customers have no two-factor settings here.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/auth/staff/mfa", TestData.CustomerToken(TestData.CustomerId))).StatusCode);
        }
        finally
        {
            await db.ExecuteAsync("DELETE FROM platform_audit_events WHERE target_id = @userId; DELETE FROM users WHERE id = @userId", new { userId });
        }
    }

    private async Task<string> ChallengeAsync(string email) =>
        (await JsonAsync(await PostAsync("/api/v1/auth/staff/login", new { email, password = Password }))).GetProperty("mfa_token").GetString()!;

    private static async Task<(string Id, string Email)> CreateStaffAsync(MySqlConnection db)
    {
        var id = Guid.NewGuid().ToString();
        var email = $"mfa-{id[..8]}@example.test";
        await db.ExecuteAsync(
            """
            INSERT INTO users (id, email, password_hash, first_name, last_name) VALUES (@id, @email, @PasswordHash, 'Mfa', 'Staff');
            INSERT INTO tenant_memberships (id, tenant_id, user_id, status) VALUES (UUID(), @tenantId, @id, 'active');
            """,
            new { id, email, PasswordHash, tenantId = TestData.TenantId });
        return (id, email);
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body) => SendAsync(HttpMethod.Post, path, token: null, body);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null || method == HttpMethod.Post)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json");
        }

        return await Client.SendAsync(request, Cancel);
    }

    private async Task<HttpResponseMessage> RefreshAsync(string refreshToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/auth/staff/refresh", UriKind.Relative));
        request.Headers.Add("Cookie", $"{StaffCookie}={refreshToken}");
        request.Headers.Add("Origin", ApiFixture.ClientOrigin);
        return await Client.SendAsync(request, Cancel);
    }

    private static string CookieHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Single(value => value.StartsWith($"{StaffCookie}=", StringComparison.Ordinal))
            : throw new Xunit.Sdk.XunitException("No Set-Cookie header");

    private static string RefreshToken(HttpResponseMessage response)
    {
        var header = CookieHeader(response);
        return header[(StaffCookie.Length + 1)..header.IndexOf(';', StringComparison.Ordinal)];
    }

    private static bool HasMfa(string jwt) =>
        Payload(jwt).TryGetProperty("amr", out var amr) && amr.EnumerateArray().Any(method => method.GetString() == "mfa");

    private static JsonElement Payload(string jwt)
    {
        var part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        part = part.PadRight(part.Length + ((4 - (part.Length % 4)) % 4), '=');
        return JsonElement.Parse(Convert.FromBase64String(part));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
}
