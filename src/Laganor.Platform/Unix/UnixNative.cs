using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Laganor.Platform.Unix;

[UnsupportedOSPlatform("windows")]
internal static partial class UnixNative
{
    private const string LibC = "libc";
    private const int AtFdCwd = -100;
    private const uint StatxMode = 0x2;
    private const uint StatxUid = 0x8;
    private const int StatxBufferSize = 256;
    private const int StatxMaskOffset = 0;
    private const int StatxUidOffset = 20;

    private static readonly string[] _linuxCandidates =
    [
        "libc.so.6",
        "libc.musl-x86_64.so.1",
        "libc.musl-aarch64.so.1",
        "libc.so",
    ];

    private static readonly string[] _macCandidates = ["/usr/lib/libSystem.B.dylib"];

    private static int _resolverInstalled;

    public static uint EffectiveUserId()
    {
        EnsureResolver();
        return GetEffectiveUserId();
    }

    public static bool TryGetOwnerWithStatx(string path, out uint owner)
    {
        owner = 0;
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        EnsureResolver();
        Span<byte> buffer = stackalloc byte[StatxBufferSize];
        buffer.Clear();
        try
        {
            if (Statx(AtFdCwd, path, 0, StatxUid | StatxMode, buffer) != 0)
            {
                return false;
            }
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }

        if ((MemoryMarshal.Read<uint>(buffer[StatxMaskOffset..]) & StatxUid) == 0)
        {
            return false;
        }

        owner = MemoryMarshal.Read<uint>(buffer[StatxUidOffset..]);
        return true;
    }

    [LibraryImport(LibC, EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();

    [LibraryImport(LibC, EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directoryDescriptor, string path, int flags, uint mask, Span<byte> buffer);

    private static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref _resolverInstalled, 1) == 0)
        {
            NativeLibrary.SetDllImportResolver(typeof(UnixNative).Assembly, Resolve);
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibC, StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        foreach (var candidate in OperatingSystem.IsMacOS() ? _macCandidates : _linuxCandidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }
}
