using System.Text;
using System.Text.Json;
using Moz.App.Core.Hosting;
using Moz.App.Core.Models;
using Moz.App.Core.Services;

namespace Moz.App.Core.Tests;

public sealed class EasyServerCatalogTests
{
    private static IReadOnlyList<EasyServer> Parse(string json) =>
        EasyServerCatalog.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Empty_and_missing_server_lists_give_no_servers()
    {
        Assert.Empty(Parse("{\"servers\":[]}"));
        Assert.Empty(Parse("{}"));
        Assert.Empty(Parse("{\"servers\":null}"));
    }

    [Fact]
    public void Comments_and_trailing_commas_are_accepted()
    {
        var servers = Parse("// header\n{ /* inline */ \"servers\": [ { \"name\": \"A\", \"url\": \"http://a/\", }, ], }");
        var server = Assert.Single(servers);
        Assert.Equal("A", server.Name);
        Assert.Equal("Reliable", server.Protocol);
    }

    [Fact]
    public void Property_names_are_case_sensitive()
    {
        Assert.Empty(Parse("{\"Servers\":[{\"name\":\"x\"}]}"));
        // "Name" is not "name": the entry has no name and is dropped.
        Assert.Empty(Parse("{\"servers\":[{\"Name\":\"ignored\",\"url\":\"u\"}]}"));
    }

    [Fact]
    public void Missing_fields_take_defaults()
    {
        var server = Assert.Single(Parse("{\"servers\":[{\"name\":\"n\",\"url\":\"u\"}]}"));
        Assert.Equal("Reliable", server.Protocol);
        Assert.Equal(32, server.MaxChannels);
        Assert.Equal("Auto", server.Stun);
        Assert.Equal(10, server.RoamPorts);
        Assert.Equal(10, server.RoamIntervalSeconds);
        Assert.Null(server.WsPath);
        Assert.Equal(0, server.TcpPort);
        Assert.Equal("UDP", server.ProtocolLabel);
    }

    [Fact]
    public void Entries_without_name_or_url_or_with_unknown_protocols_are_dropped()
    {
        var servers = Parse("{\"servers\":[" +
            "{\"name\":\"ok\",\"url\":\"u1\"}," +
            "{\"name\":\" \",\"url\":\"u2\"}," +
            "{\"name\":\"no-url\"}," +
            "{\"name\":\"bad\",\"url\":\"u3\",\"protocol\":\"Carrier-Pigeon\"}," +
            "{\"name\":\"lower\",\"url\":\"u4\",\"protocol\":\"mzroam\"}," +
            "{\"name\":\"roam\",\"url\":\"u5\",\"protocol\":\"MZRoam\"}]}");
        Assert.Equal(["ok", "roam"], servers.Select(s => s.Name));
    }

    [Fact]
    public void Duplicate_keys_keep_the_first_entry()
    {
        var servers = Parse("{\"servers\":[" +
            "{\"name\":\"first\",\"url\":\"http://d.example/\"}," +
            "{\"name\":\"second\",\"url\":\"HTTP://D.EXAMPLE\"}," +
            "{\"name\":\"other-protocol\",\"url\":\"http://d.example\",\"protocol\":\"MZRoam\"}]}");
        Assert.Equal(["first", "other-protocol"], servers.Select(s => s.Name));
    }

