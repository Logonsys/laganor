namespace Laganor.Core.Engines;

public sealed class TransientCredential
{
    public TransientCredential(bool integratedAuthentication, string? userName, string? password)
    {
        if (!integratedAuthentication)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        }

        IntegratedAuthentication = integratedAuthentication;
        UserName = integratedAuthentication ? null : userName;
        Password = integratedAuthentication ? null : password ?? "";
    }

    public bool IntegratedAuthentication { get; }

    public string? UserName { get; }

    public string? Password { get; }

    public static TransientCredential Integrated() => new(true, null, null);

    public static TransientCredential WithPassword(string userName, string password) => new(false, userName, password);

    public override string ToString()
        => IntegratedAuthentication
            ? $"{nameof(TransientCredential)} {{ IntegratedAuthentication = True }}"
            : $"{nameof(TransientCredential)} {{ UserName = {UserName}, Password = *** }}";
}
