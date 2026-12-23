using System;
using System.Runtime.InteropServices;

namespace MozUtil.Net
{
    /// <summary>
    /// Whether an interface, address or route has changed since the last question. The kernel queues a message for each change
    /// on a netlink socket, and asking is a single read that never waits: no thread, and nothing wakes up while nothing changes.
    /// Listing all interfaces every second took milliseconds each time, more with virtual machines and containers.
    /// </summary>
    internal sealed class LinuxNetworkChanges
    {
        private const int AF_NETLINK = 16, SOCK_RAW = 3, SOCK_NONBLOCK = 0x800, SOCK_CLOEXEC = 0x80000, NETLINK_ROUTE = 0;
        private const int EAGAIN = 11, EINTR = 4;
        // RTMGRP_LINK, RTMGRP_IPV4_IFADDR, RTMGRP_IPV4_ROUTE, RTMGRP_IPV6_IFADDR, RTMGRP_IPV6_ROUTE
        private const uint Groups = 0x1 | 0x10 | 0x40 | 0x100 | 0x400;

        private readonly int _socket;
        private readonly byte[] _buffer = new byte[8192];

        private LinuxNetworkChanges(int socket) => _socket = socket;

        /// <summary>Null when the system does not allow it (a sandbox, for example); the interfaces are then listed regularly.</summary>
        public static LinuxNetworkChanges? TryOpen()
        {
            try
            {
                if (!OperatingSystem.IsLinux())
                    return null;
                int socket = Socket(AF_NETLINK, SOCK_RAW | SOCK_NONBLOCK | SOCK_CLOEXEC, NETLINK_ROUTE);
                if (socket < 0)
                    return null;
                var address = new SockAddrNl { Family = AF_NETLINK, Groups = Groups };
                if (Bind(socket, ref address, Marshal.SizeOf<SockAddrNl>()) == 0)
                    return new LinuxNetworkChanges(socket);
                Close(socket);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
            }
            return null;
        }

        /// <summary>Called by one thread at a time.</summary>
        public bool Any()
        {
            bool any = false;
            for (int i = 0; i < 1000; i++)
            {
                if ((long)Receive(_socket, _buffer, (nint)_buffer.Length, 0) > 0)
                {
                    any = true;
                    continue;
                }
                int error = Marshal.GetLastPInvokeError();
                if (error == EINTR)
                    continue;
                // Anything but "nothing there" means that changes were missed (ENOBUFS).
                if (error == EAGAIN)
                    return any;
                any = true;
            }
            return any;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SockAddrNl
        {
            public ushort Family;
            public ushort Pad;
            public uint Pid;
            public uint Groups;
        }

        [DllImport("libc", EntryPoint = "socket", SetLastError = true)]
        private static extern int Socket(int domain, int type, int protocol);
        [DllImport("libc", EntryPoint = "bind", SetLastError = true)]
        private static extern int Bind(int socket, ref SockAddrNl address, int length);
        [DllImport("libc", EntryPoint = "recv", SetLastError = true)]
        private static extern nint Receive(int socket, [Out] byte[] buffer, nint length, int flags);
        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int Close(int socket);
    }
}
