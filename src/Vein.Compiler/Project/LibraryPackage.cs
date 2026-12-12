using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vein.Compiler.Project;

/// A VeinScript LIBRARY shipped as a .NET package (Vein.Bundles.Web, …): an assembly whose `.vein` files are
/// embedded resources named `vein/<Bundle>/…`. This reads one — from a `.dll` on disk (a host's build output)
/// or from inside a `.nupkg` (a project with no build: `veinc add`) — and unpacks its bundles to
/// `%LOCALAPPDATA%/VeinHosting/libs/<assembly>/<mvid>/`, marked `.vein-library` so tools know a library root
/// from a project's own `bundles/`. The assembly is read as a FILE (PEReader): nothing is loaded.
///
/// And the project side of it: `.veinproj` lists the packages a VeinScript project uses (`Packages`), and
/// `Restore` puts each where `.vein/libraries` says — the list `veinc` and the Workbench search.
public static class LibraryPackage
{
    public sealed record Unpacked(string Name, string Version, string Root, IReadOnlyList<string> Files);

    private const string Prefix = "vein/";

    /// Unpack the library assembly at `dll`; null when it carries no `vein/` resources.
    public static Unpacked? Unpack(string dll)
    {
        using var stream = File.OpenRead(dll);
        return Unpack(stream);
    }

    /// Unpack a library assembly from a seekable stream.
    public static Unpacked? Unpack(Stream dll)
    {
        using var pe = new PEReader(dll, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } cor) return null;
        var md = pe.GetMetadataReader();

