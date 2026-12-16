namespace Laganor.Shares.Smb;

internal sealed class SmbProtocolException : Exception
{
    public SmbProtocolException()
    {
    }

    public SmbProtocolException(string message)
        : base(message)
    {
    }

    public SmbProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
