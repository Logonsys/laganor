using System.Text;

namespace Laganor.Core.Engines;

public sealed record BackupLoginRequest(string LoginName, bool IsIntegratedAccount, string? NewLoginPassword)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(nameof(LoginName)).Append(" = ").Append(LoginName)
            .Append(", ").Append(nameof(IsIntegratedAccount)).Append(" = ").Append(IsIntegratedAccount)
            .Append(", ").Append(nameof(NewLoginPassword)).Append(" = ").Append(NewLoginPassword is null ? "null" : "***");
        return true;
    }
}
