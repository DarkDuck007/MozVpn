using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;

namespace CFScan;

/// <summary>
/// Helper methods for parsing and enumerating valid IPv4 and IPv6 addresses
/// from single IPs, IP ranges, and CIDR notation.
/// </summary>
public static class IPHelpers
{
    /// <summary>
    /// Enumerates valid IP addresses from a single IP, an IP range (<c>start-end</c>),
    /// or CIDR notation (<c>ip/prefix</c>). Supports both IPv4 and IPv6.
    /// </summary>
    /// <param name="input">A single IP address, IP range, or CIDR block.</param>
    /// <param name="excludeNetworkAndBroadcast">
    /// For IPv4 CIDR blocks with prefix length &lt; 31, excludes the network and broadcast addresses when <see langword="true"/>.
    /// Ignored for IPv6 (which has no broadcast address), IPv4 /31 and /32, single IPs, and explicit ranges.
    /// </param>
    public static IEnumerable<IPAddress> Enumerate(string input, bool excludeNetworkAndBroadcast = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);

        ReadOnlySpan<char> trimmed = input.AsSpan().Trim();

        if (trimmed.Contains('/'))
        {
            return EnumerateCidr(input, excludeNetworkAndBroadcast);
        }

        if (trimmed.Contains('-'))
        {
            return EnumerateRange(input);
        }

        if (!TryParseStrictIPAddress(trimmed, out IPAddress? address))
        {
            throw new FormatException($"Invalid IP address, range, or CIDR notation: '{input}'.");
        }

