namespace Laganor.Core.Updates;

public static class ReleaseKeys
{
    public const string Active = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEZMbhJrDc92J8DzAxUK5DGYKOx8PE
        g1bjUyw1YAT3/beycRwIhhqzMiCK1Ow1fRFqezReHL3cUNsXYSJVAi3txw==
        -----END PUBLIC KEY-----
        """;

    public const string Spare = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE2dleAiNCb4U5uKKFdZtco2b231+G
        9NfoLaNqmFVvvCP4hLWzZ4x9VYeVboxLVpL+0pCdTbpz5pPN3Fbq7kNbFQ==
        -----END PUBLIC KEY-----
        """;

    public static IReadOnlyList<string> Trusted { get; } = [Active, Spare];
}
