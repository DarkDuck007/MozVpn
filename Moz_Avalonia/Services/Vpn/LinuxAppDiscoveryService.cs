using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Moz_Avalonia.Services.Vpn;

public sealed class LinuxAppDiscoveryService : IAppDiscoveryService
{
    private static readonly string[] DesktopDirs =
    [
        "/usr/share/applications",
        "/usr/local/share/applications",
        "/var/lib/flatpak/exports/share/applications",
        "/var/lib/snapd/desktop/applications"
    ];

    public Task<IReadOnlyList<DiscoveredApp>> GetInstalledAppsAsync(bool includeSystem = false, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredApp>>(() =>
        {
            string? selfPath = Environment.ProcessPath;
            string? selfName = string.IsNullOrWhiteSpace(selfPath) ? null : Path.GetFileName(selfPath);

            var dirs = new List<string>(DesktopDirs);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                dirs.Add(Path.Combine(home, ".local", "share", "applications"));
                dirs.Add(Path.Combine(home, ".local", "share", "flatpak", "exports", "share", "applications"));
            }

            var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(':', StringSplitOptions.RemoveEmptyEntries);

            var byKey = new Dictionary<string, DiscoveredApp>(StringComparer.OrdinalIgnoreCase);

            foreach (string dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) continue;

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.desktop", SearchOption.TopDirectoryOnly); }
                catch { continue; }

                foreach (string file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var app = TryParseDesktopFile(file, pathDirs, selfName, selfPath);
                    if (app is null) continue;

                    string key = app.ExecutablePath ?? app.Identifier;
                    byKey.TryAdd(key, app);
                }
            }

            return byKey.Values
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public Task<IReadOnlyList<DiscoveredApp>> GetRunningAppsAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredApp>>(() =>
        {
            string? selfPath = Environment.ProcessPath;
            string? selfName = string.IsNullOrWhiteSpace(selfPath) ? null : Path.GetFileName(selfPath);
            int selfPid = Environment.ProcessId;

            var byKey = new Dictionary<string, DiscoveredApp>(StringComparer.OrdinalIgnoreCase);

            if (!Directory.Exists("/proc")) return [];

            foreach (string procDir in Directory.EnumerateDirectories("/proc"))
            {
                ct.ThrowIfCancellationRequested();
                string dirName = Path.GetFileName(procDir);
                if (!int.TryParse(dirName, out int pid) || pid == selfPid) continue;

                string? exePath = null;
                try
                {
                    var target = File.ResolveLinkTarget(Path.Combine(procDir, "exe"), returnFinalTarget: true);
                    exePath = target?.FullName;
                }
                catch { }

                string? comm = null;
                try
                {
                    string commPath = Path.Combine(procDir, "comm");
                    if (File.Exists(commPath))
                        comm = File.ReadAllText(commPath).Trim();
                }
                catch { }

                // Skip kernel threads (no exe) and empty entries
                if (string.IsNullOrWhiteSpace(exePath) && string.IsNullOrWhiteSpace(comm))
                    continue;
                if (string.IsNullOrWhiteSpace(exePath))
                    continue;

                string name = Path.GetFileName(exePath);
                if (string.IsNullOrWhiteSpace(name)) name = comm ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                if (string.Equals(name, selfName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(exePath, selfPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                string display = !string.IsNullOrWhiteSpace(comm) && !string.Equals(comm, name, StringComparison.OrdinalIgnoreCase)
                    ? $"{comm} ({name})"
                    : name;

                byKey.TryAdd(exePath, new DiscoveredApp(display, name, exePath, IsRunning: true));
            }

            return byKey.Values
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    private static DiscoveredApp? TryParseDesktopFile(string file, string[] pathDirs, string? selfName, string? selfPath)
    {
        try
        {
            bool inEntry = false;
            string? name = null;
            string? exec = null;
            bool noDisplay = false;
            bool hidden = false;

            foreach (string rawLine in File.ReadLines(file))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                if (line[0] == '[' && line[^1] == ']')
                {
                    if (inEntry) break;
                    inEntry = string.Equals(line, "[Desktop Entry]", StringComparison.Ordinal);
                    continue;
                }

                if (!inEntry) continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();

                if (key == "Name" && name == null) name = val;
                else if (key == "Exec" && exec == null) exec = val;
                else if (key == "NoDisplay" && val.Equals("true", StringComparison.OrdinalIgnoreCase)) noDisplay = true;
                else if (key == "Hidden" && val.Equals("true", StringComparison.OrdinalIgnoreCase)) hidden = true;
            }

            if (noDisplay || hidden || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exec))
                return null;

            string? command = ExtractExecutableFromExec(exec);
            if (string.IsNullOrWhiteSpace(command)) return null;

            if (Path.GetFileName(command) == "flatpak")
                return TryParseFlatpakExec(name, exec);

            string? resolvedPath = ResolveOnPath(command, pathDirs);

            // Snap launchers are symlinks to /usr/bin/snap; the app runs from a versioned /snap/<name>/<rev>/ path,
            // so only its process name is usable.
            if (command.StartsWith("/snap/bin/", StringComparison.Ordinal) || resolvedPath?.EndsWith("/snap", StringComparison.Ordinal) == true)
            {
                string snapName = Path.GetFileName(command).Split('.')[^1];
                return string.IsNullOrWhiteSpace(snapName) ? null : new DiscoveredApp(name, snapName, null);
            }

            // Desktop entries usually start wrapper scripts (microsoft-edge -> msedge, chromium -> /usr/lib/chromium/chromium);
            // sing-box only ever sees the program the script finally executes.
            resolvedPath = LinuxExecutableResolver.FollowLauncher(resolvedPath) ?? resolvedPath;
            string identifier = Path.GetFileName(resolvedPath ?? command);
            if (string.IsNullOrWhiteSpace(identifier)) return null;

            // Skip generic shell/flatpak wrappers as identifiers when no deeper binary is known
            if (string.Equals(identifier, "sh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identifier, "bash", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identifier, "env", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.Equals(identifier, selfName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(resolvedPath, selfPath, StringComparison.OrdinalIgnoreCase))
                return null;

            return new DiscoveredApp(name, identifier, resolvedPath);
        }
        catch
        {
            return null;
        }
    }

    private static DiscoveredApp? TryParseFlatpakExec(string displayName, string exec)
    {
        var tokens = TokenizeExec(exec);
        int run = tokens.IndexOf("run");
        if (run < 0) return null;
        string? command = null;
        string? appId = null;
        for (int i = run + 1; i < tokens.Count; i++)
        {
            string tok = tokens[i];
            if (tok.StartsWith("--command=", StringComparison.Ordinal)) command = tok["--command=".Length..];
            else if (tok.StartsWith('-')) continue;
            else { appId = tok; break; }
        }
        if (string.IsNullOrWhiteSpace(appId)) return null;

        var target = LinuxExecutableResolver.ResolveFlatpak(appId, command);
        return target is null
            ? new DiscoveredApp(displayName, appId, null, FlatpakAppId: appId)
            : new DiscoveredApp(displayName, target.Name, target.Path, FlatpakAppId: appId);
    }

    private static string? ExtractExecutableFromExec(string exec)
    {
        var tokens = TokenizeExec(exec);
        int i = 0;
        while (i < tokens.Count)
        {
            string tok = tokens[i];
            if (tok == "env" || tok == "/usr/bin/env")
            {
                i++;
                while (i < tokens.Count && tokens[i].Contains('=')) i++;
                continue;
            }
            if (tok.Contains('=') && !tok.StartsWith('/'))
            {
                i++;
                continue;
            }
            return tok;
        }
        return null;
    }

    private static List<string> TokenizeExec(string exec)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';

        for (int i = 0; i < exec.Length; i++)
        {
            char c = exec[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
            }
            else if (c == '"' || c == '\'')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            result.Add(current.ToString());

        return result;
    }

    private static string? ResolveOnPath(string command, string[] pathDirs)
    {
        try
        {
            string? candidate = null;
            if (Path.IsPathRooted(command))
            {
                if (File.Exists(command)) candidate = command;
            }
            else
            {
                foreach (string dir in pathDirs)
                {
                    string full = Path.Combine(dir, command);
                    if (File.Exists(full))
                    {
                        candidate = full;
                        break;
                    }
                }
            }

            if (candidate is null) return null;

            try
            {
                var target = File.ResolveLinkTarget(candidate, returnFinalTarget: true);
                if (target != null && File.Exists(target.FullName))
                    return target.FullName;
            }
            catch { }

            return candidate;
        }
        catch
        {
            return null;
        }
    }
}
