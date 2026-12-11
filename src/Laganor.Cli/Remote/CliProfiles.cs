using System.Text.Json;
using System.Text.Json.Serialization;
using Laganor.Core.Platform;

namespace Laganor.Cli.Remote;

internal enum CliAuthKind
{
    Token,
    Session,
}

internal sealed record CliProfile
{
    public required string Name { get; init; }

    public required Uri Server { get; init; }

    public string? CaFile { get; init; }

    public CliAuthKind Auth { get; init; }

    public string? UserName { get; init; }

    public string? Role { get; init; }

    public DateTimeOffset SignedInUtc { get; init; }
}

internal sealed record CliProfileDocument
{
    public int Version { get; init; } = 1;

    public string? Default { get; init; }

    public List<CliProfile> Profiles { get; init; } = [];
}

internal sealed class CliProfiles
{
    public const string FileName = "profiles.json";
    public const string DefaultProfile = "default";
    public const string ProfileVariable = "LAGANOR_PROFILE";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };

    private readonly IUserCredentialStore _credentials;

    public CliProfiles(IUserCredentialStore credentials)
    {
        _credentials = credentials;
    }

    public string Location => _credentials.Location;

    public static string CredentialName(string profile) => "profile-" + profile;

    public static bool IsValidName(string name)
        => UserCredentialNames.IsValid(CredentialName(name)) && name.Length <= 40;

    public CliProfileDocument Read()
    {
        var path = Path.Combine(Location, FileName);
        if (!File.Exists(path))
        {
            return new CliProfileDocument();
        }

        try
        {
            return JsonSerializer.Deserialize<CliProfileDocument>(File.ReadAllText(path), _json) ?? new CliProfileDocument();
        }
        catch (JsonException ex)
        {
            throw new CliFailure(ExitCodes.IoError, TextKeys.ErrorProfilesFile, [path], ex);
        }
    }

    public void Write(CliProfileDocument document)
    {
        Directory.CreateDirectory(Location);
        var path = Path.Combine(Location, FileName);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document, _json));
        File.Move(temp, path, overwrite: true);
    }

    public string Resolve(string? requested, Func<string, string?> environment)
    {
        var name = requested ?? environment(ProfileVariable) ?? Read().Default ?? DefaultProfile;
        if (!IsValidName(name))
        {
            throw OptionParser.Usage(TextKeys.ErrorProfileName);
        }

        return name;
    }

    public CliProfile? Find(string name) => Read().Profiles.FirstOrDefault(p => p.Name == name);

    public void Save(CliProfile profile, ReadOnlySpan<byte> credential)
    {
        _credentials.Save(CredentialName(profile.Name), credential);
        var document = Read();
        var profiles = document.Profiles.Where(p => p.Name != profile.Name).Append(profile).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
        Write(document with { Profiles = profiles, Default = document.Default ?? profile.Name });
    }

    public byte[]? Credential(string name) => _credentials.Load(CredentialName(name));

    public bool Remove(string name)
    {
        var removed = _credentials.Delete(CredentialName(name));
        var document = Read();
        if (document.Profiles.RemoveAll(p => p.Name == name) > 0)
        {
            removed = true;
            Write(document with { Default = document.Default == name ? document.Profiles.FirstOrDefault()?.Name : document.Default });
        }

        return removed;
    }
}
