using System.Reflection;
using System.Security.Cryptography;
using Moz.App.Core.Services.Vpn;

namespace Moz.App.Core.Tests;

public sealed class EmbeddedBinaryTests
{
    [Fact]
    public void Desktop_build_contains_only_the_expected_helpers_and_repairs_its_cache()
    {
        TestEnvironment.UseFreshDataFolder();
        var rid = typeof(EmbeddedBinaryTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "TestRuntimeIdentifier").Value;
        var names = typeof(BinaryExtractorService).Assembly.GetManifestResourceNames();
        bool linux = string.IsNullOrEmpty(rid) || rid == "linux-x64";
        bool windows = string.IsNullOrEmpty(rid) || rid == "win-x64";
        Assert.Equal(linux, names.Any(n => n.EndsWith("sing-box", StringComparison.Ordinal)));
        Assert.Equal(windows, names.Any(n => n.EndsWith("sing-box.exe", StringComparison.Ordinal)));
        Assert.Equal(windows, names.Any(n => n.EndsWith("wintun.dll", StringComparison.Ordinal)));

        if (linux)
        {
            CheckCache(BinaryExtractorService.EnsureLinuxSingBoxExtracted);
            if (OperatingSystem.IsLinux())
                Assert.True(File.GetUnixFileMode(BinaryExtractorService.EnsureLinuxSingBoxExtracted()).HasFlag(UnixFileMode.UserExecute));
        }
        if (windows)
        {
            CheckCache(() => BinaryExtractorService.EnsureWindowsSingBoxExtracted().SingBoxPath);
            CheckCache(() => BinaryExtractorService.EnsureWindowsSingBoxExtracted().WintunPath);
        }
    }

    private static void CheckCache(Func<string> extract)
    {
        var path = extract();
        TestEnvironment.AssertIsolated(path);
        var expected = Digest(path);
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
        Assert.Equal(path, extract());
        Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(path));

        // An upgrade or damaged cache can change the contents while keeping the same file length.
        using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            var first = file.ReadByte();
            Assert.NotEqual(-1, first);
            file.Position = 0;
            file.WriteByte((byte)(first ^ 1));
        }
        Assert.Equal(expected, Digest(extract()));
    }

    private static byte[] Digest(string path)
    {
        using var file = File.OpenRead(path);
        return SHA256.HashData(file);
    }
}
