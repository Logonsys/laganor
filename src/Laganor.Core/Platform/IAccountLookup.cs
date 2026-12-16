namespace Laganor.Core.Platform;

public interface IAccountLookup
{
    bool? IsKnown(string account);
}
