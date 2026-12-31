using System.IO.Compression;
using OtzariaBridge;
using Xunit;

namespace OtzariaBridge.Tests;

/// <summary>1.0.24: זיהוי התוספים שמותקנים באוצריא</summary>
public class OtzariaPluginsTests : IDisposable
{
    private readonly string _d = Path.Combine(Path.GetTempPath(), "op-" + Guid.NewGuid().ToString("N")); private string[] Roots => new[] { Path.Combine(_d, "installed") }; private const string Id = "com.chadbedera.fileexplorer";
    public OtzariaPluginsTests() => Directory.CreateDirectory(_d); public void Dispose() => Directory.Delete(_d, true);
    private static string M(string id, string v) => "{\"id\":\"" + id + "\",\"name\":\"x\",\"version\":\"" + v + "\"}";
    private void Put(string sub, string v, string id = Id) { string p = Path.Combine(_d, "installed", Id, sub); Directory.CreateDirectory(Path.Combine(p, "js")); File.WriteAllText(Path.Combine(p, "manifest.json"), M(id, v)); File.WriteAllText(Path.Combine(p, "js", "a.js"), v); }
    private string Pack(string v, string id = Id) { string f = Path.Combine(_d, "pk", id + ".otzplugin"); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.Delete(f); using var z = ZipFile.Open(f, ZipArchiveMode.Create); using var w = new StreamWriter(z.CreateEntry("manifest.json").Open()); w.Write(M(id, v)); return f; }

    [Fact]
    public void Installed_version_is_found_and_not_offered_again()
    {
        Assert.Null(OtzariaPlugins.Find(Id, Roots)); Assert.False(OtzariaPlugins.Current(Pack("4.1.7"), Roots)); Put(".release-a", "4.1.6"); Assert.False(OtzariaPlugins.Current(Pack("4.1.7"), Roots));
        Put(".release-b", "4.1.7"); Directory.CreateDirectory(Path.Combine(_d, "installed", Id, ".release-c")); File.WriteAllText(Path.Combine(_d, "installed", Id, ".release-c", "manifest.json"), "{bad"); Put(".release-d", "9.9.9", "com.other.plugin");
        Assert.Equal("4.1.7", OtzariaPlugins.Find(Id, Roots).Version); Assert.True(OtzariaPlugins.Current(Pack("4.1.7"), Roots)); Assert.True(OtzariaPlugins.Current(Pack("4.1.5"), Roots)); // באוצריא חדש יותר: לא שולחים ישן
        Assert.True(OtzariaPlugins.AllCurrent(Path.Combine(_d, "pk"), Roots)); Pack("1.0.0", "com.x.missing"); Assert.False(OtzariaPlugins.AllCurrent(Path.Combine(_d, "pk"), Roots)); Assert.False(OtzariaPlugins.AllCurrent(Path.Combine(_d, "none"), Roots));
    }

    [Fact]
    public void Window_takes_the_newer_copy_only()
    {
        string t = Path.Combine(_d, "home"); Directory.CreateDirectory(t); Put(".release-a", "4.1.7"); Assert.False(OtzariaPlugins.Copy(Id, "4.1.7", t, Roots)); Assert.False(OtzariaPlugins.Copy(Id, "5.0.0", t, Roots));
        Assert.True(OtzariaPlugins.Copy(Id, "4.1.6", t, Roots)); Assert.Equal("4.1.7", File.ReadAllText(Path.Combine(t, Id, "js", "a.js"))); Put(".release-b", "4.2.0"); Assert.True(OtzariaPlugins.Copy(Id, "4.1.7", t, Roots)); Assert.Equal("4.2.0", File.ReadAllText(Path.Combine(t, Id, "js", "a.js"))); Assert.False(Directory.Exists(Path.Combine(t, Id + ".new")));
    }
}
