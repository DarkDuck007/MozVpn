using System;
using System.Collections.Generic;
using System.Linq;

namespace MozUtil.NatUtils
{
    /// <summary>
    /// One "way" to open an MPRoam stream route, written in the server-line route grammar of
    /// <see cref="MPRoamEndpoint.TryParse"/> (<c>tcp=993</c>, <c>tcp=host:993</c>, <c>ws=wss://host/path@sni=..</c>).
    /// Placeholders: <c>{ws}</c> is the profile's WebSocket URL or path (the type is skipped when there is none),
    /// <c>{host}</c> the server's host.
    /// </summary>
    public sealed class MPRoamRouteType
    {
        public MPRoamRouteType(string name, string spec)
        {
            Name = name;
            Spec = spec;
        }

        public string Name { get; }
        public string Spec { get; }

        public override string ToString() => $"{Name} ({Spec})";
    }

    /// <summary>
    /// The stream route types an MPRoam client rotates through. The order is the rotation order: every dial (first
    /// connect, retry after a failure, replacement after a rotation or a too-slow verdict) takes the next entry, so the
    /// connections spread over every way that works. Edit <see cref="Default"/> (or pass another list) to change
    /// ports or add ways.
    /// </summary>
    public static class MPRoamRouteTypes
    {
        public const string WebSocketPlaceholder = "{ws}";
        public const string HostPlaceholder = "{host}";
        /// <summary>Selection keyword for <see cref="Default"/>.</summary>
        public const string DefaultSelection = "default";

        /// <summary>
        /// Built-in rotation: the WebSocket route (normally wss on 443 through nginx), then raw TCP (length-prefixed
        /// frames, no WebSocket) on ports that are often left open. The server listens on the TCP ones with
        /// <c>MOZ_MPROAM_TCP_PORTS</c>.
        /// </summary>
        public static List<MPRoamRouteType> Default { get; } = new List<MPRoamRouteType>
        {
            new MPRoamRouteType("wss", "ws=" + WebSocketPlaceholder),
            new MPRoamRouteType("tcp993", "tcp=993"),
            new MPRoamRouteType("tcp123", "tcp=123"),
            new MPRoamRouteType("tcp554", "tcp=554"),
            new MPRoamRouteType("tcp4381", "tcp=4381"),
            new MPRoamRouteType("tcp5004", "tcp=5004"),
            new MPRoamRouteType("tcp7070", "tcp=7070"),
            new MPRoamRouteType("tcp8554", "tcp=8554"),
        };

        /// <summary>
        /// Turns a selection into server-line route specs, in order, without duplicates. The selection is a list
        /// separated by commas, semicolons or whitespace of: <c>default</c> (every type in <paramref name="types"/>),
        /// a type name (<c>wss</c>, <c>tcp993</c>), or a raw spec (<c>tcp=8443</c>, <c>ws=wss://edge/mproam@sni=..</c>).
        /// <c>up=host</c> and <c>down=host</c> are not routes: they open the upstream / downstream connections of all routes
        /// at that address (<see cref="MPRoamEndpoint.SplitByDirection"/>). No routes means <c>default</c>.
        /// </summary>
        /// <param name="webSocket">Replaces <c>{ws}</c>: a path such as <c>/mproam</c> or a full ws:// / wss:// URL.</param>
        /// <param name="host">Replaces <c>{host}</c>; specs that need it are skipped when it is empty.</param>
        public static List<string> ExpandSpecs(string? selection, string? webSocket, string? host = null,
            IReadOnlyList<MPRoamRouteType>? types = null)
        {
            types ??= Default;
            var specs = new List<string>();
            var tokens = string.IsNullOrWhiteSpace(selection)
                ? new[] { DefaultSelection }
                : selection.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.All(IsDirectionHost))
                tokens = tokens.Prepend(DefaultSelection).ToArray();

            foreach (string token in tokens)
            {
                if (token.Equals(DefaultSelection, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (MPRoamRouteType type in types)
                        Add(type.Spec);
                    continue;
                }
                MPRoamRouteType? named = types.FirstOrDefault(t => t.Name.Equals(token, StringComparison.OrdinalIgnoreCase));
                if (named != null)
                    Add(named.Spec);
                else if (token.Contains('='))
                    Add(token);
                else
                    Logger.Log($"[MPRoam] Unknown stream route type '{token}' ignored.");
            }
            return specs;

            void Add(string spec)
            {
                if (spec.Contains(WebSocketPlaceholder))
                {
                    if (string.IsNullOrWhiteSpace(webSocket))
                        return;
                    spec = spec.Replace(WebSocketPlaceholder, webSocket!.Trim());
                }
                if (spec.Contains(HostPlaceholder))
                {
                    if (string.IsNullOrWhiteSpace(host))
                        return;
                    spec = spec.Replace(HostPlaceholder, host!.Trim());
                }
                if (!specs.Contains(spec, StringComparer.OrdinalIgnoreCase))
                    specs.Add(spec);
            }
        }

        /// <summary>Whether a selection entry is <c>up=host</c> or <c>down=host</c>.</summary>
        public static bool IsDirectionHost(string token) =>
            (token.StartsWith("up=", StringComparison.OrdinalIgnoreCase) || token.StartsWith("down=", StringComparison.OrdinalIgnoreCase)) &&
            Uri.CheckHostName(token[(token.IndexOf('=') + 1)..].Trim('[', ']')) != UriHostNameType.Unknown;

        /// <summary>The TCP ports of <see cref="Default"/> (for server setup and docs).</summary>
        public static IEnumerable<int> DefaultTcpPorts() =>
            Default.Select(t => t.Spec)
                .Where(s => s.StartsWith("tcp=", StringComparison.OrdinalIgnoreCase))
                .Select(s => int.TryParse(s.Substring(4), out int port) ? port : 0)
                .Where(p => p > 0);
    }
}
