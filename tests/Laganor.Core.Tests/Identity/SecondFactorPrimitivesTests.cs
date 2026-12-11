using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Scheduling;
using Xunit;

namespace Laganor.Core.Tests.Identity;

public sealed class SecondFactorPrimitivesTests
{
    private static readonly byte[] _rfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void TheRfc6238Sha1VectorsMatch(long unixSeconds, string expected)
    {
        var step = Totp.TimeStep(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));

        Assert.Equal(expected, Totp.Code(_rfcSecret, step, 8));
        Assert.Equal(expected[2..], Totp.Code(_rfcSecret, step));
    }

    [Fact]
    public void TheRfc4226HotpVectorsMatchForTheFirstCounters()
    {
        string[] expected = ["755224", "287082", "359152", "969429", "338314", "254676", "287922", "162583", "399871", "520489"];

        for (var counter = 0; counter < expected.Length; counter++)
        {
            Assert.Equal(expected[counter], Totp.Code(_rfcSecret, counter));
        }
    }

    [Fact]
    public void ThePreviousAndNextStepAreAcceptedAndNothingFurther()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_015);
        var step = Totp.TimeStep(now);

        Assert.Equal(step - 1, Totp.Match(_rfcSecret, Totp.Code(_rfcSecret, step - 1), now, null));
        Assert.Equal(step, Totp.Match(_rfcSecret, Totp.Code(_rfcSecret, step), now, null));
        Assert.Equal(step + 1, Totp.Match(_rfcSecret, Totp.Code(_rfcSecret, step + 1), now, null));
        Assert.Null(Totp.Match(_rfcSecret, Totp.Code(_rfcSecret, step - 2), now, null));
        Assert.Null(Totp.Match(_rfcSecret, Totp.Code(_rfcSecret, step + 2), now, null));
    }

    [Fact]
    public void AnAcceptedStepCannotBeUsedAgain()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_015);
        var step = Totp.TimeStep(now);
        var code = Totp.Code(_rfcSecret, step);

        Assert.Null(Totp.Match(_rfcSecret, code, now, step));
        Assert.Null(Totp.Match(_rfcSecret, Totp.Code(_rfcSecret, step - 1), now, step - 1));
        Assert.Equal(step, Totp.Match(_rfcSecret, code, now, step - 1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData(null)]
    public void MalformedCodesAreRejected(string? code)
    {
        Assert.Null(Totp.Match(_rfcSecret, code, DateTimeOffset.FromUnixTimeSeconds(1_800_000_015), null));
    }

    [Fact]
    public void CodesMayContainSpacesAndHyphens()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_015);
        var code = Totp.Code(_rfcSecret, Totp.TimeStep(now));

        Assert.NotNull(Totp.Match(_rfcSecret, code[..3] + " " + code[3..], now, null));
        Assert.NotNull(Totp.Match(_rfcSecret, code[..3] + "-" + code[3..], now, null));
    }

    [Fact]
    public void SecretsHave160BitsAndAreRandom()
    {
        var first = Totp.NewSecret();
        var second = Totp.NewSecret();

        Assert.Equal(20, first.Length);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32FollowsRfc4648WithoutPadding(string plain, string encoded)
    {
        Assert.Equal(encoded, Base32.Encode(Encoding.ASCII.GetBytes(plain)));
        Assert.Equal(Encoding.ASCII.GetBytes(plain), Base32.Decode(encoded));
        Assert.Equal(Encoding.ASCII.GetBytes(plain), Base32.Decode(encoded.ToLowerInvariant()));
    }

    [Fact]
    public void Base32RejectsCharactersOutsideTheAlphabet()
    {
        Assert.Null(Base32.Decode("MZ1W"));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Base32.Encode(_rfcSecret));
    }

    [Fact]
    public void RecoveryCodesAreTenDistinctEightyBitCodesInFourGroups()
    {
        var codes = RecoveryCodes.Generate();

        Assert.Equal(10, codes.Count);
        Assert.Equal(10, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.Matches("^[a-z2-9]{4}-[a-z2-9]{4}-[a-z2-9]{4}-[a-z2-9]{4}$", code));
        Assert.All(codes, code => Assert.DoesNotContain('l', code));
    }

    [Fact]
    public void RecoveryCodesAreComparedWithoutCaseSpacesOrHyphens()
    {
        var code = RecoveryCodes.Generate()[0];

        Assert.Equal(RecoveryCodes.Hash(code), RecoveryCodes.Hash(code.ToUpperInvariant().Replace('-', ' ')));
        Assert.Equal(RecoveryCodes.Hash(code), RecoveryCodes.Hash(code.Replace("-", "", StringComparison.Ordinal)));
        Assert.Null(RecoveryCodes.Hash(code + "a"));
        Assert.Null(RecoveryCodes.Hash("0000-0000-0000-0000"));
        Assert.Equal(32, RecoveryCodes.Hash(code)!.Length);
    }

    [Fact]
    public void TheSecretNamesFollowTheVaultRules()
    {
        var id = SecureTokens.NewId();

        Assert.True(Laganor.Core.Secrets.SecretNames.IsValid(SecondFactorSecrets.Active(id)));
        Assert.True(Laganor.Core.Secrets.SecretNames.IsValid(SecondFactorSecrets.Pending(id)));
        Assert.NotEqual(SecondFactorSecrets.Active(id), SecondFactorSecrets.Pending(id));
    }
}

