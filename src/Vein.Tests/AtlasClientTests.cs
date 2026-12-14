using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// VeinResolver M6: what the Workbench's Resolver tab reads from `veinatlas --json resolve …`, and how it runs it.
public class AtlasClientTests
{
    // Shapes as veinatlas writes them (captured from the real index, trimmed).
    private const string SearchJson = """
        {"query":"consume an item","hits":[{"decl":{"contract":"vein-decl/1","id":"atlas:92a7","fingerprint":"8a33","qualifiedName":"*items.Bags.Carry.@Consume",
        "kind":"event","name":"Consume","author":"items","bundle":"items.Bags","publicator":"Carry","access":"shared","visibility":"public","deprecated":false,
        "source":{"repo":"ShardStore","file":"Bags.vein","startLine":37,"endLine":38},"purpose":"Use one of a carried item up.","level":"summary","truncated":false},
        "score":46,"match":"exact","why":["named 'Consume'","suggested by meaning: consume: name"]},
        {"decl":{"id":"atlas:52e5","qualifiedName":"*Vein.Core.Relations.$Owner","kind":"shape","name":"Owner","bundle":"Vein.Core","access":"shared","visibility":"public","purpose":"Ownership link."},
        "score":12,"match":"structural","why":["field ownerId: Entity"]}],"total":30,"offset":0,"truncated":true,"notes":[]}
        """;

    private const string IntentJson = """
        {"intent":{"name":"Fishing","description":"catch fish with bait","domains":[],"capabilities":["consume bait"]},
         "faculties":[{"name":"Remedy","kind":"contract (tested)","where":"vss/registry.json","about":"use a carried thing","domains":["economy"],"why":"2 word(s) in common"}],
         "capabilities":[{"need":"consume bait","status":"reusable","candidates":[{"decl":{"id":"atlas:92a7","qualifiedName":"*items.Bags.Carry.@Consume","kind":"event","name":"Consume","bundle":"items.Bags","access":"shared","visibility":"public","purpose":"Use one up."},"score":20,"match":"semantic","why":["suggested by meaning"]}]},
                         {"need":"reel in a fish","status":"missing","candidates":[]}]}
        """;

    private const string ContractJson = """
        {"contract":"vein-decl/1","id":"atlas:52e5","fingerprint":"5140","qualifiedName":"*Vein.Core.Relations.$Owner","kind":"shape","name":"Owner","author":"Vein",
         "bundle":"Vein.Core","publicator":"Relations","version":"0.1.0-dev","access":"shared","visibility":"public","deprecated":false,
         "source":{"repo":"Vein toolchain","file":"stdlib/Core.vein","startLine":56,"endLine":57},"purpose":"Ownership link.","level":"usage",
         "facts":{"fields":[{"name":"ownerId","type":"Entity","hasDefault":false,"text":"ownerId: Entity"}],"parameters":[],"requires":[],"emits":[],"hears":[],"reads":[],"writes":[],"marks":[],"settings":[]},
         "about":{"doc":"Ownership link: the Entity that owns this identity.","domains":[],"faculties":[],"terms":[]},
         "usage":{"usedBy":36,"usedAt":[{"relation":"writes","kind":"shard","qualifiedName":"*build.Build.!Site","id":"atlas:4453","repo":"ShardStore","file":"Build.vein","line":52}],
                  "examples":[],"copies":1,"howToUse":"need \"Vein.Core\", then $Owner"},"truncated":false}
        """;

    [Fact]
    public void A_search_answer_reads_as_hits_with_their_reasons()
    {
        var s = AtlasClient.ParseSearch(SearchJson);
        Assert.Equal(2, s.Hits.Count);
        Assert.Equal(30, s.Total);
        Assert.True(s.Truncated);
        var first = s.Hits[0];
        Assert.Equal(("event", "Consume", "items.Bags", "exact"), (first.Kind, first.Name, first.Bundle, first.Match));
        Assert.Equal(2, first.Why.Count);
        Assert.Equal("structural", s.Hits[1].Match);
    }

    [Fact]
    public void An_intent_answer_reads_as_faculties_and_capabilities_with_the_missing_ones()
    {
        var i = AtlasClient.ParseIntent(IntentJson);
        Assert.Equal("Remedy", Assert.Single(i.Faculties).Name);
        Assert.Equal(2, i.Capabilities.Count);
        Assert.Equal("*items.Bags.Carry.@Consume", Assert.Single(i.Capabilities[0].Candidates).QualifiedName);
        Assert.Equal("missing", i.Capabilities[1].Status);
        Assert.Empty(i.Capabilities[1].Candidates);
    }

