using Laganor.Core.Secrets;
using Laganor.Core.Secrets.External;
using Laganor.Persistence;

namespace Laganor.Server.Api;

public sealed record ExternalSecretReferenceDto(string SourceId, string Path, string? Field);

public sealed class ExternalSecretReferenceRequest
{
    public string? SourceId { get; set; }

    public string? Path { get; set; }

    public string? Field { get; set; }
}

public static class ExternalSecretBinding
{
    public const string RequestProperty = "secretReferences";

    public static SecretStateDto State(ISecretStore secrets, string field, string secretName)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return new SecretStateDto(field, secrets.Exists(secretName)) { Reference = Dto((secrets as IExternalSecretReferences)?.Find(secretName)) };
    }

    public static void Validate(
        HttpContext context,
        IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? requested,
        IReadOnlyCollection<string> allowedFields,
        IReadOnlyDictionary<string, string>? values)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (requested is null || requested.Count == 0)
        {
            return;
        }

        Validate(
            requested,
            allowedFields,
            values,
            context.RequestServices.GetRequiredService<IExternalSecretDirectory>(),
            context.RequestServices.GetRequiredService<ISecretSourceProviderRegistry>());
    }

    public static IReadOnlyList<string> Apply(
        ISecretStore secrets,
        IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? requested,
        Func<string, string> secretNameOf)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (requested is null || requested.Count == 0)
        {
            return [];
        }

        var references = secrets as IExternalSecretReferences
            ?? throw new InvalidOperationException("The secret store does not support external secret references.");
        return Apply(requested, secretNameOf, references);
    }

    public static ExternalSecretReferenceDto? Dto(ExternalSecretReference? reference)
        => reference is null ? null : new ExternalSecretReferenceDto(reference.SourceId, reference.Path, reference.Field);

    public static void Validate(
        IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? requested,
        IReadOnlyCollection<string> allowedFields,
        IReadOnlyDictionary<string, string>? values,
        IExternalSecretDirectory directory,
        ISecretSourceProviderRegistry providers)
    {
        ArgumentNullException.ThrowIfNull(allowedFields);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(providers);
        if (requested is null)
        {
            return;
        }

        var errors = new List<(string Field, string Code)>();
        foreach (var (field, reference) in requested)
        {
            var prefix = RequestProperty + "." + field;
            if (!allowedFields.Contains(field, StringComparer.Ordinal))
            {
                errors.Add((prefix, ValidationCodes.InvalidFormat));
                continue;
            }

            if (values is not null && values.ContainsKey(field))
            {
                errors.Add((prefix, ValidationCodes.InvalidFormat));
                continue;
            }

            if (reference?.SourceId is not { Length: > 0 } sourceId || directory.FindSource(sourceId) is not { } source)
            {
                errors.Add((prefix + ".sourceId", SecretSourceErrors.SourceUnknown));
                continue;
            }

            if (!ExternalSecretReference.IsValidPath(reference.Path?.Trim())
                || (providers.TryResolve(source.Kind, out var provider) && provider.ValidatePath(reference.Path!.Trim()) is not null))
            {
                errors.Add((prefix + ".path", SecretSourceErrors.PathInvalid));
            }

            var wanted = Field(reference);
            if (!ExternalSecretReference.IsValidField(wanted))
            {
                errors.Add((prefix + ".field", ValidationCodes.InvalidFormat));
            }
            else if (wanted is null && providers.TryResolve(source.Kind, out var kind) && kind.Description.FieldRequired)
            {
                errors.Add((prefix + ".field", SecretSourceErrors.FieldRequired));
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, errors);
        }
    }

    public static IReadOnlyList<string> Apply(
        IReadOnlyDictionary<string, ExternalSecretReferenceRequest>? requested,
        Func<string, string> secretNameOf,
        IExternalSecretReferences references)
    {
        ArgumentNullException.ThrowIfNull(secretNameOf);
        ArgumentNullException.ThrowIfNull(references);
        if (requested is null)
        {
            return [];
        }

        var applied = new List<string>();
        foreach (var (field, reference) in requested.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            references.SetReference(new ExternalSecretReference(secretNameOf(field), reference.SourceId!.Trim(), reference.Path!.Trim(), Field(reference)));
            applied.Add(field);
        }

        return applied;
    }

    private static string? Field(ExternalSecretReferenceRequest reference)
        => string.IsNullOrWhiteSpace(reference.Field) ? null : reference.Field.Trim();
}
