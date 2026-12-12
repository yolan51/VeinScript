using System.Text.Json;
using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// VeinContract C1: a faculty's facts, computed by the compiler from its templates — what it consumes, emits and
// modifies, when it runs, and how many commits its answer to one outside event spans.
public class FacultyFactsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-facts-" + Guid.NewGuid().ToString("N"));

    public FacultyFactsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp folder left behind is harmless */ }
    }

    /// A lone file outside any project: its own templates are the faculty.
    private string Trade(string approver) => WriteFile("Trade.vein", $$"""
        bundle Trade by t {
            publicator P {
                shape $Wallet { coins: int = 0 }
                shape $Stock { count: int = 0 }
                mark #Traded
                mark #Pending
                event @TradeRequested { price: int }
                event @TradeApproved { price: int }
                event @TradeCompleted { price: int }
                event @TradeRejected { price: int }
                shared("Trades coins for stock in one step.")
                shard Trader group 3 {
                    hear @TradeRequested as r {
                        target $Wallet $Stock not #Traded as w {
                            if w.Wallet.coins < r.price {
                                emit @TradeRejected { price: r.price }
                            } else {
                                w.Wallet.coins -= r.price
                                w.Stock.count += 1
                                mark w #Traded
                                emit @TradeCompleted { price: r.price }
                            }
                        }
                    }
                }
                shared("Approves a trade; the settling happens later.")
                shard Approver {
                    hear @TradeRequested as r {
        {{approver}}
                        emit @TradeApproved { price: r.price }
                    }
                }
                shared("Settles an approved trade.")
                shard Settler {
                    hear @TradeApproved group 8 as a {
                        target $Wallet as w {
                            w.Wallet.coins -= a.price
                            mark w #Traded
                        }
                        emit @TradeCompleted { price: a.price }
                    }
                }
            }
        }
        """);

    private string WriteFile(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void A_one_step_faculty_says_what_it_consumes_emits_modifies_and_when_it_runs()
    {
        var f = FacultyFacts.For(Trade(""), new[] { "!Trader" });
        Assert.Equal(new[] { "*t.Trade.P.!Trader" }, f.Templates);
        Assert.Empty(f.Unknown);
        Assert.Equal(new[] { "@TradeRequested" }, f.Consumes);
        Assert.Equal(new[] { "@TradeCompleted", "@TradeRejected" }, f.Emits);
        Assert.Empty(f.Internal);
        Assert.Equal(new[] { "$Stock", "$Wallet" }, f.Modifies);
        Assert.Equal(new[] { "#Traded" }, f.Gives);
        Assert.Equal(new[] { "#Traded" }, f.Refuses);
        Assert.Equal(new[] { "$Stock.count", "$Wallet.coins" }, f.Unfolded);
        var run = Assert.Single(f.Runs);
        Assert.Equal(("hear @TradeRequested", 3, 1), (run.Trigger, run.Group, run.Commits));
    }

    [Fact]
    public void An_answer_that_changes_state_in_two_events_spans_two_commits()
    {
        var f = FacultyFacts.For(Trade("                target $Wallet as p { mark p #Pending }"), new[] { "Approver", "Settler" });
        Assert.Equal(new[] { "@TradeRequested" }, f.Consumes);
        Assert.Equal(new[] { "@TradeApproved" }, f.Internal);
        var run = Assert.Single(f.Runs);   // @TradeApproved is a step inside, not a trigger
        Assert.Equal(new[] { "@TradeRequested", "@TradeApproved" }, run.Chain);
        Assert.Equal(2, run.Commits);
        Assert.Equal(2, f.MaxCommits);
        Assert.Contains("spans 2 commits", FacultyFacts.Render(f));
    }

    [Fact]
    public void A_step_that_only_passes_the_event_on_adds_no_commit()
    {
        var f = FacultyFacts.For(Trade(""), new[] { "Approver", "Settler" });
        Assert.Equal(1, Assert.Single(f.Runs).Commits);
    }

    [Fact]
    public void No_name_means_the_templates_written_in_the_file_and_an_unknown_name_is_said()
    {
        string file = Trade("");
        Assert.Equal(3, FacultyFacts.For(file, Array.Empty<string>()).Templates.Count);
        var f = FacultyFacts.For(file, new[] { "Trader", "Nope" });
        Assert.Single(f.Templates);
        Assert.Equal(new[] { "Nope" }, f.Unknown);
    }

    [Fact]
    public void A_developer_s_own_faculty_counts_though_its_shard_is_neither_shared_nor_in_a_publicator()
    {
        string file = WriteFile("Fishing.vein", """
            bundle Fishing by me {
                shape $Bag { fish: int = 0 }
                event @Caught { weight: float }
                shard Fishing {
                    hear @Caught as c {
                        target $Bag as b { b.Bag.fish += 1 }
                    }
                }
            }
            """);
        var f = FacultyFacts.For(file, Array.Empty<string>());
        Assert.Equal(new[] { "*me.Fishing.!Fishing" }, f.Templates);
        Assert.Equal(new[] { "@Caught" }, f.Consumes);
        Assert.Equal(new[] { "$Bag" }, f.Modifies);
        Assert.Equal(1, Assert.Single(f.Runs).Commits);
    }

    [Fact]
    public void The_json_is_plain_data_with_its_format_and_evidence()
    {
        var f = FacultyFacts.For(Trade(""), new[] { "Trader" });
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(FacultyFacts.Json(f)));
        var root = doc.RootElement;
        Assert.Equal(FacultyFacts.Format, root.GetProperty("format").GetString());
        Assert.Contains("compiler", root.GetProperty("evidence").GetString());
        Assert.Equal("@TradeRequested", root.GetProperty("consumes")[0].GetString());
        Assert.Equal(1, root.GetProperty("runs")[0].GetProperty("commits").GetInt32());
        Assert.Equal(3, root.GetProperty("runs")[0].GetProperty("group").GetInt32());
    }
}
