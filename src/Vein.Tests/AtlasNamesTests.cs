using Vein.Compiler.Service;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// VeinResolver M6: completion offers names the resolver's cache holds (names.json), only when asked over a half-typed
// name, after what the project reaches, and never what vein.discovery hides.
public class AtlasNamesTests
{
    private const string Names = """
        {"format":"veinresolver-names/1","names":[
          {"id":"atlas:1","qualifiedName":"*acme.Pond.Catch.$Trout","kind":"shape","name":"Trout","bundle":"acme.Pond","purpose":"A fish someone may land."},
          {"id":"atlas:2","qualifiedName":"*acme.Pond.Catch.@Trolled","kind":"event","name":"Trolled","bundle":"acme.Pond","purpose":""},
          {"id":"atlas:3","qualifiedName":"*hidden.Secret.Inner.$Trophy","kind":"shape","name":"Trophy","bundle":"hidden.Secret","purpose":""},
          {"id":"atlas:4","qualifiedName":"*acme.Pond.Catch.$Hero","kind":"shape","name":"Hero","bundle":"acme.Pond","purpose":""},
          {"qualifiedName":"","name":"broken"}
        ]}
        """;

    [Fact]
    public void Names_json_parses_and_matching_needs_two_letters_a_kind_and_skips_what_is_known()
    {
        var names = AtlasNames.Parse(Names);
        Assert.Equal(4, names.Count);   // the broken row is dropped
        var policy = DiscoveryPolicy.Permissive;
        var none = new HashSet<string>();
        Assert.Empty(AtlasNames.Match(names, "shape", "T", none, policy));
        Assert.Equal(new[] { "Trout", "Trophy" }, AtlasNames.Match(names, "shape", "tr", none, policy).Select(n => n.Bare));
        Assert.Equal("Trolled", Assert.Single(AtlasNames.Match(names, "event", "Tr", none, policy)).Bare);
        Assert.Empty(AtlasNames.Match(names, "shape", "He", new HashSet<string> { "Hero" }, policy));   // the project has its own
    }

    [Fact]
    public void Vein_discovery_hides_what_it_hides()
    {
        var names = AtlasNames.Parse(Names);
        var policy = DiscoveryPolicy.Parse(new[] { "silent hidden" });
        Assert.Equal("Trout", Assert.Single(AtlasNames.Match(names, "shape", "Tr", new HashSet<string>(), policy)).Bare);
    }

    [Fact]
    public void A_missing_or_broken_file_offers_nothing()
    {
        Assert.Empty(AtlasNames.Load(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N"), "names.json")));
        string bad = Path.Combine(Path.GetTempPath(), "vein-atlasnames-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(bad, "{ not json");
        Assert.Empty(AtlasNames.Load(bad));
    }

    [Fact]
    public void Ctrl_space_over_a_half_typed_shape_ends_with_the_atlas_names_this_project_does_not_reach()
    {
        string file = Path.Combine(Path.GetTempPath(), "vein-atlasnames-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, Names);
        string before = "bundle Lake by me {\n    shared shape $Hero { name: string = \"\" }\n    shard S {\n        each tick {\n            target $Tro";
        string text = before + "\n        }\n    }\n}\n";
        var s = EditorService.Analyze(new VeinCompilerService(), text, null, null);
        AtlasNames.PathOverride = file;
        try
        {
            var asked = EditorService.Complete(s, before.Length, null);
            Assert.NotNull(asked);
            var atlas = asked!.Items.Where(i => i.Label.Contains("atlas ·")).ToList();
            var trout = Assert.Single(atlas, i => i.Insert == "*acme.Pond.Catch.$Trout");
            Assert.Contains("does not reach", trout.Describe);
            Assert.Equal("A fish someone may land.", trout.Doc);
            Assert.Null(trout.AddNeed);                        // nothing to need: the project has no such bundle
            Assert.DoesNotContain(atlas, i => i.Insert.EndsWith("$Hero"));   // the project's own $Hero comes first, once
            Assert.Equal(asked.Items.Count - atlas.Count, asked.Items.TakeWhile(i => !i.Label.Contains("atlas ·")).Count());   // atlas rows last

            // Typing `$` alone (no prefix) never adds them: a list at every `$` would be noise.
            var typed = EditorService.Complete(s, before.Length - 3, '$');
            Assert.DoesNotContain(typed?.Items ?? [], i => i.Label.Contains("atlas ·"));
        }
        finally { AtlasNames.PathOverride = null; }
    }
}
