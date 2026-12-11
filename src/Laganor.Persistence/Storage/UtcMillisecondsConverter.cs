using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Laganor.Persistence.Storage;

public sealed class UtcMillisecondsConverter : ValueConverter<DateTimeOffset, long>
{
    public UtcMillisecondsConverter()
        : base(value => ToStored(value), stored => FromStored(stored))
    {
    }

    public static long ToStored(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    public static DateTimeOffset FromStored(long stored) => DateTimeOffset.FromUnixTimeMilliseconds(stored);

    public static DateTimeOffset Truncate(DateTimeOffset value) => FromStored(ToStored(value));
}
