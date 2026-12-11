namespace Laganor.Core.Platform;

public interface IHostIdentity
{
    bool IsThisMachine(string hostName);
}
