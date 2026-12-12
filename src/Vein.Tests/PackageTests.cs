using System.IO.Compression;
using Vein.Compiler.Project;
using Xunit;

namespace Vein.Tests;

// A project with no build of its own — a website, a tool, anything the Workbench opens — uses library
// PACKAGES (Vein.Bundles.Web, …) through `.veinproj`: `veinc add` records one, `restore` unpacks each into
// `.vein/libraries`, where veinc and the Workbench search. These run against a throwaway feed holding a real
// .nupkg — this test assembly, which embeds testkit.Hello the way the bundle packages embed theirs.
public class PackageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-packages-" + Guid.NewGuid().ToString("N"));
    private string Feed => Path.Combine(_dir, "feed");
    private string Project => Path.Combine(_dir, "site");

    public PackageTests()
    {
        Directory.CreateDirectory(Feed);
        Directory.CreateDirectory(Project);
        string dll = typeof(PackageTests).Assembly.Location;
        foreach (string version in new[] { "0.1.0-dev.20260101000000", "0.1.0-dev.20260202000000", "0.2.0" })
        {
            using var zip = ZipFile.Open(Path.Combine(Feed, $"Vein.Tests.{version}.nupkg"), ZipArchiveMode.Create);
            zip.CreateEntryFromFile(dll, "lib/net8.0/Vein.Tests.dll");
        }
        // A package in the feed that is not a VeinScript library: never offered.
        using (var other = ZipFile.Open(Path.Combine(Feed, "Some.Tool.1.0.0.nupkg"), ZipArchiveMode.Create))
            other.CreateEntryFromFile(typeof(Xunit.Assert).Assembly.Location, "lib/net8.0/Some.Tool.dll");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp folder left behind is harmless */ }
    }

    [Fact]
    public void The_feed_offers_its_library_packages_newest_version_first()
    {
        var feeds = LibraryPackage.Feeds(Feed);
        Assert.Equal(new[] { ("Vein.Tests", "0.2.0") }, LibraryPackage.Available(feeds));
        Assert.Equal("0.1.0-dev.20260202000000", LibraryPackage.Find("Vein.Tests", "0.1.0-*", feeds)?.Version);
        Assert.Equal("0.2.0", LibraryPackage.Find("Vein.Tests", "*", feeds)?.Version);
        Assert.Null(LibraryPackage.Find("Vein.Tests", "9.9.9", feeds));
    }

    [Fact]
    public void Adding_a_package_records_it_unpacks_it_and_lists_it_for_the_tools()
    {
        File.WriteAllText(Path.Combine(Project, VeinProject.FileName), "{\n  \"Principal\": \"site.vein\"\n}\n");
        Assert.DoesNotContain("testkit.Hello", BundleIndex.For(Project).Owners.Keys);

        LibraryPackage.SetPackage(Project, "Vein.Tests", "0.1.0-*");
        var restored = Assert.Single(LibraryPackage.Restore(Project, Feed));
        Assert.Null(restored.Problem);
        Assert.Equal("0.1.0-dev.20260202000000", restored.Version);
        Assert.True(BundleIndex.IsLibraryRoot(restored.Library!.Root));

        var project = VeinProject.Load(Project)!;
        Assert.Equal("site.vein", project.Principal);                                 // the rest of the file kept
        Assert.Equal("0.1.0-*", project.Packages!["Vein.Tests"]);
        Assert.Contains(restored.Library.Root, File.ReadAllText(Path.Combine(Project, BundleIndex.LibrariesFile)));
        Assert.Contains("testkit.Hello", BundleIndex.For(Project).Owners.Keys);        // `need` resolves now

        // Removing it takes it off the list the tools search.
        LibraryPackage.SetPackage(Project, "Vein.Tests", null);
        Assert.Empty(LibraryPackage.Restore(Project, Feed));
        Assert.DoesNotContain(restored.Library.Root, File.ReadAllText(Path.Combine(Project, BundleIndex.LibrariesFile)));
    }

    [Fact]
    public void A_package_the_feed_lacks_is_reported_and_the_others_still_restore()
    {
        LibraryPackage.SetPackage(Project, "Vein.Tests", "*");
        LibraryPackage.SetPackage(Project, "Vein.Missing", "1.0.0");
        var restored = LibraryPackage.Restore(Project, Feed);
        Assert.Null(restored.Single(r => r.Id == "Vein.Tests").Problem);
        Assert.Contains("is not in", restored.Single(r => r.Id == "Vein.Missing").Problem);
        Assert.Contains("testkit.Hello", BundleIndex.For(Project).Owners.Keys);
    }

    [Fact]
    public void Saving_a_veinproj_keeps_its_packages()
    {
        // The Workbench rewrites .veinproj when it saves a run configuration; the packages must survive it.
        LibraryPackage.SetPackage(Project, "Vein.Tests", "0.1.0-*");
        var project = VeinProject.Load(Project)!;
        project.Runs.Add(new SavedRun("serve", "serve", new List<string>(), new Dictionary<string, string>()));
        project.Save(Project);
        Assert.Equal(new[] { ("Vein.Tests", "0.1.0-*") }, LibraryPackage.Packages(Project));
    }

    [Theory]
    [InlineData("0.1.0-dev.9", "0.1.0-dev.10")]           // numbers by value, not by text
    [InlineData("0.1.0-dev.20261115200637", "0.1.0")]     // a pre-release comes before its release
    [InlineData("0.9.0", "0.10.0")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-beta")]
    public void Versions_are_ordered_by_semver(string older, string newer)
    {
        Assert.True(LibraryPackage.CompareVersions(older, newer) < 0, $"{older} < {newer}");
        Assert.True(LibraryPackage.CompareVersions(newer, older) > 0);
        Assert.Equal(0, LibraryPackage.CompareVersions(newer + "+abc", newer));   // build metadata does not order
    }

    [Fact]
    public void The_newest_by_semver_wins_where_text_order_would_not()
    {
        string feed = Path.Combine(_dir, "semverfeed");
        Directory.CreateDirectory(feed);
        foreach (string version in new[] { "0.9.0", "0.10.0" })
        {
            using var zip = ZipFile.Open(Path.Combine(feed, $"Vein.Tests.{version}.nupkg"), ZipArchiveMode.Create);
            zip.CreateEntryFromFile(typeof(PackageTests).Assembly.Location, "lib/net8.0/Vein.Tests.dll");
        }
        Assert.Equal("0.10.0", LibraryPackage.Find("Vein.Tests", "*", new[] { feed })?.Version);
    }

    /// A feed with Vein.Tests whose nuspec depends on Some.Tool (as Vein.Bundles.Rpg's depends on Core and Game).
    private string FeedWithDependency(string name = "depfeed")
    {
        string feed = Path.Combine(_dir, name);
        Directory.CreateDirectory(feed);
        using (var zip = ZipFile.Open(Path.Combine(feed, "Vein.Tests.1.0.0.nupkg"), ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(typeof(PackageTests).Assembly.Location, "lib/net8.0/Vein.Tests.dll");
            using var w = new StreamWriter(zip.CreateEntry("Vein.Tests.nuspec").Open());
            w.Write("""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>
                  <id>Vein.Tests</id><version>1.0.0</version>
                  <dependencies><group targetFramework="net8.0"><dependency id="Some.Tool" version="1.0.0" /></group></dependencies>
                </metadata></package>
                """);
        }
        using (var other = ZipFile.Open(Path.Combine(feed, "Some.Tool.1.0.0.nupkg"), ZipArchiveMode.Create))
            other.CreateEntryFromFile(typeof(Xunit.Assert).Assembly.Location, "lib/net8.0/Some.Tool.dll");
        return feed;
    }

    [Fact]
    public void A_packages_own_dependencies_are_restored_too()
    {
        string feed = FeedWithDependency();
        Assert.Equal(new[] { ("Some.Tool", "1.0.0") }, LibraryPackage.DependenciesOf(Path.Combine(feed, "Vein.Tests.1.0.0.nupkg"), "Vein.Tests"));
        LibraryPackage.SetPackage(Project, "Vein.Tests", "*");
        var restored = LibraryPackage.Restore(Project, feed);
        Assert.Equal(new[] { "Vein.Tests", "Some.Tool" }, restored.Select(r => r.Id));
        var dep = restored[1];
        Assert.Equal("Vein.Tests", dep.RequiredBy);
        Assert.Contains("no VeinScript bundles", dep.Problem);   // followed, and said plainly what it is
    }

    [Fact]
    public void Restore_pins_each_package_and_a_locked_project_ignores_a_newer_feed()
    {
        LibraryPackage.SetPackage(Project, "Vein.Tests", "0.1.0-*");
        Assert.Equal("0.1.0-dev.20260202000000", LibraryPackage.Restore(Project, Feed)[0].Version);
        var pin = LibraryPackage.Pins(Project)["Vein.Tests"];
        Assert.Equal("0.1.0-dev.20260202000000", pin.Version);
        Assert.Equal(LibraryPackage.Sha256Of(Path.Combine(Feed, "Vein.Tests.0.1.0-dev.20260202000000.nupkg")), pin.Sha);

        // A newer build lands in the feed: the locked project stays where it was.
        using (var zip = ZipFile.Open(Path.Combine(Feed, "Vein.Tests.0.1.0-dev.20260303000000.nupkg"), ZipArchiveMode.Create))
            zip.CreateEntryFromFile(typeof(PackageTests).Assembly.Location, "lib/net8.0/Vein.Tests.dll");
        Assert.Equal("0.1.0-dev.20260202000000", LibraryPackage.Restore(Project, Feed)[0].Version);

        // --update moves the pin.
        Assert.Equal("0.1.0-dev.20260303000000", LibraryPackage.Restore(Project, Feed, update: true)[0].Version);
        Assert.Equal("0.1.0-dev.20260303000000", LibraryPackage.Pins(Project)["Vein.Tests"].Version);
    }

    [Fact]
    public void A_package_whose_bytes_changed_under_its_pin_is_refused()
    {
        LibraryPackage.SetPackage(Project, "Vein.Tests", "0.2.0");
        Assert.Null(LibraryPackage.Restore(Project, Feed)[0].Problem);
        // Same name and version, other bytes: someone re-packed 0.2.0.
        string file = Path.Combine(Feed, "Vein.Tests.0.2.0.nupkg");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
            zip.CreateEntry("extra.txt");
        var again = LibraryPackage.Restore(Project, Feed)[0];
        Assert.Null(again.Library);
        Assert.Contains("refused", again.Problem);
    }

    [Fact]
    public void Rewriting_the_lock_keeps_its_package_lines()
    {
        LibraryPackage.SetPackage(Project, "Vein.Tests", "0.2.0");
        LibraryPackage.Restore(Project, Feed);
        string lockFile = Path.Combine(Project, SignatureLock.FileName);
        string before = File.ReadAllText(lockFile);
        string pin = Assert.Single(SignatureLock.PackageLines(before));
        string after = SignatureLock.Accepting(before, SignatureLock.Parse(new[] { "event a.B.C.Hit { who: Entity }" }));
        Assert.Contains(pin, after);
        Assert.Contains("event a.B.C.Hit", after);
        // A lock with no packages reads as it always did: no package comment.
        Assert.DoesNotContain("Packages, pinned", SignatureLock.Render(SignatureLock.Parse(new[] { "event a.B.C.Hit { who: Entity }" })));
    }
}
