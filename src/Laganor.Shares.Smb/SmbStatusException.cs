using System.Globalization;

namespace Laganor.Shares.Smb;

internal sealed class SmbStatusException : Exception
{
    public SmbStatusException()
    {
    }

    public SmbStatusException(string message)
        : base(message)
    {
    }

    public SmbStatusException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SmbStatusException(uint status, string operation)
        : base(string.Create(CultureInfo.InvariantCulture, $"{operation} failed with status 0x{status:X8}."))
    {
        Status = status;
    }

    public uint Status { get; }
}
