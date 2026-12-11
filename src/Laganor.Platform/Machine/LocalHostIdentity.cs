using System.Net;
using System.Net.NetworkInformation;
using Laganor.Core.Platform;

namespace Laganor.Platform.Machine;

public sealed class LocalHostIdentity : IHostIdentity
{
    private static readonly string[] _loopbackNames = ["localhost", ".", "(local)", "(localdb)", "127.0.0.1", "::1", "[::1]"];

    private readonly Func<IReadOnlyCollection<string>> _names;
    private readonly Func<IReadOnlyCollection<IPAddress>> _addresses;

    public LocalHostIdentity()
        : this(LocalNames, LocalAddresses)
    {
    }

    public LocalHostIdentity(Func<IReadOnlyCollection<string>> names, Func<IReadOnlyCollection<IPAddress>> addresses)
    {
        _names = names;
        _addresses = addresses;
    }

    public bool IsThisMachine(string hostName)
    {
        ArgumentNullException.ThrowIfNull(hostName);
        var candidate = Normalize(hostName);
        if (candidate.Length == 0)
        {
            return false;
        }

        if (_loopbackNames.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(candidate.Trim('[', ']'), out var address))
        {
            return IPAddress.IsLoopback(address) || _addresses().Contains(address);
        }

        var names = _names();
        if (names.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var qualified = candidate.Contains('.', StringComparison.Ordinal);
        if (qualified && names.Any(n => n.Contains('.', StringComparison.Ordinal)))
        {
            return false;
        }

        var label = FirstLabel(candidate);
        return names.Any(n => string.Equals(FirstLabel(n), label, StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string hostName)
    {
        var value = hostName.Trim();
        var instance = value.IndexOf('\\', StringComparison.Ordinal);
        if (instance >= 0)
        {
            value = value[..instance];
        }

        var comma = value.IndexOf(',', StringComparison.Ordinal);
        if (comma >= 0)
        {
            value = value[..comma];
        }

        return value.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;
    }

    private static string FirstLabel(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? name : name[..dot];
    }

    private static IReadOnlyCollection<string> LocalNames()
    {
        var names = new List<string> { Environment.MachineName };
        try
        {
            names.Add(Dns.GetHostName());
            var properties = IPGlobalProperties.GetIPGlobalProperties();
            if (!string.IsNullOrWhiteSpace(properties.DomainName))
            {
                names.Add(properties.HostName + "." + properties.DomainName);
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or System.Net.Sockets.SocketException or PlatformNotSupportedException)
        {
            return names;
        }

        return names;
    }

    private static IReadOnlyCollection<IPAddress> LocalAddresses()
    {
        try
        {
            return
            [
                .. NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Select(a => a.Address),
            ];
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return [];
        }
    }
}
