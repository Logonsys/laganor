using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Laganor.Persistence;
using Microsoft.Net.Http.Headers;

namespace Laganor.Server.Api;

public static class ApiJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    public static void Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.NumberHandling = JsonNumberHandling.Strict;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false));
    }

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

public sealed record PageDto<T>(
    [property: JsonPropertyName("items")] IReadOnlyList<T> Items,
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("limit")] int Limit,
    [property: JsonPropertyName("total")] int Total);

public static class ApiPaging
{
    public static (int Offset, int Limit) Read(int? offset, int? limit)
    {
        var resolvedOffset = offset ?? 0;
        var resolvedLimit = limit ?? Paging.DefaultLimit;
        if (resolvedOffset < 0 || resolvedLimit < 1 || resolvedLimit > Paging.MaxLimit)
        {
            throw new ApiException(StatusCodes.Status400BadRequest, ApiCodes.PagingInvalid);
        }

        return (resolvedOffset, resolvedLimit);
    }

    public static PageDto<TOut> Map<TIn, TOut>(Page<TIn> page, Func<TIn, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(map);
        return new PageDto<TOut>([.. page.Items.Select(map)], page.Offset, page.Limit, page.TotalCount);
    }
}

public static class ETags
{
    public static string For(long version) => string.Create(CultureInfo.InvariantCulture, $"\"{version}\"");

    public static void Set(HttpResponse response, long version)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.ETag = For(version);
    }

    public static long RequireIfMatch(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers.IfMatch;
        if (values.Count == 0)
        {
            throw new ApiException(StatusCodes.Status428PreconditionRequired, ApiCodes.PreconditionRequired);
        }

        if (values.Count == 1
            && EntityTagHeaderValue.TryParse(values[0], out var tag)
            && !tag.IsWeak
            && tag.Tag.Length > 2
            && long.TryParse(tag.Tag.AsSpan(1, tag.Tag.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            return version;
        }

        throw new ApiException(StatusCodes.Status412PreconditionFailed, ApiCodes.PreconditionFailed);
    }
}
