using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Moz.App.Core.Services.Vpn;

public static class BinaryExtractorService
{
    private static readonly object _syncLock = new();

    public static string GetBinDirectory()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string binDir = Path.Combine(baseDir, Moz.App.Core.Hosting.AppIdentity.DataFolderName, "bin");
        if (!Directory.Exists(binDir))
        {
            Directory.CreateDirectory(binDir);
        }
        return binDir;
    }

    public static string GetRunDirectory()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string runDir = Path.Combine(baseDir, Moz.App.Core.Hosting.AppIdentity.DataFolderName, "run");
        if (!Directory.Exists(runDir))
        {
            Directory.CreateDirectory(runDir);
        }
        return runDir;
    }

    public static string EnsureLinuxSingBoxExtracted()
    {
        string binDir = GetBinDirectory();
        string targetPath = Path.Combine(binDir, "sing-box");

        lock (_syncLock)
        {
            ExtractResourceIfNewer("linux-x64.sing-box", "sing-box", targetPath);
            try
            {
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    File.SetUnixFileMode(targetPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[BinaryExtractor] Failed setting Unix permissions on sing-box: {ex.Message}");
            }
        }

        return targetPath;
    }

    public static string EnsureLinuxSupervisorScript()
    {
        string binDir = GetBinDirectory();
        string scriptPath = Path.Combine(binDir, "moz-tun-run.sh");

        const string scriptContent = """
        #!/bin/sh
        # moz-tun-run.sh: Root supervisor for sing-box with Linux DNS redirect and graceful teardown on stdin EOF.
        export PATH="/usr/sbin:/sbin:/usr/bin:/bin:$PATH"
        DNS_PORT="$1"
        DNS_V6="$2"
        shift 2
        PID=""

        remove_dns_rules() {
            if command -v iptables >/dev/null 2>&1; then
                iptables -t nat -D OUTPUT -j MOZ_DNS 2>/dev/null || true
                iptables -t nat -F MOZ_DNS 2>/dev/null || true
                iptables -t nat -X MOZ_DNS 2>/dev/null || true
            fi
            if command -v ip6tables >/dev/null 2>&1; then
                ip6tables -t nat -D OUTPUT -j MOZ_DNS6 2>/dev/null || true
                ip6tables -t nat -F MOZ_DNS6 2>/dev/null || true
                ip6tables -t nat -X MOZ_DNS6 2>/dev/null || true
            fi
        }

        install_dns_rules() {
            if [ -z "$DNS_PORT" ] || [ "$DNS_PORT" -le 0 ] 2>/dev/null; then
                return
            fi
            if command -v iptables >/dev/null 2>&1; then
                iptables -t nat -N MOZ_DNS 2>/dev/null || iptables -t nat -F MOZ_DNS
                iptables -t nat -A MOZ_DNS -m mark --mark 2022 -j RETURN
                iptables -t nat -A MOZ_DNS -p udp --dport 53 -j REDIRECT --to-ports "$DNS_PORT"
                iptables -t nat -A MOZ_DNS -p tcp --dport 53 -j REDIRECT --to-ports "$DNS_PORT"
                iptables -t nat -D OUTPUT -j MOZ_DNS 2>/dev/null || true
                iptables -t nat -I OUTPUT 1 -j MOZ_DNS
            fi
            if [ "$DNS_V6" = "1" ] && command -v ip6tables >/dev/null 2>&1; then
                ip6tables -t nat -N MOZ_DNS6 2>/dev/null || ip6tables -t nat -F MOZ_DNS6
                ip6tables -t nat -A MOZ_DNS6 -m mark --mark 2022 -j RETURN
                ip6tables -t nat -A MOZ_DNS6 -p udp --dport 53 -j REDIRECT --to-ports "$DNS_PORT"
                ip6tables -t nat -A MOZ_DNS6 -p tcp --dport 53 -j REDIRECT --to-ports "$DNS_PORT"
                ip6tables -t nat -D OUTPUT -j MOZ_DNS6 2>/dev/null || true
                ip6tables -t nat -I OUTPUT 1 -j MOZ_DNS6
            fi
        }

        remove_policy_rules() {
            if ! command -v ip >/dev/null 2>&1; then
                return
            fi
            for fam in -4 -6; do
                for p in $(ip "$fam" rule show 2>/dev/null | awk -F: '$1+0 >= 8900 && $1+0 <= 8961 { print $1+0 }' | sort -rn | uniq); do
                    while ip "$fam" rule del pref "$p" 2>/dev/null; do :; done
                done
            done
        }

        install_policy_rules() {
            if ! command -v ip >/dev/null 2>&1; then
                return
            fi
            remove_policy_rules

            # Anti-loop rules installed strictly before sing-box's auto_route rules (pref 9000+):
            # 1. Standard WireGuard (0xca6c) and Cloudflare WARP (0x100cf) outer encrypted packets
            #    must bypass moz-tun and go straight to physical egress.
            ip -4 rule add fwmark 0xca6c lookup main pref 8900 2>/dev/null || true
            ip -6 rule add fwmark 0xca6c lookup main pref 8900 2>/dev/null || true

            if [ -n "$(ip -4 route show table 65743 2>/dev/null)" ]; then
                ip -4 rule add fwmark 0x100cf lookup 65743 pref 8901 2>/dev/null || true
            else
                ip -4 rule add fwmark 0x100cf lookup main pref 8901 2>/dev/null || true
            fi
            ip -6 rule add fwmark 0x100cf lookup main pref 8901 2>/dev/null || true

            # 2. Discover any active VPN/WireGuard policy rules ("not from all fwmark <M> lookup <T>")
            #    so custom WireGuard fwmarks also bypass moz-tun, and sing-box's direct outbound
            #    (fwmark 2022) flows through active WireGuard tunnels instead of bypassing them.
            for fam in -4 -6; do
                ip "$fam" rule add fwmark 2022 lookup main suppress_prefixlength 0 pref 8949 2>/dev/null || true
                mark_pref=8902
                tbl_pref=8950
                for pair in $(ip "$fam" rule show 2>/dev/null | awk '/not from all fwmark / {
                    m=""; t="";
                    for (i=1; i<=NF; i++) {
                        if ($i=="fwmark") m=$(i+1);
                        if ($i=="lookup") t=$(i+1);
                    }
                    if (m!="" && t!="") print m ":" t
                }' | sort -u); do
                    m="${pair%%:*}"
                    t="${pair#*:}"
                    case "$m" in
                        0x7e6|2022|0xca6c|0x100cf) ;;
                        *)
                            if [ "$mark_pref" -lt 8945 ]; then
                                ip "$fam" rule add fwmark "$m" lookup main pref "$mark_pref" 2>/dev/null || true
                                mark_pref=$((mark_pref + 1))
                            fi
                            ;;
                    esac
                    case "$t" in
                        2022|main|local|default) ;;
                        *)
                            if [ "$tbl_pref" -lt 8959 ]; then
                                ip "$fam" rule add fwmark 2022 lookup "$t" pref "$tbl_pref" 2>/dev/null || true
                                tbl_pref=$((tbl_pref + 1))
                            fi
                            ;;
                    esac
                done
                ip "$fam" rule add fwmark 2022 lookup main pref 8960 2>/dev/null || true
                # 3. sing-box's own sockets must never fall through to its auto_route table (pref 9000+): with no route
                #    in main (e.g. no native IPv6), a "direct" dial would enter moz-tun, come back to sing-box as a new
                #    connection, be dialed direct again, and loop at 100% CPU. Fail it instead (apps fall back to IPv4).
                ip "$fam" rule add fwmark 2022 unreachable pref 8961 2>/dev/null || true
            done
        }

        cleanup() {
            remove_dns_rules
            remove_policy_rules
            if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
                kill -TERM "$PID" 2>/dev/null
                i=0
                while [ "$i" -lt 40 ] && kill -0 "$PID" 2>/dev/null; do
                    sleep 0.1
                    i=$((i + 1))
                done
                if kill -0 "$PID" 2>/dev/null; then
                    kill -KILL "$PID" 2>/dev/null
                fi
                wait "$PID" 2>/dev/null
            fi

            ip link del moz-tun 2>/dev/null || true
        }
        trap cleanup EXIT INT TERM

        install_policy_rules
        "$@" &
        PID=$!
        install_dns_rules

        # Wait for EOF on stdin from parent app. When parent closes stdin or crashes, unblocks and tears down cleanly.
        cat >/dev/null

        cleanup
        """;

        lock (_syncLock)
        {
            File.WriteAllText(scriptPath, scriptContent.Replace("\r\n", "\n"));
            try
            {
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    File.SetUnixFileMode(scriptPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[BinaryExtractor] Failed setting Unix permissions on supervisor: {ex.Message}");
            }
        }

        return scriptPath;
    }

    public static (string SingBoxPath, string WintunPath) EnsureWindowsSingBoxExtracted()
    {
        string binDir = GetBinDirectory();
        string singBoxPath = Path.Combine(binDir, "sing-box.exe");
        string wintunPath = Path.Combine(binDir, "wintun.dll");

        lock (_syncLock)
        {
            ExtractResourceIfNewer("win-x64.sing-box.exe", "sing-box.exe", singBoxPath);
            ExtractResourceIfNewer("win-x64.wintun.dll", "wintun.dll", wintunPath);
        }

        return (singBoxPath, wintunPath);
    }

    private static void ExtractResourceIfNewer(string preferredSuffix, string fallbackSuffix, string destinationPath)
    {
        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames();
        var resourceName =
            names.FirstOrDefault(n => n.EndsWith(preferredSuffix, StringComparison.OrdinalIgnoreCase)) ??
            names.FirstOrDefault(n => n.EndsWith("." + fallbackSuffix, StringComparison.OrdinalIgnoreCase));

        if (resourceName == null)
        {
            if (File.Exists(destinationPath)) return;
            throw new FileNotFoundException($"Embedded resource ending with '{preferredSuffix}' was not found in assembly.");
        }

        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null) return;

        // Compare content, not just length: a rebuilt binary (e.g. a patched sing-box) can keep the same size.
        if (File.Exists(destinationPath) && new FileInfo(destinationPath).Length == stream.Length)
        {
            bool identical;
            using (var existing = File.OpenRead(destinationPath))
            {
                identical = System.Security.Cryptography.SHA256.HashData(existing)
                    .AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(stream));
            }
            if (identical)
                return;
            stream.Position = 0;
        }

        string tempPath = destinationPath + ".tmp";
        using (var destStream = File.Create(tempPath))
        {
            stream.CopyTo(destStream);
        }

        File.Move(tempPath, destinationPath, overwrite: true);
        MozUtil.Logger.Log($"[BinaryExtractor] Extracted {fallbackSuffix} to {destinationPath}");
    }
}