    [Fact]
    public void A_contract_reads_facts_first_then_people_s_doc_then_use()
    {
        var c = AtlasClient.ParseContract(ContractJson);
        Assert.Equal("*Vein.Core.Relations.$Owner", c.QualifiedName);
        int fields = c.Lines.ToList().FindIndex(l => l == "fields: ownerId: Entity");
        int doc = c.Lines.ToList().FindIndex(l => l.StartsWith("doc (written by people):"));
        int used = c.Lines.ToList().FindIndex(l => l.StartsWith("used by 36"));
        Assert.True(fields > 0 && doc > fields && used > doc, string.Join("\n", c.Lines));
        Assert.Contains(c.Lines, l => l.Contains("1 copies elsewhere"));
        Assert.Contains(c.Lines, l => l.Contains("*build.Build.!Site") && l.Contains("Build.vein:52"));
        Assert.Contains(c.Lines, l => l.StartsWith("how to use: need"));
    }

    [Fact]
    public void A_hit_is_writable_only_when_the_project_reaches_the_same_word()
    {
        var hit = AtlasClient.ParseSearch(SearchJson).Hits[1];   // $Owner in Vein.Core
        var words = new[]
        {
            new VocabCatalog.Entry("shape", "Owner", "Vein.Registry", "Vein.Registry.Identity.Owner", null, new[] { "ownerId: Entity" }, false),
            new VocabCatalog.Entry("shape", "Owner", "Vein.Core", "Vein.Core.Relations.Owner", null, new[] { "ownerId: Entity" }, false),
        };
        Assert.Equal("Vein.Core", AtlasClient.Reachable(hit, words)!.Owner);
        Assert.Null(AtlasClient.Reachable(hit, words.Take(1)));                  // same name, other bundle: not this one
        Assert.Null(AtlasClient.Reachable(AtlasClient.ParseSearch(SearchJson).Hits[0], words));
    }

    [Fact]
    public void Arguments_ask_public_checkouts_only_and_keep_the_query_whole()
    {
        var a = AtlasClient.SearchArgs("consume an item", "event", 10);
        Assert.Equal(new[] { "--public", "--json", "resolve", "search", "consume an item", "--limit", "10", "--kind", "event" }, a);
        Assert.Equal("--public", AtlasClient.ContractArgs("atlas:1")[0]);
        var i = AtlasClient.IntentArgs("Fishing", "catch fish", new[] { "consume bait", "reward xp" });
        Assert.Equal(2, i.Count(x => x == "--capability"));
        Assert.Contains("--public", i);
    }

    // `resolve new` as veinatlas wrote it on 2026-12-12 (adds and steps trimmed); the file is relative to the project.
    private const string NewJson = """
        {"faculty":"Angler","project":"C:\\work\\Angler","file":"Angler.vein","wrote":true,
         "reused":["*Vein.Desktop.Board.#Line","*Vein.Registry.Goods.@Used"],"unavailable":["*x.Y.$Z: inaccessible — not shared"],"toWrite":["reel in a fish"],
         "adds":[{"key":"atlas:9a61","ok":true}],
         "check":{"ok":false,"errors":["Angler.vein(3,1): VS0101 …"],"warnings":[],"by":"veinc.exe"},
         "summary":"Angler: 2 reused, 1 to write; the file does NOT compile (1 errors)."}
        """;

    [Fact]
    public void A_new_faculty_answer_reads_as_what_was_reused_what_is_left_and_whether_it_compiles()
    {
        var n = AtlasClient.ParseNew(NewJson);
        Assert.Equal("Angler", n.Faculty);
        Assert.Equal(Path.GetFullPath(Path.Combine(@"C:\work\Angler", "Angler.vein")), n.File);
        Assert.True(n.Wrote);
        Assert.Equal(2, n.Reused.Count);
        Assert.Single(n.Unavailable);
        Assert.Equal(new[] { "reel in a fish" }, n.ToWrite);
        Assert.False(n.Compiles);
        Assert.Single(n.Errors);

        var a = AtlasClient.NewArgs("Angler", @"C:\work\Angler", "cast a line", new[] { "consume bait", "reel in a fish" });
        Assert.Equal(new[] { "--public", "--json", "resolve", "new", "Angler", "--project", @"C:\work\Angler", "--describe", "cast a line",
            "--capability", "consume bait", "--capability", "reel in a fish", "--yes" }, a);
    }

    // `resolve card Trading` as veinatlas wrote it on 2026-12-12 (descriptions and texts trimmed).
    private const string CardJson = """
        {"id":"fac:c320d286068d6992","name":"Trading","domain":"economy","status":"tested","description":"A sale between two owners.",
         "computed":"vein-faculty-facts/1 by veinc 0.1.0-dev","consumes":["@TradeRequested"],"emits":["@Refused","@Sold"],"modifies":["$Owner","$Purse"],
         "gives":[],"takes":[],"refuses":[],"unfolded":["$Owner.ownerId"],"destroys":false,"runs":["hear @TradeRequested, group 5, one commit"],"maxCommits":1,
         "guarantees":[{"name":"a buyer who can pay gets the item","state":"tested","verifiedBy":"tests/pays_owner.vein","text":"…"},
                       {"name":"the exchange is atomic","state":"claimed","text":"…"}],
         "targets":["interpreter ✓","csharp ✓"],"problems":[],"truncated":false}
        """;

