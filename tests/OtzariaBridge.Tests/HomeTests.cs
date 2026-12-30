using System.IO.Compression;
using System.Text;
using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

/// <summary>חלון "אחת שאלתי": רשימת האתרים, קובצי תוספים, בחירת הגרסה האחרונה ותוכנות חיוג</summary>
public class HomeTests
{
    private static HomePolicy.Site Site(string url, params string[] more) => HomePolicy.Normalize("x", "", url, more);

    [Theory]
    [InlineData("https://www.responsa.co.il/a?b=1", true)]
    [InlineData("https://sub.responsa.co.il/", true)]
    [InlineData("https://login.example.org/", true)]
    [InlineData("https://responsa.co.il.evil.com/", false)]
    [InlineData("https://evilresponsa.co.il/", false)]
    [InlineData("https://responsa.co.il@evil.com/", false)]
    [InlineData("http://www.responsa.co.il/", false)]
    [InlineData("file:///c:/windows/", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("edge://settings", false)]
    public void Only_listed_hosts_open(string url, bool ok) => Assert.Equal(ok, HomePolicy.Allowed(Site("https://www.responsa.co.il/", "login.example.org"), url));

    [Theory]
    [InlineData("")] [InlineData("localhost")] [InlineData("https://com")] [InlineData("https://1.2.3.4/")] [InlineData("ftp://a.co.il")] [InlineData("https://u:p@a.co.il")]
    public void Bad_addresses_are_rejected(string url) => Assert.Null(HomePolicy.Normalize("", "", url, null));

    [Fact]
    public void Sites_round_trip_and_broken_config_is_empty()
    {
        var l = HomePolicy.Parse(HomePolicy.Write(new[] { Site("a.co.il", "https://b.co.il/x", "*.c.co.il", "רע") }));
        Assert.Equal("https://a.co.il/", l.Single().Url); Assert.Equal(new[] { "a.co.il", "b.co.il", "c.co.il" }, l[0].Hosts);
        Assert.Empty(HomePolicy.Parse("{")); Assert.Empty(HomePolicy.Parse(null));
    }

    [Fact]
    public void Sites_are_part_of_the_config_seal()
    {
        var a = new System.Text.Json.Nodes.JsonObject(); var b = new System.Text.Json.Nodes.JsonObject { [HomePolicy.SitesKey] = "[]" };
        Assert.NotEqual(ConfigSeal.Canonical(a), ConfigSeal.Canonical(b));
    }

    private static string Zip(params (string, string)[] files)
    {
        string f = Path.GetTempFileName(); File.Delete(f);
        using var z = ZipFile.Open(f, ZipArchiveMode.Create);
        foreach (var (n, t) in files) { using var s = z.CreateEntry(n).Open(); s.Write(Encoding.UTF8.GetBytes(t)); }
        return f;
    }
    private const string Man = "{\"id\":\"com.a.b\",\"name\":\"n\",\"version\":\"1.2.3\",\"entrypoint\":\"index.html\",\"permissions\":[\"network.access\"],\"network\":{\"allowlist\":[\"api.a.co.il\"]}}";

    [Fact]
    public void Extracts_a_plugin()
    {
        string z = Zip(("manifest.json", Man), ("js/a.js", "1"), ("index.html", "x")), d = Directory.CreateTempSubdirectory().FullName;
        var m = HomePackage.Extract(z, d);
        Assert.Equal("1.2.3", m.Version); Assert.Equal("api.a.co.il", m.Hosts.Single()); Assert.True(File.Exists(Path.Combine(d, "com.a.b", "js", "a.js")));
    }

    [Theory]
    [InlineData("../x.js")] [InlineData("a/../../x.js")] [InlineData("/x.js")] [InlineData("c:/x.js")] [InlineData("..\\x.js")]
    public void Zip_slip_is_refused(string name) => Assert.Throws<InvalidDataException>(() => HomePackage.Extract(Zip(("manifest.json", Man), (name, "1")), Directory.CreateTempSubdirectory().FullName));

    [Theory]
    [InlineData("../evil")] [InlineData("a..b")] [InlineData("")] [InlineData("a/b")]
    public void Bad_ids_are_refused(string id) => Assert.Throws<InvalidDataException>(() => HomePackage.Parse(Man.Replace("com.a.b", id)));

    [Fact]
    public void Repacks_only_the_plugin_folder()
    {
        string src = Zip(("repo-1/README.md", "x"), ("repo-1/src/manifest.json", Man), ("repo-1/src/js/a.js", "1"), ("repo-1/srcx/b.js", "2")), dst = Path.GetTempFileName(); File.Delete(dst);
        HomeCatalog.Repack(src, "src", dst);
        using var z = ZipFile.OpenRead(dst);
        Assert.Equal(new[] { "js/a.js", "manifest.json" }, z.Entries.Select(e => e.FullName).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Picks_the_highest_release()
    {
        string R(string n, bool draft = false) => "{\"draft\":" + (draft ? "true" : "false") + ",\"prerelease\":false,\"assets\":[{\"name\":\"" + n + "\",\"browser_download_url\":\"https://x/" + n + "\"}]}";
        var l = HomeCatalog.PickAsset("[" + string.Join(",", R("p-1.9.0.zip"), R("p-1.10.0.zip"), R("q-9.0.0.zip"), R("p-2.0.0.zip", true)) + "]", @"^p-(\d+\.\d+\.\d+)\.zip$");
        Assert.Equal("1.10.0", l.Version);
        Assert.Null(HomeCatalog.PickAsset("[]", "x"));
    }

    [Fact]
    public void Catalog_ids_are_unique_and_valid()
    {
        Assert.Equal(HomeCatalog.All.Length, HomeCatalog.All.Select(e => e.Id).Distinct().Count());
        Assert.All(HomeCatalog.All, e => Assert.True(e.Asset != null || e.Ref != null && e.Dir != null));
        Assert.Contains("%D7%9B", HomeCatalog.ManifestUrl(HomeCatalog.Find("com.otzaria.kollel-tracker")));
    }

    [Theory]
    [InlineData("https://api.a.co.il/x", true)] [InlineData("http://api.a.co.il/", false)] [InlineData("https://x.b.org/", true)] [InlineData("https://b.org/", false)] [InlineData("https://xb.org/", false)]
    public void Plugin_network_follows_the_manifest(string url, bool ok) => Assert.Equal(ok, PluginHost.HostAllowed(new Uri(url), new[] { "api.a.co.il", "*.b.org" }));

    [Theory]
    [InlineData("\"C:\\P F\\d.exe\" \"%1\"", "C:\\P F\\d.exe", "\"tel:031234567\"")]
    [InlineData("C:\\d\\d.exe /dial %1", "C:\\d\\d.exe", "/dial tel:031234567")]
    [InlineData("\"C:\\d.exe\"", "C:\\d.exe", "\"tel:031234567\"")]
    public void Dial_command(string cmd, string exe, string args) => Assert.Equal((exe, args), DialApps.Split(cmd, "031234567"));

    [Fact]
    public void Phone_page_download_links_are_in_the_closed_list()
    {
        var used = System.Text.RegularExpressions.Regex.Matches(HomeForm.Resource("home.phone.js"), "data-n=\"(phonepc\\d*)\"").Select(x => x.Groups[1].Value).ToArray();
        Assert.Equal(2, used.Length); Assert.All(used, k => Assert.StartsWith("https://github.com/Xnet2/", HomePolicy.Downloads[k]));
    }

    [Fact]
    public void Embedded_pages_exist() { Assert.Contains("<nav", HomeForm.Resource("home.shell.html")); Assert.Contains("fetchStream", HomeForm.Resource("home.sdk.js")); }
}
