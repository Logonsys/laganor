namespace Laganor.Shares.Smb.Protocol;

internal static class NtStatus
{
    public const uint Success = 0x00000000;
    public const uint Pending = 0x00000103;
    public const uint BufferOverflow = 0x80000005;
    public const uint NoMoreFiles = 0x80000006;
    public const uint InvalidParameter = 0xC000000D;
    public const uint EndOfFile = 0xC0000011;
    public const uint MoreProcessingRequired = 0xC0000016;
    public const uint AccessDenied = 0xC0000022;
    public const uint ObjectNameNotFound = 0xC0000034;
    public const uint ObjectNameCollision = 0xC0000035;
    public const uint ObjectPathNotFound = 0xC000003A;
    public const uint SharingViolation = 0xC0000043;
    public const uint DeletePending = 0xC0000056;
    public const uint LogonFailure = 0xC000006D;
    public const uint AccountRestriction = 0xC000006E;
    public const uint InvalidLogonHours = 0xC000006F;
    public const uint InvalidWorkstation = 0xC0000070;
    public const uint PasswordExpired = 0xC0000071;
    public const uint AccountDisabled = 0xC0000072;
    public const uint DiskFull = 0xC000007F;
    public const uint FileIsADirectory = 0xC00000BA;
    public const uint NotSupported = 0xC00000BB;
    public const uint NetworkNameDeleted = 0xC00000C9;
    public const uint BadNetworkName = 0xC00000CC;
    public const uint DirectoryNotEmpty = 0xC0000101;
    public const uint NotADirectory = 0xC0000103;
    public const uint LogonTypeNotGranted = 0xC000015B;
    public const uint AccountExpired = 0xC0000193;
    public const uint UserSessionDeleted = 0xC0000203;
    public const uint PasswordMustChange = 0xC0000224;
    public const uint AccountLockedOut = 0xC0000234;
    public const uint NetworkSessionExpired = 0xC000035C;
}
