using System.Runtime.Versioning;
using System.Security.Principal;
using Laganor.Core.Platform;

namespace Laganor.Platform.Machine;

[SupportedOSPlatform("windows")]
public sealed class WindowsAccountLookup : IAccountLookup
{
    public bool? IsKnown(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        try
        {
            _ = new NTAccount(account.Trim()).Translate(typeof(SecurityIdentifier));
            return true;
        }
        catch (IdentityNotMappedException)
        {
            return false;
        }
        catch (SystemException)
        {
            return null;
        }
    }
}
