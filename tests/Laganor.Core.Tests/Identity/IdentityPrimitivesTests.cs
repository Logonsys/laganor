using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Platform;
using Laganor.Core.Tests.Fakes;
using Xunit;

namespace Laganor.Core.Tests.Identity;

public sealed class IdentityPrimitivesTests
{
    [Fact]
    public void TheDefaultCostMeetsTheMinimum()
    {
        Assert.True(Pbkdf2PasswordHasher.DefaultIterations >= 210_000);
        Assert.Equal(Pbkdf2PasswordHasher.DefaultIterations, new Pbkdf2PasswordHasher().Iterations);
    }

    [Fact]
    public void HashesAreSelfDescribingSaltedAndVerifiable()
    {
        var hasher = new Pbkdf2PasswordHasher(1000);

        var first = hasher.Hash("a long enough password");
        var second = hasher.Hash("a long enough password");

        Assert.NotEqual(first, second);
        Assert.StartsWith("pbkdf2-sha512$1$1000$", first, StringComparison.Ordinal);
        Assert.True(Pbkdf2PasswordHasher.TryParse(first, out var iterations, out var salt, out var hash));
        Assert.Equal(1000, iterations);
        Assert.Equal(Pbkdf2PasswordHasher.SaltSize, salt.Length);
        Assert.Equal(Pbkdf2PasswordHasher.HashSize, hash.Length);
        Assert.Equal(PasswordVerification.Succeeded, hasher.Verify("a long enough password", first));
        Assert.Equal(PasswordVerification.Failed, hasher.Verify("a long enough passworD", first));
    }

