using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// VeinResolver M7: what `veinc vocab gate --resolver` does with the atlas's verdicts, and the folder's resolver.json.
public class PublishPolicyTests
{
    private static string Candidate(string qualifiedName, string bundle, string name, string? verdict) =>
        $$"""{"hit":{"decl":{"qualifiedName":"{{qualifiedName}}","kind":"shape","name":"{{name}}","bundle":"{{bundle}}"},"score":12,"match":"exact","why":["named '{{name}}'"]}{{(verdict is null ? "" : $$""","compat":{"verdict":"{{verdict}}"}""")}}}""";

    private static string Answer(params string[] candidates) =>
        $$"""{"proposed":{"kind":"shape","name":"$ItemOwner"},"outcome":"reusable","candidates":[{{string.Join(",", candidates)}}]}""";

    private static readonly string Owner = Answer(
        Candidate("*Vein.Core.Relations.$Owner", "Vein.Core", "Owner", "compatible"),
        Candidate("*acme.Shop.Goods.$ItemOwner", "acme.Shop", "ItemOwner", "compatible"));   // its own copy

    private static string Folder(string? policy)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vein-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (policy is not null) File.WriteAllText(Path.Combine(dir, PublishPolicy.FileName), policy);
        return dir;
    }

    [Fact]
    public void By_default_a_reusable_match_is_a_warning_naming_it_and_its_own_copy_is_ignored()
    {
        var v = new PublishPolicy().Judge("shape", "ItemOwner", "$ItemOwner", "acme.Shop", Owner);
        Assert.NotNull(v);
        Assert.Equal("warn", v!.Action);
        Assert.Contains("*Vein.Core.Relations.$Owner (compatible)", v.Line);
        Assert.Single(v.Others);   // acme.Shop's own copy is not prior art
    }

    [Fact]
    public void Strict_or_a_policy_makes_reusable_block_and_partial_follows_its_own_setting()
    {
        var strict = new PublishPolicy { Reusable = "block" }.Judge("shape", "ItemOwner", "$ItemOwner", "acme.Shop", Owner)!;
        Assert.Equal("block", strict.Action);
        Assert.Contains("BLOCK", strict.Line);
        Assert.Contains("ignore", strict.Line);   // says how to keep it anyway

        string partial = Answer(Candidate("*Vein.Core.Relations.$Owner", "Vein.Core", "Owner", "partial"));
        Assert.Equal("warn", new PublishPolicy { Reusable = "block" }.Judge("shape", "ItemOwner", "$ItemOwner", "acme.Shop", partial)!.Action);
        Assert.Null(new PublishPolicy { Partial = "off" }.Judge("shape", "ItemOwner", "$ItemOwner", "acme.Shop", partial));
        Assert.Equal("block", new PublishPolicy { Partial = "block" }.Judge("shape", "ItemOwner", "$ItemOwner", "acme.Shop", partial)!.Action);
    }

    [Fact]
    public void Different_or_no_candidates_say_nothing_and_ignored_words_are_skipped()
    {
        Assert.Null(new PublishPolicy().Judge("shape", "X", "$X", "acme.Shop", Answer(Candidate("*a.B.C.$Y", "a.B", "Y", "different"))));
        Assert.Null(new PublishPolicy().Judge("shape", "X", "$X", "acme.Shop", Answer()));
        Assert.Null(new PublishPolicy { Ignore = ["$ItemOwner"] }.Judge("shape", "ItemOwner", "$ItemOwner", "acme.Shop", Owner));
    }

    [Fact]
    public void A_mark_of_the_same_name_elsewhere_counts_as_the_same()
    {
        string marks = Answer(Candidate("*Vein.Core.State.#Dead", "Vein.Core", "Dead", null), Candidate("*a.B.C.#Deadly", "a.B", "Deadly", null));
        var v = new PublishPolicy().Judge("mark", "Dead", "#Dead", "acme.Shop", marks)!;
        Assert.Single(v.Others);
        Assert.Equal("*Vein.Core.State.#Dead", v.Others[0].Name);
    }

    [Fact]
    public void Resolver_json_is_read_and_a_wrong_one_is_an_error_never_the_defaults()
    {
        Assert.Null(PublishPolicy.Load(Folder(null)).From);
        var p = PublishPolicy.Load(Folder("""{ "reusable": "block", "partial": "off", "atlas": "required", "ignore": ["$Trout"], }"""));
        Assert.Equal(("block", "off", "required"), (p.Reusable, p.Partial, p.Atlas));
        Assert.Equal(new[] { "$Trout" }, p.Ignore);
        Assert.NotNull(p.From);
        Assert.Throws<InvalidDataException>(() => PublishPolicy.Load(Folder("""{ "reusable": "maybe" }""")));
        Assert.Throws<InvalidDataException>(() => PublishPolicy.Load(Folder("""{ "reuseable": "block" }""")));   // a typo is not ignored
        Assert.Throws<InvalidDataException>(() => PublishPolicy.Load(Folder("not json")));
    }
}
