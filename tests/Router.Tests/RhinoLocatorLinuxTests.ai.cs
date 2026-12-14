using NUnit.Framework;
using Rhino.AI.Router;

namespace Rhino.AI.Router.Tests;

// Linux resolves a version token to rhino-mcp-host, and an override may name the
// host or the build output folder holding it (src4/bin/ReleaseLinux).
[TestFixture]
public sealed class RhinoLocatorLinuxTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Linux-only locator behaviour.");
        _dir = Path.Combine(Path.GetTempPath(), "rhmcp-fake-bin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        if (_dir is not null)
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void Folder_override_resolves_to_the_host_inside_it()
    {
        string host = Path.Combine(_dir, RhinoLocator.LinuxHostFileName);
        File.WriteAllText(host, "");
        var overrides = new Dictionary<string, string> { ["9"] = _dir };

        Assert.That(RhinoLocator.ResolveRhinoExe("9", overrides), Is.EqualTo(host));
        Assert.That(RhinoLocator.ResolveRhinoExe("WIP", overrides), Is.EqualTo(host));
    }

    [Test]
    public void Folder_override_without_a_host_is_ignored()
    {
        var overrides = new Dictionary<string, string> { ["9"] = _dir };

        Assert.That(RhinoLocator.IsOverride("9", overrides), Is.False);
    }

    [Test]
    public void Rhino_8_never_resolves_on_Linux()
    {
        Assert.Throws<FileNotFoundException>((Action)(() => { _ = RhinoLocator.ResolveRhinoExe("8"); }));
        Assert.That(RhinoLocator.ListInstalledVersions(), Does.Not.Contain("8"));
    }
}