    [Fact]
    public void A_faculty_card_reads_facts_marked_as_the_compiler_s_and_guarantees_with_their_state()
    {
        var lines = AtlasClient.ParseCard(CardJson);
        Assert.StartsWith("Trading  ·  economy  ·  tested", lines[0]);
        Assert.Contains(lines, l => l.Contains("consumes") && l.Contains("@TradeRequested") && l.EndsWith("(compiler)"));
        Assert.Contains(lines, l => l.Contains("modifies") && l.Contains("$Owner · $Purse"));
        Assert.Contains(lines, l => l.Contains("one commit"));
        Assert.Contains(lines, l => l.Contains("✓ a buyer who can pay") && l.Contains("tests/pays_owner.vein"));
        Assert.Contains(lines, l => l.Contains("· the exchange is atomic") && l.Contains("claimed: no test"));
        Assert.Contains(lines, l => l.Contains("interpreter ✓ · csharp ✓"));
        Assert.Equal(new[] { "--public", "--json", "resolve", "card", "fac:1", "--level", "0" }, AtlasClient.CardArgs("fac:1"));
        Assert.Equal("fac:9", AtlasClient.ParseIntent("""{"faculties":[{"name":"T","kind":"contract (tested)","about":"","why":"","id":"fac:9"}],"capabilities":[]}""").Faculties[0].Id);
    }

    [Fact]
    public void The_faculty_catalog_reads_domain_counts_and_a_page_of_rows()
    {
        // `resolve catalog trad --domain economy` as veinatlas wrote it on 2026-12-12 (the description trimmed).
        var c = AtlasClient.ParseCatalog("""
            {"total":1,"offset":0,"domains":[{"name":"crypto","count":1},{"name":"economy","count":1},{"name":"games","count":2}],
             "faculties":[{"id":"fac:c320d286068d6992","name":"Trading","domain":"economy","status":"tested","about":"A sale.","visibility":"private",
                           "guarantees":3,"tested":3,"targets":["interpreter","csharp"]}]}
            """);
        Assert.Equal(1, c.Total);
        Assert.Equal(new[] { "crypto 1", "economy 1", "games 2" }, c.Domains.Select(d => d.Name + " " + d.Count));
        var row = Assert.Single(c.Faculties);
        Assert.Equal(("Trading", "economy", "tested", true, 3, 3), (row.Name, row.Domain, row.Status, row.Private, row.Guarantees, row.Tested));
        Assert.Equal(new[] { "interpreter", "csharp" }, row.Targets);
        Assert.Equal(new[] { "--public", "--json", "resolve", "catalog", "trad", "--domain", "economy", "--offset", "50", "--limit", "50" },
            AtlasClient.CatalogArgs(" trad ", "economy", 50));
        Assert.Equal(new[] { "--json", "resolve", "catalog", "--offset", "0", "--limit", "50" }, AtlasClient.Scope(AtlasClient.CatalogArgs(null, null), includePrivate: true));
        Assert.Equal(AtlasClient.CardArgs("fac:1"), AtlasClient.Scope(AtlasClient.CardArgs("fac:1"), includePrivate: false));
    }

    [Fact]
    public async Task A_tool_that_does_not_answer_in_time_is_killed_and_said_to_have_timed_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var run = await AtlasClient.RunAsync("ping", new[] { "-n", "30", "127.0.0.1" }, TimeSpan.FromMilliseconds(500));
        Assert.True(run.TimedOut);
        Assert.Contains("no answer within", run.Error);
    }

    [Fact]
    public async Task The_real_atlas_when_one_is_built_answers_a_search_the_parser_reads()
    {
        // Runs only beside a VeinAtlas build (or with VEIN_ATLAS set); the parse tests above cover the rest.
        if (AtlasClient.Find() is not { } atlas) return;
        var run = await AtlasClient.RunAsync(atlas, AtlasClient.SearchArgs("Owner", "shape", 5), TimeSpan.FromSeconds(60));
        Assert.False(run.TimedOut, run.Error);
        Assert.Equal(0, run.Exit);
        var s = AtlasClient.ParseSearch(run.Output);
        Assert.NotEmpty(s.Hits);
        Assert.All(s.Hits, h => Assert.Equal("public", h.Visibility));
        Assert.All(s.Hits, h => Assert.NotEmpty(h.Why));
    }
}