    [Fact]
    public void Unknown_fields_are_ignored()
    {
        var server = Assert.Single(Parse("{\"servers\":[{\"name\":\"E\",\"url\":\"e\",\"future\":{\"x\":[1,2]},\"skipStun\":true}],\"version\":3}"));
        Assert.True(server.SkipStun);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"servers\":{}}")]
    [InlineData("{\"servers\":[{\"maxChannels\":\"32\"}]}")]
    public void Malformed_json_throws_JsonException(string json) =>
        Assert.ThrowsAny<JsonException>(() => Parse(json));

    [Fact]
    public void ToProfile_clamps_out_of_range_numbers()
    {
        var server = Assert.Single(Parse(
            "{\"servers\":[{\"name\":\"B\",\"url\":\"b\",\"protocol\":\"MPRoam\",\"maxChannels\":999,\"roamPorts\":0," +
            "\"roamIntervalSeconds\":99999,\"tcpPort\":70000,\"stun\":\" \"}]}"));
        var profile = server.ToProfile();
        Assert.Equal(64, profile.MaxChannels);
        Assert.Equal(1, profile.RoamPortCount);
        Assert.Equal(3600, profile.RoamIntervalSeconds);
        Assert.Equal(65535, profile.StreamTcpPort);
        Assert.Equal("Auto", profile.StunServer);
        Assert.Equal("/mproam", profile.StreamWsPath);
        Assert.Equal("B (MPRoam)", profile.Name);
    }

    [Theory]
    [InlineData("Reliable", "UDP", "")]
    [InlineData("MZRoam", "Roam", "")]
    [InlineData("MPRoam", "MPRoam", "/mproam")]
    [InlineData("VoM", "VoM", "")]
    [InlineData("VoM-MZRoam", "VoM Roam", "")]
    [InlineData("VoM-MPRoam", "VoM MPRoam", "/mproam")]
    [InlineData("Custom", "Custom", "")]
    public void Protocol_labels_and_default_ws_paths(string protocol, string label, string wsPath)
    {
        var server = new EasyServer { Name = "N", Url = "u", Protocol = protocol };
        Assert.Equal(label, server.ProtocolLabel);
        Assert.Equal(wsPath, server.ToProfile().StreamWsPath);
    }

    [Fact]
    public void Explicit_empty_ws_path_is_kept_for_MPRoam()
    {
        var server = Assert.Single(Parse("{\"servers\":[{\"name\":\"n\",\"url\":\"u\",\"protocol\":\"MPRoam\",\"wsPath\":\"\",\"tcpPort\":443}]}"));
        Assert.Equal(string.Empty, server.ToProfile().StreamWsPath);
        Assert.Equal(443, server.ToProfile().StreamTcpPort);
    }

    [Fact]
    public void Key_trims_whitespace_and_trailing_slashes()
    {
        var a = new EasyServer { Url = " http://k.example/ ", Protocol = "MZRoam" };
        var b = new EasyServer { Url = "http://k.example", Protocol = "MZRoam" };
        Assert.Equal("MZRoam|http://k.example", a.Key);
        Assert.Equal(a.Key, b.Key);
        Assert.NotEqual(a.Key, new EasyServer { Url = "http://k.example", Protocol = "Reliable" }.Key);
    }

    [Fact]
    public void Http_proxy_turns_on_UseHttpProxy()
    {
        var withProxy = new EasyServer { Url = "u", HttpProxy = "http://p:1" }.ToProfile();
        Assert.True(withProxy.UseHttpProxy);
        Assert.Equal("http://p:1", withProxy.HttpProxy);
        var withoutProxy = new EasyServer { Url = "u", HttpProxy = "  " }.ToProfile();
        Assert.False(withoutProxy.UseHttpProxy);
    }

    [Fact]
    public void Built_in_catalogue_loads()
    {
        AppIdentity.BrandResources = null;
        var servers = EasyServerCatalog.Load();
        Assert.NotEmpty(servers);
        Assert.All(servers, s => Assert.False(string.IsNullOrWhiteSpace(s.Url)));
        Assert.Equal(servers.Count, servers.Select(s => s.Key).Distinct().Count());
    }
}

/// <summary>BrandResources (internal) is reached through EasyServerCatalog.Load and ResourceCatalog.</summary>
public sealed class BrandResourceTests : IDisposable
{
    private static readonly System.Reflection.Assembly Brand = typeof(BrandResourceTests).Assembly;

    public BrandResourceTests() => AppIdentity.BrandResources = null;
    public void Dispose() => AppIdentity.BrandResources = null;

    [Fact]
    public void Brand_catalogue_replaces_the_core_one()
    {
        var core = EasyServerCatalog.Load();
        AppIdentity.BrandResources = Brand;
        var brand = EasyServerCatalog.Load();

        Assert.Equal(["Brand-A", "Brand-B"], brand.Select(s => s.Name));
        Assert.Equal("brand-seed", brand[1].RoamSeed);
        Assert.Equal(20, brand[1].RoamPorts);
        Assert.DoesNotContain(core, s => s.Name.StartsWith("Brand-", StringComparison.Ordinal));
    }

    [Fact]
    public void Brand_list_wins_and_missing_brand_resources_fall_back_to_core()
    {
        var coreStun = ResourceCatalog.Load("StunList.txt");
        var coreServers = ResourceCatalog.Load("ServerList.txt");

        AppIdentity.BrandResources = Brand;
        Assert.Equal(["stun.brand.example:3478", "stun2.brand.example:19302"], ResourceCatalog.Load("StunList.txt"));
        // The test brand ships no ServerList.txt: the core copy is used.
        Assert.Equal(coreServers, ResourceCatalog.Load("ServerList.txt"));
        Assert.NotEqual(coreStun, ResourceCatalog.Load("StunList.txt"));
    }

    [Fact]
    public void Brand_assembly_without_resources_falls_back_entirely()
    {
        var core = EasyServerCatalog.Load().Select(s => s.Key).ToArray();
        AppIdentity.BrandResources = typeof(Xunit.FactAttribute).Assembly;
        Assert.Equal(core, EasyServerCatalog.Load().Select(s => s.Key));
        Assert.NotEmpty(ResourceCatalog.Load("StunList.txt"));
    }

    [Fact]
    public void Missing_resource_throws_with_its_name()
    {
        AppIdentity.BrandResources = Brand;
        var ex = Assert.Throws<InvalidOperationException>(() => ResourceCatalog.Load("NoSuchList.txt"));
        Assert.Contains("NoSuchList.txt", ex.Message);
    }

    [Fact]
    public void LoadServers_parses_the_core_server_list()
    {
        var servers = ResourceCatalog.LoadServers();
        Assert.NotEmpty(servers);
        Assert.All(servers, s => Assert.False(string.IsNullOrWhiteSpace(s.Address)));
    }
}
