using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Moz_Avalonia.Models;

namespace Moz_Avalonia.Services.Vpn;

/// <summary>
/// Finds the program a Linux launcher really runs. sing-box matches split-tunnel apps by the kernel's view of each
/// process (<c>/proc/&lt;pid&gt;/exe</c>), but desktop entries usually point at wrapper scripts:
/// <c>/usr/bin/microsoft-edge</c> runs <c>/opt/microsoft/msedge/msedge</c>, <c>/usr/bin/chromium</c> runs
/// <c>/usr/lib/chromium/chromium</c>, and every Flatpak app starts as <c>/usr/bin/flatpak</c> while its processes show
/// sandbox paths such as <c>/app/extra/chrome</c>. Rules built from the launcher never match.
/// </summary>
public static partial class LinuxExecutableResolver
{
    private const int MaxScriptHops = 4;
    private static readonly string[] FlatpakSkipDirs = ["lib", "lib64", "share", "include", "etc", "libexec", "manifest"];

    public sealed record Target(string Name, string Path);

    /// <summary>The ELF a host launcher ends up executing, or null when it is not a followable script.</summary>
    public static string? FollowLauncher(string? launcherPath)
    {
        if (string.IsNullOrWhiteSpace(launcherPath)) return null;
        var searchDirs = (Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin")
            .Split(':', StringSplitOptions.RemoveEmptyEntries);
        return Follow(launcherPath, p => p, searchDirs, 0);
    }

    /// <summary>
    /// The program a Flatpak app runs, as its processes report it (a sandbox path under <c>/app</c>).
    /// <paramref name="command"/> is the desktop entry's <c>--command=</c> value, or null for the app's default command.
    /// </summary>
    public static Target? ResolveFlatpak(string appId, string? command)
    {
        string? files = FlatpakFilesDir(appId);
        if (files is null) return null;

        if (string.IsNullOrWhiteSpace(command))
            command = ReadFlatpakDefaultCommand(appId);
        if (string.IsNullOrWhiteSpace(command)) return LargestFlatpakElf(files);

        string sandboxPath = command.StartsWith('/') ? command : "/app/bin/" + command;
        string? resolved = Follow(sandboxPath, p => FlatpakToHost(files, p), ["/app/bin"], 0);
        if (resolved is not null) return new Target(Path.GetFileName(resolved), resolved);

        // zypak/cobalt/python launchers cannot be followed statically; Chromium and Electron binaries are by far the
        // largest programs in their app, so pick that.
        return LargestFlatpakElf(files);
    }

    /// <summary>Executables of the running processes that belong to a Flatpak app (matched by its systemd scope).</summary>
    public static IReadOnlyList<string> FindRunningFlatpakExecutables(string appId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        string marker = $"app-flatpak-{appId}-";
        try
        {
            foreach (string procDir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(procDir), out _)) continue;
                try
                {
                    if (!File.ReadAllText(Path.Combine(procDir, "cgroup")).Contains(marker, StringComparison.Ordinal)) continue;
                    var exe = new FileInfo(Path.Combine(procDir, "exe")).LinkTarget;
                    if (!string.IsNullOrWhiteSpace(exe) && exe.StartsWith("/app/", StringComparison.Ordinal))
                        result.Add(exe);
                }
                catch { }
            }
        }
        catch { }
        return [.. result];
    }

    /// <summary>
    /// Adds the real programs behind each active Linux app rule, so rules saved from launchers (including rules saved
    /// before this resolver existed) match. Returns a copy; the user's saved settings are not changed.
    /// </summary>
    public static SplitTunnelSettings? ExpandForTunnel(SplitTunnelSettings? split)
    {
        if (split is null || !split.Enabled) return split;
        var copy = split.Clone();
        var extra = new List<SplitAppRule>();
        IReadOnlyList<DiscoveredApp>? installed = null;

        foreach (var rule in copy.GetActiveAppsForCurrentPlatform())
        {
            string? flatpakId = rule.FlatpakAppId;
            if (string.IsNullOrWhiteSpace(flatpakId) && string.Equals(rule.Identifier, "flatpak", StringComparison.Ordinal))
            {
                // Saved by an older build, which stored the flatpak launcher itself. Find the app again by its name.
                installed ??= new LinuxAppDiscoveryService().GetInstalledAppsAsync().GetAwaiter().GetResult();
                var match = installed.FirstOrDefault(a => a.FlatpakAppId is not null &&
                    string.Equals(a.DisplayName, rule.DisplayName, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    flatpakId = match.FlatpakAppId;
                    Add(match.Identifier, match.ExecutablePath);
                }
                else
                {
                    MozUtil.Logger.Log($"[LinuxTun] Split-tunnel app \"{rule.DisplayName}\" was saved as the flatpak launcher and could not be found again; re-add it in Split tunneling.");
                }
            }

            if (!string.IsNullOrWhiteSpace(flatpakId))
            {
                // Path-only rules: names such as "chrome" or "cobalt" are fine, but the sandbox also runs runtime tools
                // (/usr/bin/cat, xdg-dbus-proxy) whose names and paths match host programs, so only /app programs count.
                foreach (string exe in FindRunningFlatpakExecutables(flatpakId))
                    Add(string.Empty, exe);
                if (FlatpakFilesDir(flatpakId) is { } files && LargestFlatpakElf(files) is { } main)
                    Add(main.Name, main.Path);
                continue;
            }

            string? real = FollowLauncher(rule.ExecutablePath);
            if (real is not null && !string.Equals(real, rule.ExecutablePath, StringComparison.Ordinal))
                Add(Path.GetFileName(real), real);

            void Add(string name, string? path) => extra.Add(new SplitAppRule
            {
                Platform = rule.Platform,
                DisplayName = rule.DisplayName,
                Identifier = name,
                ExecutablePath = path,
                Enabled = true
            });
        }

        if (extra.Count > 0)
        {
            MozUtil.Logger.Log($"[LinuxTun] Split-tunnel apps resolved to: {string.Join(", ", extra.Select(e => e.ExecutablePath ?? e.Identifier).Distinct())}");
            copy.Apps.AddRange(extra);
        }
        return copy;
    }

    internal static string? FlatpakFilesDir(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId) || appId.Contains('/') || appId.Contains("..")) return null;
        foreach (string root in FlatpakAppRoots())
        {
            string dir = Path.Combine(root, appId, "current", "active", "files");
            if (Directory.Exists(dir)) return dir;
        }
        return null;
    }

    private static IEnumerable<string> FlatpakAppRoots()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home)) yield return Path.Combine(home, ".local", "share", "flatpak", "app");
        yield return "/var/lib/flatpak/app";
    }

    private static string? ReadFlatpakDefaultCommand(string appId)
    {
        foreach (string root in FlatpakAppRoots())
        {
            string metadata = Path.Combine(root, appId, "current", "active", "metadata");
            if (!File.Exists(metadata)) continue;
            try
            {
                foreach (string line in File.ReadLines(metadata))
                    if (line.StartsWith("command=", StringComparison.Ordinal)) return line[8..].Trim();
            }
            catch { }
        }
        return null;
    }

    private static string FlatpakToHost(string files, string sandboxPath) =>
        sandboxPath.StartsWith("/app/", StringComparison.Ordinal) ? files + sandboxPath[4..] : "/nonexistent" + sandboxPath;

    private static Target? LargestFlatpakElf(string files)
    {
        string? best = null;
        long bestSize = 0;
        void Scan(string dir, int depth)
        {
            if (depth > 4) return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    if (name.Contains(".so", StringComparison.Ordinal)) continue;
                    var info = new FileInfo(file);
                    if (info.LinkTarget is not null || info.Length <= bestSize) continue;
                    if ((info.UnixFileMode & UnixFileMode.UserExecute) == 0 || !IsElf(file)) continue;
                    best = file;
                    bestSize = info.Length;
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    if (depth == 0 && FlatpakSkipDirs.Contains(Path.GetFileName(sub))) continue;
                    if (new DirectoryInfo(sub).LinkTarget is not null) continue;
                    Scan(sub, depth + 1);
                }
            }
            catch { }
        }
        Scan(files, 0);
        if (best is null) return null;
        string sandbox = "/app" + best[files.Length..];
        return new Target(Path.GetFileName(sandbox), sandbox);
    }

    private static string? Follow(string path, Func<string, string> toHost, IReadOnlyList<string> searchDirs, int depth)
    {
        path = ResolveLinks(path, toHost);
        string host = toHost(path);
        if (!File.Exists(host)) return null;
        if (IsElf(host)) return path;
        if (depth >= MaxScriptHops || !IsScript(host)) return null;

        string[] lines;
        try
        {
            if (new FileInfo(host).Length > 256 * 1024) return null;
            lines = File.ReadAllLines(host);
        }
        catch { return null; }

        string scriptDir = Path.GetDirectoryName(path) ?? "/";
        var vars = new Dictionary<string, string>(StringComparer.Ordinal) { ["0"] = path };

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith('#')) continue;

            var assign = AssignmentRegex().Match(line);
            if (assign.Success)
            {
                string value = assign.Groups[2].Value.Trim();
                if (value.Contains("dirname", StringComparison.Ordinal)) value = scriptDir;
                else if (value.Contains("readlink", StringComparison.Ordinal) && value.Contains("$0", StringComparison.Ordinal)) value = path;
                else value = Expand(Unquote(value), vars);
                vars[assign.Groups[1].Value] = value;
                continue;
            }

            // "exec prog ..." or a plain "$HERE/prog" "$@" line (the Brave wrapper runs it without exec).
            var exec = ExecRegex().Match(line);
            string? commandText = exec.Success ? exec.Groups[1].Value
                : VariableCommandRegex().IsMatch(line) ? line : null;
            if (commandText is null) continue;

            var tokens = Tokenize(commandText);
            int i = 0;
            while (i < tokens.Count && tokens[i].StartsWith('-'))
                i += tokens[i] == "-a" ? 2 : 1;
            if (i >= tokens.Count) continue;
            string target = tokens[i];
            if (target.Length == 0 || target[0] is '<' or '>' || char.IsDigit(target[0]) && target.Contains('>')) continue;

            target = Expand(target, vars);
            if (target.Contains('$') || target.Contains('`')) continue;

            string? candidate = null;
            if (target.Contains('/'))
            {
                candidate = target.StartsWith('/') ? target : Path.GetFullPath(Path.Combine(scriptDir, target));
            }
            else
            {
                foreach (string dir in searchDirs)
                {
                    string full = Path.Combine(dir, target);
                    if (File.Exists(toHost(full))) { candidate = full; break; }
                }
            }
            if (candidate is null || string.Equals(candidate, path, StringComparison.Ordinal)) continue;

            string? result = Follow(candidate, toHost, searchDirs, depth + 1);
            if (result is not null) return result;
        }
        return null;
    }

    private static string ResolveLinks(string path, Func<string, string> toHost)
    {
        for (int i = 0; i < 16; i++)
        {
            string? target;
            try { target = new FileInfo(toHost(path)).LinkTarget; }
            catch { return path; }
            if (target is null) return path;
            path = target.StartsWith('/')
                ? target
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path) ?? "/", target));
        }
        return path;
    }

    private static string Expand(string text, IReadOnlyDictionary<string, string> vars) =>
        VariableRegex().Replace(text, m =>
        {
            string name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return vars.TryGetValue(name, out var value) ? value : m.Value;
        });

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            return value[1..^1];
        return value;
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';
        bool any = false;
        foreach (char c in text)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
            }
            else if (c is '"' or '\'') { quote = c; any = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any) tokens.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else current.Append(c);
        }
        if (current.Length > 0 || any) tokens.Add(current.ToString());
        return tokens;
    }

    private static bool IsElf(string hostPath) => StartsWith(hostPath, [0x7F, (byte)'E', (byte)'L', (byte)'F']);
    private static bool IsScript(string hostPath) => StartsWith(hostPath, [(byte)'#', (byte)'!']);

    private static bool StartsWith(string hostPath, byte[] magic)
    {
        try
        {
            using var stream = File.OpenRead(hostPath);
            Span<byte> buffer = stackalloc byte[4];
            int read = stream.Read(buffer[..magic.Length]);
            return read == magic.Length && buffer[..magic.Length].SequenceEqual(magic);
        }
        catch { return false; }
    }

    [GeneratedRegex(@"^(?:export\s+|readonly\s+|local\s+)?([A-Za-z_][A-Za-z0-9_]*)=(.*)$")]
    private static partial Regex AssignmentRegex();

    [GeneratedRegex(@"^exec\s+(.+)$")]
    private static partial Regex ExecRegex();

    [GeneratedRegex(@"^""?\$\{?[A-Za-z_][A-Za-z0-9_]*\}?/")]
    private static partial Regex VariableCommandRegex();

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}|\$([A-Za-z_][A-Za-z0-9_]*|0)")]
    private static partial Regex VariableRegex();
}
