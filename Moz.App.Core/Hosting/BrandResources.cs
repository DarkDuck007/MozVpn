using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Moz.App.Core.Hosting;

/// <summary>Finds a resource by name suffix in the brand's assembly first, then in Moz.App.Core's defaults.</summary>
internal static class BrandResources
{
    public static Stream? Open(string suffix)
    {
        foreach (var assembly in new[] { AppIdentity.BrandResources, typeof(BrandResources).Assembly })
        {
            if (assembly is null) continue;
            var name = assembly.GetManifestResourceNames().FirstOrDefault(x => x.EndsWith(suffix, StringComparison.Ordinal));
            if (name is not null) return assembly.GetManifestResourceStream(name);
        }
        return null;
    }
}
