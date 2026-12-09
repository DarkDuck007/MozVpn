using System.Net;

namespace CFScan;

public class CloudFlareIPHelper
{
    HttpClient hClient = new();
    //HttpRequestMessage hRequest = new(HttpMethod.Get, "https://www.cloudflare.com/cdn-cgi/trace");
    private async Task<IEnumerable<string>> GetRangesAsync()
    {
        var resp = await hClient.GetAsync("https://www.cloudflare.com/ips-v4/");
        var ranges = await resp.Content.ReadAsStringAsync();
        return ranges.Split("\n", StringSplitOptions.RemoveEmptyEntries);
    }
    private async Task<IEnumerable<string>> GetRanges6Async()
    {
        var resp = await hClient.GetAsync("https://www.cloudflare.com/ips-v6/");
        var ranges = await resp.Content.ReadAsStringAsync();
        return ranges.Split("\n", StringSplitOptions.RemoveEmptyEntries);
    }
    private async Task<IEnumerable<IPAddress>> GetIPv4AddressesAsync()
    {
        var CIDRs = await GetRangesAsync();
        foreach (var CIDR in CIDRs)
        {
           return IPHelpers.EnumerateCidr(CIDR);
        }
        return Array.Empty<IPAddress>();
    }
    private async Task<IEnumerable<IPAddress>> GetIPv6AddressesAsync()
    {
        var CIDRs = await GetRanges6Async();
        foreach (var CIDR in CIDRs)
        {
            return IPHelpers.EnumerateCidr(CIDR);
        }
        return Array.Empty<IPAddress>();
    }
    
}
