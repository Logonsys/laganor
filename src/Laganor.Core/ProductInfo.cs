using System.Reflection;

namespace Laganor.Core;

public static class ProductInfo
{
    private static readonly Assembly _assembly = typeof(ProductInfo).Assembly;

    public static string Name { get; } =
        _assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? "Laganor";

    public static string Version { get; } =
        _assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? _assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    public const string License = "AGPL-3.0-only";

    public static string SourceUrl { get; } = string.Join("/", "https:", string.Empty, "github.com", "logonsys", "laganor");
}
