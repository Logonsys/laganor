using Laganor.Core.Platform;

namespace Laganor.Platform.Machine;

public sealed class UnknownAccountLookup : IAccountLookup
{
    public bool? IsKnown(string account) => null;
}
