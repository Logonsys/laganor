namespace Laganor.Persistence.Storage;

public static class ServerProfileLimits
{
    public const int MaxNameLength = 128;
    public const int MaxEngineLength = 32;
    public const int MaxHostLength = 255;
    public const int MaxUserNameLength = 128;
    public const int MaxPathLength = 1024;
    public const int MaxStoragePrefixLength = 256;
    public const int MaxCronLength = 128;
    public const int MinConnectTimeoutSeconds = 1;
    public const int MaxConnectTimeoutSeconds = 600;
    public const int MaxDatabaseNames = 1000;
    public const int MaxDatabaseNameLength = 256;
    public const int MaxEngineSettings = 100;
    public const int MaxEngineSettingKeyLength = 64;
    public const int MaxEngineSettingValueLength = 4096;
    public const int MaxStorageTargets = 32;
}

public static class IdentityLimits
{
    public const int IdLength = 32;
    public const int MaxPasswordHashLength = 256;
    public const int MaxRoleLength = 32;
    public const int MaxAddressLength = 64;
    public const int MaxUserAgentLength = 256;
    public const int MaxTokenNameLength = 100;
    public const int MaxTokenPrefixLength = 16;
    public const int TokenHashLength = 32;
    public const int MaxTokensPerUser = 100;
    public const int MaxLanguageLength = 8;
    public const int MaxExternalIssuerLength = 512;
    public const int MaxExternalSubjectLength = 255;
}

public static class AuditLimits
{
    public const int MaxActorLength = 256;
    public const int MaxActionLength = 128;
    public const int MaxTargetLength = 256;
    public const int MaxSourceAddressLength = 64;
    public const int MaxDetailLength = 4096;
}

public static class CatalogLimits
{
    public const int MaxArtifactIdLength = 64;
}