        return EnumerateSingleCore(address!);
    }

    /// <summary>
    /// Enumerates valid IP addresses across multiple inputs (each may be a single IP, IP range, or CIDR block).
    /// </summary>
    public static IEnumerable<IPAddress> Enumerate(IEnumerable<string> inputs, bool excludeNetworkAndBroadcast = true)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        return EnumerateManyCore(inputs, excludeNetworkAndBroadcast);
    }

    /// <summary>
    /// Enumerates valid IP addresses in a CIDR block (e.g. <c>192.168.1.0/24</c> or <c>2001:db8::/120</c>).
    /// Non-zero host bits in the base address are masked off automatically.
    /// </summary>
    /// <param name="cidr">CIDR notation string.</param>
    /// <param name="excludeNetworkAndBroadcast">
    /// For IPv4 CIDR blocks with prefix length &lt; 31, excludes the network and broadcast addresses when <see langword="true"/>.
    /// IPv4 /31 (RFC 3021), IPv4 /32, and all IPv6 prefixes enumerate all addresses in the prefix.
    /// </param>
    public static IEnumerable<IPAddress> EnumerateCidr(string cidr, bool excludeNetworkAndBroadcast = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cidr);

        (IPAddress baseAddress, int prefixLength) = ParseCidrParts(cidr);
        return EnumerateCidr(baseAddress, prefixLength, excludeNetworkAndBroadcast);
    }

    /// <summary>
    /// Enumerates valid IP addresses in an <see cref="IPNetwork"/>.
    /// </summary>
    public static IEnumerable<IPAddress> EnumerateCidr(IPNetwork network, bool excludeNetworkAndBroadcast = true)
    {
        return EnumerateCidr(network.BaseAddress, network.PrefixLength, excludeNetworkAndBroadcast);
    }

    /// <summary>
    /// Enumerates valid IP addresses in a CIDR block defined by <paramref name="baseAddress"/> and <paramref name="prefixLength"/>.
    /// Non-zero host bits in <paramref name="baseAddress"/> are masked off automatically.
    /// </summary>
    public static IEnumerable<IPAddress> EnumerateCidr(
        IPAddress baseAddress,
        int prefixLength,
        bool excludeNetworkAndBroadcast = true)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);

        return baseAddress.AddressFamily switch
        {
            AddressFamily.InterNetwork => EnumerateIPv4Cidr(baseAddress, prefixLength, excludeNetworkAndBroadcast),
            AddressFamily.InterNetworkV6 => EnumerateIPv6Cidr(baseAddress, prefixLength),
            _ => throw new NotSupportedException($"Unsupported address family: {baseAddress.AddressFamily}.")
        };
    }

    /// <summary>
    /// Enumerates all IP addresses in an inclusive range formatted as <c>start-end</c>
    /// (e.g. <c>192.168.1.1-192.168.1.50</c> or <c>2001:db8::1-2001:db8::ff</c>).
    /// </summary>
    public static IEnumerable<IPAddress> EnumerateRange(string range)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(range);

        (IPAddress start, IPAddress end) = ParseRangeParts(range);
        return EnumerateRange(start, end);
    }

    /// <summary>
    /// Enumerates all IP addresses from <paramref name="start"/> to <paramref name="end"/> inclusive.
    /// Both addresses must belong to the same address family (IPv4 or IPv6) and <paramref name="start"/> must be &lt;= <paramref name="end"/>.
    /// </summary>
    public static IEnumerable<IPAddress> EnumerateRange(IPAddress start, IPAddress end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);

        if (start.AddressFamily != end.AddressFamily)
        {
            throw new ArgumentException(
                $"Start ({start.AddressFamily}) and end ({end.AddressFamily}) IP addresses must have the same address family.");
        }

        switch (start.AddressFamily)
        {
            case AddressFamily.InterNetwork:
            {
                uint startValue = IPv4ToUInt32(start);
                uint endValue = IPv4ToUInt32(end);
                if (startValue > endValue)
                {
                    throw new ArgumentException($"Start IP ({start}) must be less than or equal to end IP ({end}).");
                }

                return EnumerateIPv4Core(startValue, endValue);
            }
            case AddressFamily.InterNetworkV6:
            {
                UInt128 startValue = IPv6ToUInt128(start);
                UInt128 endValue = IPv6ToUInt128(end);
                if (startValue > endValue)
                {
                    throw new ArgumentException($"Start IP ({start}) must be less than or equal to end IP ({end}).");
                }

                return EnumerateIPv6Core(startValue, endValue);
            }
            default:
                throw new NotSupportedException($"Unsupported address family: {start.AddressFamily}.");
        }
    }

    /// <summary>
    /// Computes the inclusive first and last valid IP addresses for a CIDR block.
    /// </summary>
    public static (IPAddress Start, IPAddress End) GetCidrBounds(
        IPAddress baseAddress,
        int prefixLength,
        bool excludeNetworkAndBroadcast = true)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);

        switch (baseAddress.AddressFamily)
        {
            case AddressFamily.InterNetwork:
            {
                (uint start, uint end) = GetIPv4CidrBounds(baseAddress, prefixLength, excludeNetworkAndBroadcast);
                return (UInt32ToIPv4(start), UInt32ToIPv4(end));
            }
            case AddressFamily.InterNetworkV6:
            {
                (UInt128 start, UInt128 end) = GetIPv6CidrBounds(baseAddress, prefixLength);
                return (UInt128ToIPv6(start), UInt128ToIPv6(end));
            }
            default:
                throw new NotSupportedException($"Unsupported address family: {baseAddress.AddressFamily}.");
        }
    }

    /// <summary>
    /// Attempts to parse a CIDR string into its inclusive first and last valid IP addresses.
    /// </summary>
    public static bool TryParseCidr(
        string? cidr,
        out IPAddress? start,
        out IPAddress? end,
        bool excludeNetworkAndBroadcast = true)
    {
        start = null;
        end = null;

        if (string.IsNullOrWhiteSpace(cidr))
        {
            return false;
        }

        if (!TryParseCidrParts(cidr.AsSpan().Trim(), out IPAddress? baseAddress, out int prefixLength))
        {
            return false;
        }

        (start, end) = GetCidrBounds(baseAddress!, prefixLength, excludeNetworkAndBroadcast);
        return true;
    }

    /// <summary>
    /// Attempts to parse an IP range string (<c>start-end</c>) into its inclusive start and end IP addresses.
    /// </summary>
    public static bool TryParseRange(string? range, out IPAddress? start, out IPAddress? end)
    {
        start = null;
        end = null;

        if (string.IsNullOrWhiteSpace(range))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = range.AsSpan().Trim();
        int dashIndex = trimmed.IndexOf('-');
        if (dashIndex <= 0 || dashIndex == trimmed.Length - 1 || trimmed[(dashIndex + 1)..].Contains('-'))
        {
            return false;
        }

        if (!TryParseStrictIPAddress(trimmed[..dashIndex].Trim(), out IPAddress? parsedStart) ||
            !TryParseStrictIPAddress(trimmed[(dashIndex + 1)..].Trim(), out IPAddress? parsedEnd))
        {
            return false;
        }

        if (parsedStart!.AddressFamily != parsedEnd!.AddressFamily)
        {
            return false;
        }

        bool validOrder = parsedStart.AddressFamily == AddressFamily.InterNetwork
            ? IPv4ToUInt32(parsedStart) <= IPv4ToUInt32(parsedEnd)
            : IPv6ToUInt128(parsedStart) <= IPv6ToUInt128(parsedEnd);

        if (!validOrder)
        {
            return false;
        }

        start = parsedStart;
        end = parsedEnd;
        return true;
    }

    /// <summary>
    /// Returns the exact number of IP addresses between <paramref name="start"/> and <paramref name="end"/> inclusive.
    /// </summary>
    public static BigInteger GetCount(IPAddress start, IPAddress end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);

        if (start.AddressFamily != end.AddressFamily)
        {
            throw new ArgumentException(
                $"Start ({start.AddressFamily}) and end ({end.AddressFamily}) IP addresses must have the same address family.");
        }

        switch (start.AddressFamily)
        {
            case AddressFamily.InterNetwork:
            {
                uint s = IPv4ToUInt32(start);
                uint e = IPv4ToUInt32(end);
                if (s > e)
                {
                    throw new ArgumentException($"Start IP ({start}) must be less than or equal to end IP ({end}).");
                }

                return (BigInteger)(e - s) + BigInteger.One;
            }
            case AddressFamily.InterNetworkV6:
            {
                UInt128 s = IPv6ToUInt128(start);
                UInt128 e = IPv6ToUInt128(end);
                if (s > e)
                {
                    throw new ArgumentException($"Start IP ({start}) must be less than or equal to end IP ({end}).");
                }

                return (BigInteger)(e - s) + BigInteger.One;
            }
            default:
                throw new NotSupportedException($"Unsupported address family: {start.AddressFamily}.");
        }
    }

    /// <summary>
    /// Returns the exact number of valid IP addresses represented by a single IP, IP range, or CIDR block.
    /// </summary>
    public static BigInteger GetCount(string input, bool excludeNetworkAndBroadcast = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);

        ReadOnlySpan<char> trimmed = input.AsSpan().Trim();

        if (trimmed.Contains('/'))
        {
            (IPAddress baseAddress, int prefixLength) = ParseCidrParts(input);
            (IPAddress start, IPAddress end) = GetCidrBounds(baseAddress, prefixLength, excludeNetworkAndBroadcast);
            return GetCount(start, end);
        }

        if (trimmed.Contains('-'))
        {
            (IPAddress start, IPAddress end) = ParseRangeParts(input);
            return GetCount(start, end);
        }

        if (!TryParseStrictIPAddress(trimmed, out _))
        {
            throw new FormatException($"Invalid IP address, range, or CIDR notation: '{input}'.");
        }

        return BigInteger.One;
    }

    private static IEnumerable<IPAddress> EnumerateIPv4Cidr(
        IPAddress baseAddress,
        int prefixLength,
        bool excludeNetworkAndBroadcast)
    {
        (uint start, uint end) = GetIPv4CidrBounds(baseAddress, prefixLength, excludeNetworkAndBroadcast);
        return EnumerateIPv4Core(start, end);
    }

    private static IEnumerable<IPAddress> EnumerateIPv6Cidr(IPAddress baseAddress, int prefixLength)
    {
        (UInt128 start, UInt128 end) = GetIPv6CidrBounds(baseAddress, prefixLength);
        return EnumerateIPv6Core(start, end);
    }

    private static (uint Start, uint End) GetIPv4CidrBounds(
        IPAddress baseAddress,
        int prefixLength,
        bool excludeNetworkAndBroadcast)
    {
        if (prefixLength is < 0 or > 32)
        {
            throw new ArgumentOutOfRangeException(
                nameof(prefixLength),
                prefixLength,
                "IPv4 CIDR prefix length must be between 0 and 32.");
        }

        uint ip = IPv4ToUInt32(baseAddress);
        uint mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        uint network = ip & mask;
        uint broadcast = network | ~mask;

        if (excludeNetworkAndBroadcast && prefixLength < 31)
        {
            return (network + 1u, broadcast - 1u);
        }

        return (network, broadcast);
    }

    private static (UInt128 Start, UInt128 End) GetIPv6CidrBounds(IPAddress baseAddress, int prefixLength)
    {
        if (prefixLength is < 0 or > 128)
        {
            throw new ArgumentOutOfRangeException(
                nameof(prefixLength),
                prefixLength,
                "IPv6 CIDR prefix length must be between 0 and 128.");
        }

        UInt128 ip = IPv6ToUInt128(baseAddress);
        UInt128 mask = prefixLength == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - prefixLength);
        UInt128 network = ip & mask;
        UInt128 last = network | ~mask;

        return (network, last);
    }

    private static IEnumerable<IPAddress> EnumerateSingleCore(IPAddress address)
    {
        yield return address;
    }

    private static IEnumerable<IPAddress> EnumerateManyCore(
        IEnumerable<string> inputs,
        bool excludeNetworkAndBroadcast)
    {
        foreach (string input in inputs)
        {
            foreach (IPAddress ip in Enumerate(input, excludeNetworkAndBroadcast))
            {
                yield return ip;
            }
        }
    }

    private static IEnumerable<IPAddress> EnumerateIPv4Core(uint start, uint end)
    {
        uint current = start;
        while (true)
        {
            yield return UInt32ToIPv4(current);
            if (current == end)
            {
                yield break;
            }

            current++;
        }
    }

    private static IEnumerable<IPAddress> EnumerateIPv6Core(UInt128 start, UInt128 end)
    {
        UInt128 current = start;
        while (true)
        {
            yield return UInt128ToIPv6(current);
            if (current == end)
            {
                yield break;
            }

            current++;
        }
    }

    private static (IPAddress BaseAddress, int PrefixLength) ParseCidrParts(string cidr)
    {
        if (!TryParseCidrParts(cidr.AsSpan().Trim(), out IPAddress? baseAddress, out int prefixLength))
        {
            throw new FormatException($"Invalid CIDR notation: '{cidr}'.");
        }

        return (baseAddress!, prefixLength);
    }

    private static bool TryParseCidrParts(
        ReadOnlySpan<char> trimmed,
        out IPAddress? baseAddress,
        out int prefixLength)
    {
        baseAddress = null;
        prefixLength = 0;

        int slashIndex = trimmed.IndexOf('/');
        if (slashIndex <= 0 || slashIndex == trimmed.Length - 1 || trimmed[(slashIndex + 1)..].Contains('/'))
        {
            return false;
        }

        ReadOnlySpan<char> ipPart = trimmed[..slashIndex].Trim();
        ReadOnlySpan<char> prefixPart = trimmed[(slashIndex + 1)..].Trim();

        if (!TryParseStrictIPAddress(ipPart, out IPAddress? parsedIp))
        {
            return false;
        }

        if (!int.TryParse(prefixPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPrefix))
        {
            return false;
        }

        int maxPrefix = parsedIp!.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (parsedPrefix < 0 || parsedPrefix > maxPrefix)
        {
            return false;
        }

        baseAddress = parsedIp;
        prefixLength = parsedPrefix;
        return true;
    }

    private static (IPAddress Start, IPAddress End) ParseRangeParts(string range)
    {
        ReadOnlySpan<char> trimmed = range.AsSpan().Trim();
        int dashIndex = trimmed.IndexOf('-');
        if (dashIndex <= 0 || dashIndex == trimmed.Length - 1 || trimmed[(dashIndex + 1)..].Contains('-'))
        {
            throw new FormatException($"Invalid IP range notation: '{range}'. Expected 'start-end'.");
        }

        if (!TryParseStrictIPAddress(trimmed[..dashIndex].Trim(), out IPAddress? start))
        {
            throw new FormatException($"Invalid start IP address in range: '{range}'.");
        }

        if (!TryParseStrictIPAddress(trimmed[(dashIndex + 1)..].Trim(), out IPAddress? end))
        {
            throw new FormatException($"Invalid end IP address in range: '{range}'.");
        }

        return (start!, end!);
    }

    private static bool TryParseStrictIPAddress(ReadOnlySpan<char> text, out IPAddress? address)
    {
        address = null;
        if (text.IsEmpty)
        {
            return false;
        }

        if (text.Contains(':'))
        {
            // Reject zone/scope IDs (e.g. fe80::1%eth0) for range/CIDR enumeration.
            if (text.Contains('%'))
            {
                return false;
            }

            if (IPAddress.TryParse(text, out IPAddress? parsedV6) &&
                parsedV6.AddressFamily == AddressFamily.InterNetworkV6)
            {
                address = parsedV6;
                return true;
            }

            return false;
        }

        // Strict dotted-quad IPv4 parsing to avoid legacy formats like "192.168.1" or "12345".
        Span<byte> octets = stackalloc byte[4];
        int octetIndex = 0;
        int start = 0;

        for (int i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] == '.')
            {
                if (octetIndex >= 4)
                {
                    return false;
                }

                ReadOnlySpan<char> segment = text[start..i];
                if (segment.IsEmpty || (segment.Length > 1 && segment[0] == '0'))
                {
                    return false;
                }

                if (!byte.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out octets[octetIndex]))
                {
                    return false;
                }

                octetIndex++;
                start = i + 1;
            }
        }

        if (octetIndex != 4)
        {
            return false;
        }

        address = new IPAddress(octets);
        return true;
    }

    private static uint IPv4ToUInt32(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
        {
            throw new ArgumentException($"Address '{address}' is not a valid IPv4 address.", nameof(address));
        }

        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    private static IPAddress UInt32ToIPv4(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }

    private static UInt128 IPv6ToUInt128(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written) || written != 16)
        {
            throw new ArgumentException($"Address '{address}' is not a valid IPv6 address.", nameof(address));
        }

        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }

    private static IPAddress UInt128ToIPv6(UInt128 value)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, value);
        return new IPAddress(bytes);
    }
}
