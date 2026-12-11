using System.Diagnostics.CodeAnalysis;

namespace Laganor.Core.Identity;

public enum UserRole
{
    Viewer = 1,
    Operator = 2,
    Administrator = 3,
}

public static class UserRoles
{
    public const string ViewerName = "viewer";
    public const string OperatorName = "operator";
    public const string AdministratorName = "administrator";

    public static IReadOnlyList<UserRole> All { get; } = [UserRole.Viewer, UserRole.Operator, UserRole.Administrator];

    public static bool Includes(this UserRole granted, UserRole required) => granted >= required;

    public static UserRole Narrowest(UserRole first, UserRole second) => first <= second ? first : second;

    public static string Name(this UserRole role) => role switch
    {
        UserRole.Viewer => ViewerName,
        UserRole.Operator => OperatorName,
        UserRole.Administrator => AdministratorName,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };

    public static bool TryParse([NotNullWhen(true)] string? name, out UserRole role)
    {
        switch (name)
        {
            case ViewerName:
                role = UserRole.Viewer;
                return true;
            case OperatorName:
                role = UserRole.Operator;
                return true;
            case AdministratorName:
                role = UserRole.Administrator;
                return true;
            default:
                role = default;
                return false;
        }
    }

    public static UserRole Parse(string name)
        => TryParse(name, out var role) ? role : throw new FormatException($"'{name}' is not a known role.");
}
