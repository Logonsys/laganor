using System.Globalization;
using System.Resources;

namespace Laganor.Notifications;

public static class NotificationText
{
    private static readonly ResourceManager _resources = new("Laganor.Notifications.Resources.NotificationText", typeof(NotificationText).Assembly);

    public static string Get(string name, CultureInfo culture, params object?[] arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(culture);
        var text = _resources.GetString(name, culture) ?? name;
        return arguments.Length == 0 ? text : string.Format(culture, text, arguments);
    }

    public static string? Find(string name, CultureInfo culture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(culture);
        return _resources.GetString(name, culture);
    }

    public static string Plural(string name, long count, CultureInfo culture, params object?[] arguments)
        => Get(name + (count == 1 ? ".one" : ".other"), culture, arguments);
}
