namespace Laganor.Core.Configuration;

public sealed class UpdateOptions
{
    public const int MaxFeedLength = 2048;

    public static string DefaultFeed { get; } = ProductInfo.SourceUrl + "/releases/latest/download/release.json";

    public bool Enabled { get; set; } = true;

    public string Feed { get; set; } = DefaultFeed;

    public static bool IsValidFeed(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Length <= MaxFeedLength
           && value == value.Trim()
           && Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && string.IsNullOrEmpty(uri.UserInfo)
           && string.IsNullOrEmpty(uri.Fragment)
           && string.IsNullOrEmpty(uri.Query);

    public static Uri SignatureOf(Uri feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        var builder = new UriBuilder(feed);
        builder.Path += ".sig";
        return builder.Uri;
    }
}
