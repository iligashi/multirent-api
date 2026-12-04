using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexoraRent.Core.Users;

namespace NexoraRent.UnitTests;

/// <summary>Codes, secrets and recovery codes of two-factor sign-in (ADR 10).</summary>
public class StaffMfaTests
{
    // The SHA-1 secret of the RFC 6238 test vectors.
    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Codes_match_the_rfc_6238_test_vectors(long unixSeconds, string code)
    {
        Assert.Equal(code, Totp.Code(RfcSecret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))));
    }

    [Fact]
    public void A_code_matches_its_step_and_one_step_either_side()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var step = Totp.StepAt(now);

        Assert.Equal(step, Totp.Match(RfcSecret, Totp.Code(RfcSecret, step), now));
        Assert.Equal(step - 1, Totp.Match(RfcSecret, Totp.Code(RfcSecret, step - 1), now));
        Assert.Equal(step + 1, Totp.Match(RfcSecret, Totp.Code(RfcSecret, step + 1), now));
        Assert.Null(Totp.Match(RfcSecret, Totp.Code(RfcSecret, step - 2), now));
        Assert.Null(Totp.Match(RfcSecret, "12345", now));
        Assert.Null(Totp.Match(RfcSecret, "12a456", now));
    }

    [Fact]
    public void Base32_round_trips_and_refuses_other_characters()
    {
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Base32.Encode(RfcSecret));
        Assert.Equal(RfcSecret, Base32.Decode("gezdgnbvgy3tqojqgezdgnbvgy3tqojq"));
        Assert.Null(Base32.Decode("GEZ1"));

        var secret = Totp.NewSecret();
        Assert.Equal(secret, Base32.Decode(Base32.Encode(secret)));
    }

    [Fact]
    public void The_uri_names_the_issuer_and_account()
    {
        Assert.Equal(
            "otpauth://totp/NexoraRent%3Aowner%40example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=NexoraRent&algorithm=SHA1&digits=6&period=30",
            Totp.Uri("NexoraRent", "owner@example.com", RfcSecret));
    }

    [Fact]
    public void A_sealed_secret_opens_only_for_its_user_and_key()
    {
        var box = new MfaSecretBox(RandomNumberGenerator.GetBytes(32));
        var secret = Totp.NewSecret();
        var sealedSecret = box.Seal("user-1", secret);

        Assert.StartsWith("v1:", sealedSecret, StringComparison.Ordinal);
        Assert.Equal(secret, box.Open("user-1", sealedSecret));
        Assert.Null(box.Open("user-2", sealedSecret));
        Assert.Null(new MfaSecretBox(RandomNumberGenerator.GetBytes(32)).Open("user-1", sealedSecret));
        Assert.Null(box.Open("user-1", "v1:not base64"));
        Assert.Null(box.Open("user-1", "plain"));
        Assert.Throws<ArgumentException>(() => new MfaSecretBox(new byte[16]));
    }

    [Fact]
    public void Recovery_codes_are_distinct_and_hash_without_case_or_separators()
    {
        var codes = RecoveryCodes.Generate();

        Assert.Equal(RecoveryCodes.Count, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.Matches("^[a-z2-7]{5}-[a-z2-7]{5}$", code));
        Assert.Equal(RecoveryCodes.Hash("abcde-fghij"), RecoveryCodes.Hash(" ABCDE FGHIJ"));
        Assert.NotEqual(RecoveryCodes.Hash("abcde-fghij"), RecoveryCodes.Hash("abcde-fghik"));
    }

    [Fact]
    public void A_second_step_needs_exactly_one_kind_of_code()
    {
        Assert.Equal(new MfaProof("123456", null), MfaRequest.ReadLogin(Json("""{"mfa_token":"t","code":" 123456 "}""")).Input!.Proof);
        Assert.Equal(new MfaProof(null, "abcde-fghij"), MfaRequest.ReadLogin(Json("""{"mfa_token":"t","recovery_code":"abcde-fghij"}""")).Input!.Proof);
        Assert.Null(MfaRequest.ReadLogin(Json("""{"mfa_token":"t"}""")).Input);
        Assert.Null(MfaRequest.ReadLogin(Json("""{"mfa_token":"t","code":"1","recovery_code":"2"}""")).Input);
        Assert.Null(MfaRequest.ReadLogin(Json("""{"code":"123456"}""")).Input);
        Assert.Null(MfaRequest.ReadDisable(Json("""{"code":"123456"}""")).Input);
        Assert.Equal("123456", MfaRequest.ReadCode(Json("""{"code":"123456"}""")).Code);
        Assert.Null(MfaRequest.ReadCode(Json("{}")).Code);
    }

    [Fact]
    public void A_reauthentication_needs_the_password_and_takes_one_code_at_most()
    {
        var (password, proof, _) = MfaRequest.ReadReauthenticate(Json("""{"password":"secret"}"""));
        Assert.Equal("secret", password);
        Assert.Null(proof);
        Assert.Equal("123456", MfaRequest.ReadReauthenticate(Json("""{"password":"secret","code":"123456"}""")).Proof!.Code);
        Assert.Null(MfaRequest.ReadReauthenticate(Json("""{"code":"123456"}""")).Password);
        Assert.Null(MfaRequest.ReadReauthenticate(Json("""{"password":"secret","code":"123456","recovery_code":"abcd-efgh"}""")).Password);
    }

    [Fact]
    public void A_sign_in_is_recent_for_five_minutes()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        Assert.True(RecentSignIn.IsRecent(now.AddMinutes(-5), now));
        Assert.False(RecentSignIn.IsRecent(now.AddMinutes(-5).AddSeconds(-1), now));
        Assert.True(RecentSignIn.IsRecent(now.AddSeconds(30), now));
        Assert.False(RecentSignIn.IsRecent(now.AddMinutes(2), now));
        Assert.False(RecentSignIn.IsRecent(null, now));
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