    [Fact]
    public void AHashWithALowerCostAsksForARehash()
    {
        var old = new Pbkdf2PasswordHasher(500).Hash("a long enough password");

        Assert.Equal(PasswordVerification.SucceededRehashNeeded, new Pbkdf2PasswordHasher(1000).Verify("a long enough password", old));
        Assert.Equal(PasswordVerification.Succeeded, new Pbkdf2PasswordHasher(500).Verify("a long enough password", old));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bcrypt$2b$10$abc")]
    [InlineData("pbkdf2-sha512$2$1000$AAAAAAAAAAAAAAAAAAAAAA==$AAAA")]
    [InlineData("pbkdf2-sha512$1$0$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha512$1$1000$not-base64$AAAA")]
    public void MalformedHashesNeverVerify(string stored)
        => Assert.Equal(PasswordVerification.Failed, new Pbkdf2PasswordHasher(100).Verify("anything at all", stored));

    [Fact]
    public void NormalizationMakesEquivalentSpellingsMatch()
    {
        var hasher = new Pbkdf2PasswordHasher(100);
        var composed = hasher.Hash("caf\u00e9 au lait please");

        Assert.Equal(PasswordVerification.Succeeded, hasher.Verify("cafe\u0301 au lait please", composed));
    }

    [Theory]
    [InlineData(null, "identity.password-required")]
    [InlineData("", "identity.password-required")]
    [InlineData("elevenchars", "identity.password-too-short")]
    [InlineData("twelve chars", null)]
    [InlineData("tab\tinside password", "identity.password-invalid-characters")]
    [InlineData("Alice.Admin1", "identity.password-matches-user-name")]
    public void ThePasswordPolicyHasLengthAndUserNameRulesOnly(string? password, string? expected)
        => Assert.Equal(expected, PasswordPolicy.Check(password, "alice.admin1"));

    [Fact]
    public void LengthIsCountedInCharactersNotBytes()
    {
        Assert.Null(PasswordPolicy.Check(new string('\u015f', 12), "u"));
        Assert.Equal(IdentityCodes.PasswordTooShort, PasswordPolicy.Check("\U0001F510\U0001F510\U0001F510\U0001F510\U0001F510\U0001F510", "u"));
        Assert.Null(PasswordPolicy.Check(new string('a', PasswordPolicy.MaxLength), "u"));
        Assert.Equal(IdentityCodes.PasswordTooLong, PasswordPolicy.Check(new string('a', PasswordPolicy.MaxLength + 1), "u"));
    }

    [Theory]
    [InlineData("admin", true)]
    [InlineData("first.last@example", true)]
    [InlineData("\u00d6mer_K-2", true)]
    [InlineData("has space", false)]
    [InlineData(" padded", false)]
    [InlineData("", false)]
    [InlineData("semi;colon", false)]
    public void UserNamesAreValidated(string name, bool valid)
        => Assert.Equal(valid, UserNames.IsValid(name));

    [Fact]
    public void UserNamesNormaliseCaseAndCompatibilityForms()
        => Assert.Equal(UserNames.Normalize("ADMIN"), UserNames.Normalize("\uff41dmin"));

    [Fact]
    public void RolesAreOrderedAndNarrowed()
    {
        Assert.True(UserRole.Administrator.Includes(UserRole.Operator));
        Assert.False(UserRole.Viewer.Includes(UserRole.Operator));
        Assert.Equal(UserRole.Viewer, UserRoles.Narrowest(UserRole.Administrator, UserRole.Viewer));
        Assert.All(UserRoles.All, r => Assert.Equal(r, UserRoles.Parse(r.Name())));
        Assert.False(UserRoles.TryParse("Administrator", out _));
    }

    [Fact]
    public void TokensAreRandomPrefixedAndHashed()
    {
        var first = SecureTokens.NewToken(SecureTokens.ApiTokenPrefix);
        var second = SecureTokens.NewToken(SecureTokens.ApiTokenPrefix);

        Assert.NotEqual(first, second);
        Assert.True(SecureTokens.HasPlausibleShape(first, SecureTokens.ApiTokenPrefix));
        Assert.False(SecureTokens.HasPlausibleShape(first, SecureTokens.SetupTokenPrefix));
        Assert.False(SecureTokens.HasPlausibleShape("lgn_has space", SecureTokens.ApiTokenPrefix));
        Assert.Equal(32, SecureTokens.Hash(first).Length);
        Assert.Equal(SecureTokens.DisplayPrefixLength, SecureTokens.DisplayPrefix(first).Length);
        Assert.True(SecureTokens.FixedTimeEquals(first, first));
        Assert.False(SecureTokens.FixedTimeEquals(first, second));
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(5, 60)]
    [InlineData(9, 60)]
    [InlineData(10, 120)]
    [InlineData(15, 240)]
    [InlineData(100, 900)]
    public void LockoutGrowsWithRepeatedFailuresUpToTheCap(int failures, int? seconds)
        => Assert.Equal(seconds is null ? null : TimeSpan.FromSeconds(seconds.Value), new SecurityOptions().LockoutFor(failures));

    [Fact]
    public void TheSetupTokenFileIsCreatedReadVerifiedRegeneratedAndDeleted()
    {
        var root = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var hardening = new RecordingHardening();
            var file = new SetupTokenFile(new AppPaths(root), hardening);

            Assert.Null(file.Read());
            Assert.False(file.Verify("lgs_anything"));
            var token = file.ReadOrCreate();
            Assert.Equal(token, file.ReadOrCreate());
            Assert.True(file.Verify(token));
            Assert.False(file.Verify(token + "x"));
            Assert.False(file.Verify(null));
            var replaced = file.Regenerate();
            Assert.NotEqual(token, replaced);
            Assert.False(file.Verify(token));
            Assert.Contains(Path.GetFullPath(Path.Combine(root, "private")), hardening.Applied);
            file.Delete();
            Assert.False(file.Exists);
            Assert.False(file.Verify(replaced));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LayoutRefusesAPrivateDirectoryWithAForeignOwner()
    {
        var root = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            Directory.CreateDirectory(paths.PrivateDirectory);
            var hardening = new RecordingHardening
            {
                CheckFindings = [HardeningFinding.Create(HardeningFindings.WrongOwner, (HardeningFindings.OwnerArgument, "someone"))],
            };
            var layout = new DataDirectoryLayout(paths, hardening, new FakeStaging());

            var ex = Assert.Throws<DataDirectoryException>(layout.EnsurePrivateDirectory);

            Assert.Equal(DataDirectoryErrors.ForeignOwner, ex.Code);
            Assert.Empty(hardening.Applied);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LayoutCreatesAMissingRootThroughTheHardening()
    {
        var root = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var hardening = new RecordingHardening();
            var layout = new DataDirectoryLayout(new AppPaths(root), hardening, new FakeStaging());

            layout.EnsurePrivateDirectory();

            Assert.Equal([Path.GetFullPath(root)], hardening.Roots);
            Assert.Equal([Path.GetFullPath(Path.Combine(root, "private"))], hardening.Applied);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeStaging : IStagingDirectoryPermissions
    {
        public void Prepare(string directory, IReadOnlyCollection<string>? additionalPrincipals = null) => Directory.CreateDirectory(directory);

        public StagingDirectoryReport Check(string directory) => StagingDirectoryReport.Missing(directory);
    }
}
