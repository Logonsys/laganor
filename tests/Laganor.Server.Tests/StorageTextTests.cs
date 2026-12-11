using System.Globalization;
using System.Reflection;
using Laganor.Core.Storage;
using Laganor.Server.Api;
using Laganor.Storage.AzureBlob;
using Laganor.Storage.FileSystem;
using Laganor.Storage.S3;
using Laganor.Storage.Sftp;
using Xunit;

namespace Laganor.Server.Tests;

public sealed class StorageTextTests
{
    private static readonly CultureInfo _english = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo _turkish = CultureInfo.GetCultureInfo("tr");

    private static IEnumerable<string> Constants(Type type)
        => type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    private static IReadOnlyList<IStorageProvider> Providers() =>
    [
        new FileSystemStorageProvider(new NoFileSystem(), TimeProvider.System),
        new S3StorageProvider(TimeProvider.System),
        new AzureBlobStorageProvider(TimeProvider.System),
        new SftpStorageProvider(TimeProvider.System),
    ];

    public static TheoryData<string> Codes()
    {
        var data = new TheoryData<string>();
        foreach (var code in Constants(typeof(StorageFindings))
                     .Concat(Constants(typeof(S3Codes)))
                     .Concat(Constants(typeof(AzureBlobCodes)))
                     .Concat(Constants(typeof(SftpCodes)))
                     .Concat(Constants(typeof(S3Findings)))
                     .Concat(Constants(typeof(AzureBlobFindings)).Where(c => c.Contains('.', StringComparison.Ordinal)))
                     .Concat([S3AccessPolicy.NoteAttach, S3AccessPolicy.NoteLock, S3AccessPolicy.NoteNoBypass, AzureBlobAccessPolicy.NoteSas,
                         AzureBlobAccessPolicy.NoteRole, AzureBlobAccessPolicy.NoteAccountKey, AzureBlobAccessPolicy.NoteImmutability,
                         FileSystemAccessPolicy.NoteWindows, FileSystemAccessPolicy.NotePosix, FileSystemAccessPolicy.NoteShare, SftpStorageProvider.NotePolicy])
                     .Distinct())
        {
            data.Add(code);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void EveryStorageCodeHasAnEnglishAndATurkishText(string code)
    {
        var english = ApiText.Find(code, _english);
        Assert.NotNull(english);
        Assert.True(ApiText.Has(code, _turkish), $"{code} has no Turkish text.");
        Assert.NotEqual(english, ApiText.Find(code, _turkish));
    }

    [Fact]
    public void EveryFailureAndWarningFindingHasAFix()
    {
        string[] findings =
        [
            StorageFindings.EndpointUnreachable, StorageFindings.SignInFailed, StorageFindings.RoundTripFailed, StorageFindings.FreeSpaceLow,
            StorageFindings.ClockSkewed, StorageFindings.LockNotEnabled, StorageFindings.LockNotHeld, StorageFindings.LargeUploadsFailed,
            StorageFindings.LargeUploadsTooLarge, S3Findings.PermissionsBroad, AzureBlobFindings.PermissionsBroad, SftpCodes.PermissionsBroad,
            "filesystem.permissions-broad", SftpCodes.HostKeyMismatch, SftpCodes.HostKeyNotPinned, SftpCodes.AuthenticationFailed,
        ];
        foreach (var finding in findings)
        {
            Assert.True(DiagnosticText.Fix(finding, culture: _english) is not null, finding);
            Assert.True(DiagnosticText.Fix(finding, culture: _turkish) is not null, finding);
        }
    }

    [Fact]
    public void EveryCheckKindHasANameInBothLanguages()
    {
        foreach (var kind in Constants(typeof(StorageCheckKinds)))
        {
            Assert.NotEqual(kind, CheckText.Name(kind, null, "S3", _english));
            Assert.NotEqual(kind, CheckText.Name(kind, null, "S3", _turkish));
        }
    }

    [Fact]
    public void EveryFieldChoiceLockModeAndClassOfEveryKindHasATextInBothLanguages()
    {
        foreach (var culture in new[] { _english, _turkish })
        {
            var previous = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = culture;
            try
            {
                foreach (var provider in Providers())
                {
                    var description = StorageKindText.Describe(provider);
                    Assert.NotEqual(provider.Kind, description.DisplayName);
                    Assert.All(description.Fields, f => Assert.NotEqual(f.Name, f.Label));
                    Assert.All(description.Fields.SelectMany(f => f.Choices), c => Assert.NotEqual(c.Value, c.Label));
                    Assert.All(description.Protection.Modes, m => Assert.NotEqual(m.Value, m.Label));
                    Assert.All(description.Protection.Modes, m => Assert.NotNull(m.Hint));
                    Assert.All(description.Transfer.StorageClasses, c => Assert.False(string.IsNullOrEmpty(c.Label)));
                    if (description.Protection.Kind == StorageLockKind.None)
                    {
                        Assert.NotNull(description.Protection.Text);
                        Assert.NotNull(description.Protection.Alternative);
                    }
                    else
                    {
                        Assert.NotNull(description.Protection.Label);
                    }
                }
            }
            finally
            {
                CultureInfo.CurrentUICulture = previous;
            }
        }
    }

    [Fact]
    public void BroadPermissionDetailsAreFilledWithTheLocalizedReasons()
    {
        var check = new Laganor.Core.Preflight.PreflightCheck(
            StorageCheckKinds.Permissions,
            Laganor.Core.Preflight.CheckStatus.Warning,
            AzureBlobFindings.PermissionsBroad,
            new Dictionary<string, string> { [StorageCheckArguments.Reasons] = AzureBlobFindings.ReasonAccountKey + ", " + AzureBlobFindings.ReasonListContainers });
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = _english;
        try
        {
            var dto = TargetDraftEndpoints.CheckDto(check, "Azure Blob");
            Assert.Equal("This sign-in can also control the whole storage account (an account key); list every container of the account.", dto.Detail);
            Assert.NotNull(dto.Fix);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private sealed class NoFileSystem : Laganor.Core.Platform.IStorageFileSystem
    {
        public long? TryGetAvailableFreeSpace(string path) => null;

        public void RestrictNewDirectory(string path)
        {
        }

        public void RestrictNewFile(string path)
        {
        }
    }
}
