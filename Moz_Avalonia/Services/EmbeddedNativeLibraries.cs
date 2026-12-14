#if !ANDROID
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Moz.App.Core.Services;

namespace Moz_Avalonia.Services;

/// <summary>
/// Lets the Linux NativeAOT build ship as one file. A NativeAOT executable cannot dlopen a library from inside
/// itself, so the build embeds libSkiaSharp/libHarfBuzzSharp as "native/*" resources (see Moz_Avalonia.csproj)
/// and this unpacks them once into the per-user cache, then answers .NET's unmanaged-library fallback with them.
/// Builds that ship the libraries next to the executable (JIT single-file, Windows, dev) have no such resources,
/// and this is a no-op.
/// </summary>
internal static class EmbeddedNativeLibraries
{
    private const string Prefix = "native/";

    public static void Install()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var assembly = typeof(EmbeddedNativeLibraries).Assembly;
            var names = assembly.GetManifestResourceNames().Where(x => x.StartsWith(Prefix, StringComparison.Ordinal)).ToArray();
            if (names.Length == 0) return;

            // The names include the original SHA-256 digests. A library update gets a fresh
            // directory without having to inflate either library on a cache hit.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", names.Order(StringComparer.Ordinal))));
            var directory = Path.Combine(CacheRoot(), "MozVpn", "native", Convert.ToHexStringLower(key.AsSpan(0, 8)));
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var file = Path.GetFileName(name);
                var path = Path.Combine(directory, file);
                EmbeddedBinary.ExtractIfChanged(assembly, name, path);
                paths[file] = path;
            }

            AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, libraryName) =>
            {
                foreach (var (file, path) in paths)
                {
                    // DllImport("libSkiaSharp") asks for "libSkiaSharp"; also accept the full file name.
                    if (libraryName == file || libraryName == Path.GetFileNameWithoutExtension(file))
                        return LoadIsolated(path);
                }
                return IntPtr.Zero;
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"MozVpn: could not unpack bundled native libraries: {ex.Message}");
        }
    }

    private const int RtldNow = 0x002, RtldDeepBind = 0x008;

    [DllImport("libc.so.6", EntryPoint = "dlopen")]
    private static extern IntPtr DlOpen(string fileName, int flags);

    /// <summary>
    /// RTLD_DEEPBIND makes the bundled library resolve its own hb_*/FT_* symbols first. Without it, when the
    /// distro's libharfbuzz is already loaded (e.g. via freetype while fontconfig builds a cold cache), the
    /// bundled libHarfBuzzSharp's internal calls bind to the system copy and abort with "free(): invalid pointer".
    /// </summary>
    private static IntPtr LoadIsolated(string path)
    {
        try
        {
            var handle = DlOpen(path, RtldNow | RtldDeepBind);
            if (handle != IntPtr.Zero) return handle;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return NativeLibrary.Load(path);
    }

    private static string CacheRoot()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg)) return xdg;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
    }
}
#endif