public sealed class LeakedPasswordTests
{
    [Fact]
    public void TheBundledListHoldsAtLeastOneHundredThousandEntries()
    {
        Assert.True(LeakedPasswords.Bundled.Count >= 100_000, LeakedPasswords.Bundled.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("password1234")]
    [InlineData("qwertyuiopasdfghjklzxcvbnm")]
    [InlineData("123456")]
    public void KnownLeakedPasswordsAreFound(string password)
    {
        Assert.True(LeakedPasswords.Bundled.Contains(password));
    }

    [Fact]
    public void TheComparisonIsCaseFoldedAndRunsAfterNormalization()
    {
        Assert.True(LeakedPasswords.Bundled.Contains("PASSWORD1234"));
        Assert.True(LeakedPasswords.Bundled.Contains("PassWord1234"));
        var fullWidth = "\uff50\uff41\uff53\uff53\uff57\uff4f\uff52\uff44\uff11\uff12\uff13\uff14";
        Assert.Equal(IdentityCodes.PasswordCompromised, PasswordPolicy.Check(fullWidth, "admin"));
    }

    [Theory]
    [InlineData("correct horse battery staple 2026 laganor")]
    [InlineData("e2e-admin-password-1")]
    [InlineData("admin-password-for-tests-1")]
    public void UncommonPasswordsAreNotFound(string password)
    {
        Assert.False(LeakedPasswords.Bundled.Contains(password));
        Assert.Null(PasswordPolicy.Check(password, "admin"));
    }

    [Fact]
    public void ThePolicyRejectsLeakedPasswordsWithItsOwnCode()
    {
        Assert.Equal(IdentityCodes.PasswordCompromised, PasswordPolicy.Check("password1234", "admin"));
        Assert.Equal(IdentityCodes.PasswordTooShort, PasswordPolicy.Check("password", "admin"));
    }

    [Fact]
    public void TheEvaluationReportsLengthAndLeakState()
    {
        var leaked = PasswordPolicy.Evaluate("password1234", "admin");
        var shortLeaked = PasswordPolicy.Evaluate("password", "admin");
        var fine = PasswordPolicy.Evaluate("e2e-admin-password-1", "admin");

        Assert.Equal(new PasswordEvaluation(12, 12, IdentityCodes.PasswordCompromised, true), leaked);
        Assert.Equal(new PasswordEvaluation(8, 12, IdentityCodes.PasswordTooShort, true), shortLeaked);
        Assert.Equal(new PasswordEvaluation(20, 12, null, false), fine);
    }

    [Fact]
    public void AMalformedListIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => LeakedPasswords.Parse("LGLP"u8));
        Assert.Throws<InvalidDataException>(() => LeakedPasswords.Parse([.. "LGLP"u8, 1, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 1]));
        Assert.Throws<InvalidDataException>(() => LeakedPasswords.Parse([.. "XXXX"u8, 1, 0, 0, 0, 0]));
        var one = LeakedPasswords.Parse([.. "LGLP"u8, 1, 0, 0, 0, 1, .. BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(LeakedPasswords.Prefix("abc")))]);
        Assert.True(one.Contains("ABC"));
        Assert.False(one.Contains("abd"));
    }
}

public sealed class ClockAndZoneOptionsTests
{
    [Theory]
    [InlineData("pool.ntp.org", "pool.ntp.org", 123)]
    [InlineData("time.example.com:1123", "time.example.com", 1123)]
    [InlineData("127.0.0.1:40123", "127.0.0.1", 40123)]
    [InlineData("[::1]:123", "::1", 123)]
    [InlineData("[2001:db8::1]", "2001:db8::1", 123)]
    public void TimeServersParse(string value, string host, int port)
    {
        Assert.True(ClockOptions.TryParseServer(value, out var parsedHost, out var parsedPort));
        Assert.Equal(host, parsedHost);
        Assert.Equal(port, parsedPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" pool.ntp.org")]
    [InlineData("pool.ntp.org:0")]
    [InlineData("pool.ntp.org:70000")]
    [InlineData("bad host")]
    [InlineData("[::1")]
    public void InvalidTimeServersAreRefused(string value)
    {
        Assert.False(ClockOptions.TryParseServer(value, out _, out _));
    }

    [Fact]
    public void TheMachineZoneIsReportedAsAnIanaId()
    {
        var id = ScheduleHelper.IanaIdOf(TimeZoneInfo.Local);

        Assert.True(ScheduleHelper.TryResolveTimeZone(id, out _));
        Assert.Equal("UTC", ScheduleHelper.IanaIdOf(TimeZoneInfo.Utc));
    }

    [Fact]
    public void TheZoneListHoldsResolvableIanaIds()
    {
        var zones = ScheduleHelper.IanaTimeZoneIds();

        Assert.Contains("UTC", zones);
        Assert.Contains("Europe/Istanbul", zones);
        Assert.All(zones, zone => Assert.True(ScheduleHelper.TryResolveTimeZone(zone, out _), zone));
        Assert.Equal(zones.Count, zones.Distinct(StringComparer.Ordinal).Count());
    }
}
