using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MozUtil.Net
{
    /// <summary>
    /// Ties a socket to one interface. Binding to the interface's address alone is not enough: with two interfaces on the
    /// same subnet Linux still routes everything out of the one with the better metric.
    /// </summary>
    public static class NetworkPathBinder
    {
        private static volatile bool _refused;

        /// <summary>False where interfaces cannot be chosen per socket; connections then use the system's routing.</summary>
        public static bool IsSupported => !_refused && (
            NetworkPathPlatform.Current is { } platform
                ? platform.IsBindingSupported
                : !OperatingSystem.IsAndroid() && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()));

        /// <summary>
        /// Binds a new, unconnected socket to <paramref name="path"/>. Throws when the interface cannot be used (for example
        /// because it just disappeared).
        /// </summary>
        public static void Bind(Socket socket, NetworkPath path)
        {
            Restrict(socket, path);
            if (NetworkPathPlatform.Current != null || !OperatingSystem.IsWindows())
                return;
            IPAddress? address = socket.AddressFamily == AddressFamily.InterNetworkV6 ? path.Address6 : path.Address4;
            if (address != null) socket.Bind(new IPEndPoint(address, 0));
        }

        /// <summary>
        /// Ties the socket to the interface without binding it to an address, for code that binds it itself. Also works on a
        /// socket that is already in use (not a connected TCP one).
        /// </summary>
        public static void Restrict(Socket socket, NetworkPath path)
        {
            if (NetworkPathPlatform.Current is { } platform)
            {
                platform.Bind(socket, path);
                return;
            }
            if (OperatingSystem.IsLinux())
            {
                const int SolSocket = 1, SoBindToDevice = 25;
                try
                {
                    socket.SetRawSocketOption(SolSocket, SoBindToDevice, Encoding.ASCII.GetBytes(path.Name + "\0"));
                }
                catch (SocketException ex)
                {
                    const int EPERM = 1, ENOPROTOOPT = 92;
                    if (ex.ErrorCode is EPERM or ENOPROTOOPT || ex.SocketErrorCode is SocketError.AccessDenied or SocketError.ProtocolOption)
                    {
                        // Kernels before 5.7 want CAP_NET_RAW for this.
                        _refused = true;
                        Logger.Log("[Net] This system does not let MozVPN pick the interface per socket; using the system's routing.");
                    }
                    throw new SocketException(ex.ErrorCode);
                }
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                const int IpUnicastIf = 31, Ipv6UnicastIf = 31;
                if (socket.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    // IPv6 takes the index in host byte order, IPv4 in network byte order.
                    socket.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)Ipv6UnicastIf, path.Index6);
                }
                else
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIf, IPAddress.HostToNetworkOrder(path.Index4));
                }
                return;
            }
            throw new PlatformNotSupportedException();
        }
    }
}