        var resources = new List<(string Path, byte[] Bytes)>();
        PEMemoryBlock? block = null;
        foreach (var handle in md.ManifestResources)
        {
            var resource = md.GetManifestResource(handle);
            string name = md.GetString(resource.Name).Replace('\\', '/');
            if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !resource.Implementation.IsNil) continue;
            block ??= pe.GetSectionData(cor.ResourcesDirectory.RelativeVirtualAddress);
            var reader = block.Value.GetReader((int)resource.Offset, block.Value.Length - (int)resource.Offset);
            int length = reader.ReadInt32();
            resources.Add((name[Prefix.Length..], reader.ReadBytes(length)));
        }
        if (resources.Count == 0) return null;

        var assembly = md.GetAssemblyDefinition();
        string assemblyName = md.GetString(assembly.Name);
        string mvid = md.GetGuid(md.GetModuleDefinition().Mvid).ToString("N");
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                   "VeinHosting", "libs", assemblyName, mvid);
        // One process at a time: two games starting together on a new package wrote the same file at once.
        using var gate = new Mutex(false, "VeinHosting-lib-" + mvid);
        bool held = false;
        try { held = gate.WaitOne(TimeSpan.FromSeconds(60)); }
        catch (AbandonedMutexException) { held = true; }
        try
        {
            foreach (var (path, bytes) in resources)
            {
                string target = Path.Combine(root, path);
                if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                ProtectedSource.Unlock(target);   // the copy is read-only: only this unpack may refresh it
                File.WriteAllBytes(target, bytes);
            }
            string marker = Path.Combine(root, BundleIndex.LibraryMarker);
            if (!File.Exists(marker))
                File.WriteAllText(marker, $"{assemblyName} {assembly.Version} — unpacked from its package; a copy, rewritten when the package changes.\n");
            ProtectedSource.Lock(root);   // a package's bundles are read, never edited in place (ProtectedSource)
        }
        finally { if (held) gate.ReleaseMutex(); }
        return new Unpacked(assemblyName, assembly.Version.ToString(), root, resources.Select(r => r.Path).ToList());
    }

    /// Write `<projectDir>/.vein/libraries` — one unpacked root per line — when it changed.
    public static void WriteList(string projectDir, IEnumerable<string> roots)
    {
        string file = Path.Combine(projectDir, BundleIndex.LibrariesFile);
        string text = "# VeinScript libraries this project's packages provide — written by a host or `veinc restore`,\n" +
                      "# read by veinc and the Workbench. Regenerated; do not edit.\n" +
                      string.Concat(roots.Select(r => r + "\n"));
        try
        {
            if (File.Exists(file) && File.ReadAllText(file) == text) return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        catch (IOException) { /* a read-only folder: compiling still works where the roots are given */ }
        catch (UnauthorizedAccessException) { }
    }

    // ---- packages a VeinScript project lists in .veinproj ------------------------------------------

    /// The feeds to look in: `source` when given, else `VEIN_FEED`, else `~/VeinFeed` — the folder every
    /// `tools/pack.sh` publishes to.
    public static IReadOnlyList<string> Feeds(string? source = null)
    {
        if (!string.IsNullOrEmpty(source)) return new[] { Path.GetFullPath(source) };
        if (Environment.GetEnvironmentVariable("VEIN_FEED") is { Length: > 0 } env) return new[] { env };
        return new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "VeinFeed") };
    }

    /// The newest `<id>.<version>.nupkg` in the feeds whose version matches `pattern`: exact, a prefix
    /// ending in `*` (`0.1.0-*`), or `*`. Versions are compared by semver (CompareVersions), which orders the feeds'
    /// timestamped pre-releases (`0.1.0-dev.20261016…`) correctly. Null when there is none.
    public static (string Path, string Version)? Find(string id, string pattern, IReadOnlyList<string> feeds)
    {
        var found = new List<(string Path, string Version)>();
        foreach (string feed in feeds.Where(Directory.Exists))
            foreach (string file in Directory.EnumerateFiles(feed, "*.nupkg"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase)) continue;
                string version = name[(id.Length + 1)..];
                if (version.Length == 0 || !char.IsDigit(version[0])) continue;   // `Vein.Bundles.Web.Extra.1.0`
                if (Matches(version, pattern)) found.Add((file, version));
            }
        return found.Count == 0 ? null : found.OrderByDescending(f => f.Version, VersionOrder.Instance).First();
    }

    private static bool Matches(string version, string pattern) =>
        pattern == "*" || (pattern.EndsWith('*') ? version.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
                                                 : string.Equals(version, pattern, StringComparison.OrdinalIgnoreCase));

    /// The library packages the feeds hold — newest version of each id whose assembly embeds `vein/`
    /// bundles (so Vein.Hosting or Vein.Cli, also in the feed, are not offered). For an "Add package" list.
    public static IReadOnlyList<(string Id, string Version)> Available(IReadOnlyList<string> feeds)
    {
        var newest = new Dictionary<string, (string Path, string Version)>(StringComparer.OrdinalIgnoreCase);
        foreach (string feed in feeds.Where(Directory.Exists))
            foreach (string file in Directory.EnumerateFiles(feed, "*.nupkg"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                // `<id>.<version>`: the id is everything before the first segment that starts with a digit.
                var parts = name.Split('.');
                int at = Array.FindIndex(parts, x => x.Length > 0 && char.IsDigit(x[0]));
                if (at <= 0) continue;
                string id = string.Join('.', parts[..at]), version = string.Join('.', parts[at..]);
                if (!newest.TryGetValue(id, out var have) || CompareVersions(version, have.Version) > 0) newest[id] = (file, version);
            }
        return newest.Where(kv => HoldsBundles(kv.Value.Path, kv.Key))
                     .Select(kv => (kv.Key, kv.Value.Version)).OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
    }

    private static bool HoldsBundles(string nupkg, string id)
    {
        try
        {
            using var zip = ZipFile.OpenRead(nupkg);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(e.FullName), id + ".dll", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            using var memory = new MemoryStream();
            using (var stream = entry.Open()) stream.CopyTo(memory);
            memory.Position = 0;
            using var pe = new PEReader(memory);
            if (!pe.HasMetadata) return false;
            var md = pe.GetMetadataReader();
            return md.ManifestResources.Any(h => md.GetString(md.GetManifestResource(h).Name).Replace('\\', '/').StartsWith(Prefix, StringComparison.Ordinal));
        }
        catch (Exception) { return false; }
    }

    /// Unpack the library inside a `.nupkg`: its `lib/<framework>/<id>.dll`.
    public static Unpacked? UnpackPackage(string nupkg, string id)
    {
        using var zip = ZipFile.OpenRead(nupkg);
        var entry = zip.Entries.FirstOrDefault(e =>
            e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(e.FullName), id + ".dll", StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        using var memory = new MemoryStream();
        using (var s = entry.Open()) s.CopyTo(memory);
        memory.Position = 0;
        return Unpack(memory);
    }

    /// One package's outcome in a restore.
    /// `RequiredBy`: null for a package `.veinproj` lists; else the package whose nuspec asked for it.
    /// `Sha256`: of the `.nupkg` restored, as the lock pins it.
    public sealed record Restored(string Id, string Pattern, string? Version, Unpacked? Library, string? Problem,
                                  string? RequiredBy = null, string? Sha256 = null);

    /// Unpack every package the project lists, and every package THOSE depend on (their nuspec `<dependency>`s:
    /// Vein.Bundles.Rpg's bundles `need` Core's and Game's), then rewrite `.vein/libraries`.
    ///
    /// The lock decides versions: a package `vein.lock` pins (`package <Id> <Version> sha256:<hash>`) is restored at
    /// exactly that version, and refused when the file's hash differs — a feed update never changes a locked
    /// project. A package not pinned yet is pinned at the version restored. `update` ignores the pins and moves
    /// them to what the feeds hold now. A package missing from the feeds is reported, and the others still restore.
    public static IReadOnlyList<Restored> Restore(string projectDir, string? source = null, bool update = false)
    {
        var feeds = Feeds(source);
        var pins = update ? new Dictionary<string, (string Version, string Sha)>(StringComparer.OrdinalIgnoreCase) : Pins(projectDir);
        var results = new List<Restored>();
        var queue = new Queue<(string Id, string Pattern, string? By)>(Packages(projectDir).Select(p => (p.Id, p.Pattern, (string?)null)));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var (id, pattern, by) = queue.Dequeue();
            if (!seen.Add(id)) continue;   // the first ask wins: what .veinproj lists comes before any dependency
            bool pinned = pins.TryGetValue(id, out var pin);
            var package = Find(id, pinned ? pin.Version : pattern, feeds);
            if (package is null)
            {
                results.Add(new Restored(id, pattern, null, null, pinned
                    ? $"{id} {pin.Version} (pinned in vein.lock) is not in {string.Join(", ", feeds)} — restore it to the feed, or `veinc restore --update` to move the pin."
                    : $"{id} {pattern} is not in {string.Join(", ", feeds)} — publish it (tools/pack.sh) or pass --source.", by));
                continue;
            }
            string sha = Sha256Of(package.Value.Path);
            if (pinned && !string.Equals(sha, pin.Sha, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new Restored(id, pattern, package.Value.Version, null,
                    $"{Path.GetFileName(package.Value.Path)} is not the package vein.lock pinned (sha256 {Short(sha)}, the lock says {Short(pin.Sha)}): refused. " +
                    "If the change is meant, `veinc restore --update`.", by, sha));
                continue;
            }
            var library = UnpackPackage(package.Value.Path, id);
            results.Add(new Restored(id, pattern, package.Value.Version, library,
                library is null ? $"{Path.GetFileName(package.Value.Path)} holds no VeinScript bundles (no embedded vein/ resources)." : null, by, sha));
            foreach (var (depId, depVersion) in DependenciesOf(package.Value.Path, id))
                queue.Enqueue((depId, depVersion, id));
        }
        WriteList(projectDir, results.Where(r => r.Library is not null).Select(r => r.Library!.Root));
        WritePins(projectDir, results.Where(r => r.Library is not null && r.Sha256 is not null)
                                     .Select(r => $"package {r.Id} {r.Version} sha256:{r.Sha256}"), replaceAll: update);
        return results;
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    public static string Sha256Of(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// The `<dependency id version>` entries of a package's nuspec. A version range (`[1.0, 2.0)`) is read as its
    /// lower bound: the feeds hold exact pre-release builds, and the nearest one is the one the package was packed with.
    public static IReadOnlyList<(string Id, string Version)> DependenciesOf(string nupkg, string id)
    {
        try
        {
            using var zip = ZipFile.OpenRead(nupkg);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) && !e.FullName.Contains('/'));
            if (entry is null) return Array.Empty<(string, string)>();
            using var s = entry.Open();
            var doc = System.Xml.Linq.XDocument.Load(s);
            return doc.Descendants().Where(e => e.Name.LocalName == "dependency")
                .Select(e => (Id: (string?)e.Attribute("id") ?? "", Version: ((string?)e.Attribute("version") ?? "*").Trim('[', '(', ' ').Split(',')[0].Trim(']', ')', ' ')))
                .Where(d => d.Id.Length > 0 && !d.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
                .Select(d => (d.Id, d.Version.Length == 0 ? "*" : d.Version)).ToList();
        }
        catch (Exception e) when (e is InvalidDataException or System.Xml.XmlException or IOException) { return Array.Empty<(string, string)>(); }
    }

    /// The packages `vein.lock` pins: id → (version, sha256).
    public static Dictionary<string, (string Version, string Sha)> Pins(string projectDir)
    {
        var pins = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        string file = Path.Combine(projectDir, SignatureLock.FileName);
        if (!File.Exists(file)) return pins;
        foreach (string line in SignatureLock.PackageLines(File.ReadAllText(file)))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 && parts[3].StartsWith("sha256:", StringComparison.Ordinal))
                pins.TryAdd(parts[1], (parts[2], parts[3]["sha256:".Length..]));
        }
        return pins;
    }

    /// Adds (or, with `replaceAll`, rewrites) the `package` lines of `vein.lock`, keeping every signature line. A
    /// package already pinned keeps its line unless `replaceAll`. Creates the lock when the project has none.
    public static void WritePins(string projectDir, IEnumerable<string> lines, bool replaceAll = false)
    {
        var wanted = lines.ToList();
        string file = Path.Combine(projectDir, SignatureLock.FileName);
        string text = File.Exists(file) ? File.ReadAllText(file) : "";
        var old = SignatureLock.PackageLines(text);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keep = new List<string>();
        if (!replaceAll)
            foreach (var l in old) { keep.Add(l); ids.Add(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]); }
        foreach (var l in wanted)
            if (ids.Add(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])) keep.Add(l);
        if (keep.Order(StringComparer.Ordinal).SequenceEqual(old.Order(StringComparer.Ordinal))) return;
        string newline = text.Contains("\r\n") ? "\r\n" : "\n";
        string rendered = SignatureLock.Render(SignatureLock.Parse(text.Split('\n')), newline, keep);
        try { File.WriteAllText(file, rendered); SignatureLock.Invalidate(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// Semantic version order (semver 2): numbers by value, a pre-release before its release, pre-release parts
    /// number by number or else by text; build metadata (`+…`) ignored. `0.1.0-dev.9` < `0.1.0-dev.10` < `0.1.0`.
    public static int CompareVersions(string a, string b)
    {
        static (string[] Core, string[]? Pre) Split(string v)
        {
            v = v.Split('+')[0];
            int dash = v.IndexOf('-');
            return dash < 0 ? (v.Split('.'), null) : (v[..dash].Split('.'), v[(dash + 1)..].Split('.'));
        }
        static int Part(string x, string y)
        {
            bool nx = long.TryParse(x, out long ix), ny = long.TryParse(y, out long iy);
            if (nx && ny) return ix.CompareTo(iy);
            if (nx != ny) return nx ? -1 : 1;   // numeric identifiers sort before text ones
            return string.CompareOrdinal(x, y);
        }
        var (ca, pa) = Split(a);
        var (cb, pb) = Split(b);
        for (int i = 0; i < Math.Max(ca.Length, cb.Length); i++)
        {
            int c = Part(i < ca.Length ? ca[i] : "0", i < cb.Length ? cb[i] : "0");
            if (c != 0) return c;
        }
        if (pa is null || pb is null) return pa is null ? (pb is null ? 0 : 1) : -1;
        for (int i = 0; i < Math.Min(pa.Length, pb.Length); i++)
        {
            int c = Part(pa[i], pb[i]);
            if (c != 0) return c;
        }
        return pa.Length.CompareTo(pb.Length);
    }

    private sealed class VersionOrder : IComparer<string>
    {
        public static readonly VersionOrder Instance = new();
        public int Compare(string? x, string? y) => CompareVersions(x ?? "", y ?? "");
    }

    /// The packages `.veinproj` lists: id → version pattern.
    public static IReadOnlyList<(string Id, string Pattern)> Packages(string projectDir)
    {
        string file = Path.Combine(projectDir, VeinProject.FileName);
        if (!File.Exists(file)) return Array.Empty<(string, string)>();
        try
        {
            if (JsonNode.Parse(File.ReadAllText(file))?["Packages"] is JsonObject packages)
                return packages.Select(p => (p.Key, p.Value?.GetValue<string>() ?? "*")).ToList();
        }
        catch (JsonException) { }
        return Array.Empty<(string, string)>();
    }

    /// Add (or change) a package in `.veinproj`, keeping everything else in the file as it is. Creates the
    /// file when the folder has none.
    public static void SetPackage(string projectDir, string id, string? pattern)
    {
        string file = Path.Combine(projectDir, VeinProject.FileName);
        JsonObject root = File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject existing ? existing : new JsonObject();
        if (root["Packages"] is not JsonObject packages) root["Packages"] = packages = new JsonObject();
        if (pattern is null) packages.Remove(id); else packages[id] = pattern;
        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// The project folder a command acts on: the nearest one holding `.veinproj`, walking up from `start`;
    /// else `start` itself.
    public static string ProjectDir(string start)
    {
        for (var d = new DirectoryInfo(Path.GetFullPath(start)); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, VeinProject.FileName))) return d.FullName;
        return Path.GetFullPath(start);
    }
}
