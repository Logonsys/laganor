using System.Buffers.Binary;
using System.Globalization;
using Laganor.Core;
using Laganor.Core.Secrets;
using Laganor.Platform;
using Microsoft.Extensions.DependencyInjection;

if (args is not [var name, var countText]
    || !int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
{
    return 2;
}

var services = new ServiceCollection().AddLaganorCore().AddLaganorPlatform();
using var provider = services.BuildServiceProvider();
var store = provider.GetRequiredService<ISecretStore>();
for (var i = 0; i < count; i++)
{
    store.Update(name, current =>
    {
        var value = current is null ? 0 : BinaryPrimitives.ReadInt32BigEndian(current);
        var next = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(next, value + 1);
        return next;
    });
}

return 0;
