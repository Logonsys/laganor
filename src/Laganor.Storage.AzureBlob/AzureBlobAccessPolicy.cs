using System.Text;
using Laganor.Core.Storage;

namespace Laganor.Storage.AzureBlob;

public static class AzureBlobAccessPolicy
{
    public const string NoteSas = "azure-blob.policy-sas";
    public const string NoteRole = "azure-blob.policy-role";
    public const string NoteAccountKey = "azure-blob.policy-account-key";
    public const string NoteImmutability = "azure-blob.policy-immutability";
    public const string RoleName = "Storage Blob Data Contributor";

    public static string SasPermissions(AzureBlobSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return AzureBlobFindings.NeededSasPermissions + (settings.Immutability == AzureBlobImmutability.None ? "" : "i");
    }

    public static string ContainerScope(AzureBlobSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return $"/subscriptions/<subscription-id>/resourceGroups/<resource-group>/providers/Microsoft.Storage/storageAccounts/{settings.AccountName ?? "<account>"}/blobServices/default/containers/{settings.Container}";
    }

    public static StorageAccessPolicy Describe(AzureBlobSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var account = settings.AccountName ?? "<account>";
        var text = new StringBuilder();
        List<string> notes = [];
        var entra = settings.Authentication is AzureBlobAuthentication.ManagedIdentity or AzureBlobAuthentication.ClientSecret or AzureBlobAuthentication.WorkloadIdentity;
        if (entra)
        {
            text.Append("az role assignment create")
                .Append(" --assignee ").Append(Quote(settings.ClientId ?? "<principal-id>"))
                .Append(" --role ").Append(Quote(RoleName))
                .Append(" --scope ").Append(Quote(ContainerScope(settings)))
                .Append('\n');
            notes.Add(NoteRole);
        }
        else
        {
            text.Append("az storage container generate-sas")
                .Append(" --account-name ").Append(Quote(account))
                .Append(" --name ").Append(Quote(settings.Container))
                .Append(" --permissions ").Append(SasPermissions(settings))
                .Append(" --expiry <yyyy-mm-dd>")
                .Append(" --https-only")
                .Append(" --auth-mode login --as-user")
                .Append('\n');
            notes.Add(NoteSas);
            if (settings.Authentication == AzureBlobAuthentication.SharedKey)
            {
                notes.Add(NoteAccountKey);
            }
        }

        if (settings.Immutability != AzureBlobImmutability.None)
        {
            notes.Add(NoteImmutability);
        }

        return new StorageAccessPolicy("text/plain", $"laganor-azure-{settings.Container}-access.txt", text.ToString())
        {
            Scope = entra ? ContainerScope(settings) : $"{account}/{settings.Container}",
            Notes = notes,
        };
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "", StringComparison.Ordinal) + "\"";
}
