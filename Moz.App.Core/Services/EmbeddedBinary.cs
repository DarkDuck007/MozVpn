using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace Moz.App.Core.Services;

internal static class EmbeddedBinary
{
    // CompressedResources.targets names each gzip stream <group>/<original SHA-256>/<filename>.
    // Debug builds, self-contained .NET bundles and the Windows test harness use plain resources.
    internal static bool ExtractIfChanged(Assembly assembly, string name, string path)
    {
        using var resource = assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        var parts = name.Split('/');
        var compressed = parts.Length == 3;
        var digest = compressed ? Convert.FromHexString(parts[1]) : SHA256.HashData(resource);
        if (File.Exists(path))
        {
            using var existing = File.OpenRead(path);
            if (SHA256.HashData(existing).AsSpan().SequenceEqual(digest))
                return false;
        }

        // A second instance must never see a partially written executable or shared library.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                resource.Position = 0;
                using var gzip = compressed ? new GZipStream(resource, CompressionMode.Decompress) : null;
                (gzip ?? resource).CopyTo(output);
                output.Position = 0;
                if (!SHA256.HashData(output).AsSpan().SequenceEqual(digest))
                    throw new InvalidDataException($"Checksum mismatch for {name}.");
            }
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
