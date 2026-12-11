using Laganor.Core.Storage;

namespace Laganor.Server.Api;

public static class StorageKindText
{
    public const string KindPrefix = "storage-kind.";
    public const string FieldPrefix = "storage-field.";
    public const string ChoicePrefix = "storage-choice.";
    public const string LockPrefix = "storage-lock.";
    public const string ClassPrefix = "storage-class.";
    public const string HintSuffix = ".hint";
    public const string DefaultClass = "default";

    public static string DisplayName(string kind) => ApiText.Find(KindPrefix + kind) ?? kind;

    public static StorageKindDescriptionDto Describe(IStorageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var description = provider.Description;
        var kind = provider.Kind;
        var protection = description.Protection;
        var transfer = description.Transfer;
        return new StorageKindDescriptionDto(
            DisplayName(kind),
            description.DisplayOrder,
            [
                .. description.Fields.Select(f => new StorageFieldDto(
                    f.Name,
                    f.Kind,
                    ApiText.Find($"{FieldPrefix}{kind}.{f.Name}") ?? f.Name,
                    ApiText.Find($"{FieldPrefix}{kind}.{f.Name}{HintSuffix}"),
                    f.Required,
                    f.Default,
                    [.. f.Choices.Select(c => new StorageChoiceDto(c, ApiText.Find($"{ChoicePrefix}{kind}.{f.Name}.{c}") ?? c))],
                    f.Monospace,
                    f.Advanced,
                    f.VisibleWhen,
                    f.IsSecret)),
            ],
            new StorageProtectionDescriptionDto(
                protection.Kind,
                protection.Kind == StorageLockKind.None ? null : ApiText.Find(LockPrefix + kind),
                protection.ModeSetting,
                protection.OffMode,
                [.. protection.Modes.Select(m => new StorageChoiceDto(m, ApiText.Find($"{LockPrefix}{kind}.{m}") ?? m, ApiText.Find($"{LockPrefix}{kind}.{m}{HintSuffix}")))],
                protection.DaysSetting,
                protection.MaxDays,
                protection.SuggestedDays,
                ApiText.Find($"{LockPrefix}{kind}.text"),
                ApiText.Find($"{LockPrefix}{kind}.alternative")),
            new StorageTransferDescriptionDto(
                transfer.ParallelUploadsSetting,
                transfer.ParallelUploadChoices,
                transfer.DefaultParallelUploads,
                transfer.StorageClassSetting,
                [.. transfer.StorageClasses.Select(c => new StorageChoiceDto(c, ApiText.Find($"{ClassPrefix}{kind}.{(c.Length == 0 ? DefaultClass : c)}") ?? c))]),
            description.VerifiesHostKey,
            provider is IStorageAccessPolicySource)
        {
            Summary = ApiText.Find(KindPrefix + kind + ".summary"),
        };
    }

    public static string Reason(string code) => ApiText.Find(code) ?? code;
}
