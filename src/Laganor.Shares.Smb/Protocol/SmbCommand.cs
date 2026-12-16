namespace Laganor.Shares.Smb.Protocol;

internal enum SmbCommand : ushort
{
    Negotiate = 0x00,
    SessionSetup = 0x01,
    Logoff = 0x02,
    TreeConnect = 0x03,
    TreeDisconnect = 0x04,
    Create = 0x05,
    Close = 0x06,
    Flush = 0x07,
    Read = 0x08,
    Write = 0x09,
    Echo = 0x0D,
    QueryDirectory = 0x0E,
    QueryInfo = 0x10,
    SetInfo = 0x11,
}
