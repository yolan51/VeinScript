using Vein.Compiler.Backends;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// D35: `target $S on near(who, r) as x` — every identity within r of who, from a grid both runtimes share
// (PlaceGrid). The grid is checked here against brute force; the interpreter through programs; the compiled
// runtime by samples/near.vein in tools/check-backend.sh, at one thread and at four.
public class NearTests
{
    // ---- the grid, against a scan ------------------------------------------------------------------------------

    private static long[] Scan(List<(long Id, double X, double Y, double Z)> places, long who, double r)
    {
        var centre = places.FirstOrDefault(p => p.Id == who);
        if (centre.Id == 0 || r < 0) return Array.Empty<long>();
        return places.Where(p => p.Id != who && (p.X - centre.X) * (p.X - centre.X) + (p.Y - centre.Y) * (p.Y - centre.Y)
                                              + (p.Z - centre.Z) * (p.Z - centre.Z) <= r * r)
                     .Select(p => p.Id).OrderBy(id => id).ToArray();
    }

    [Theory]
    [InlineData(1, 0.5)]
    [InlineData(2, 3.0)]
    [InlineData(3, 8.0)]
    [InlineData(4, 40.0)]
    [InlineData(5, 1000.0)]
    public void The_grid_finds_exactly_what_a_scan_finds_in_spawn_order(int seed, double r)
    {
        var rng = new Random(seed);
        var places = Enumerable.Range(1, 400)
            .Select(i => ((long)i, rng.NextDouble() * 200 - 100, rng.NextDouble() * 10, rng.NextDouble() * 200 - 100))
            .ToList();
        var grid = new PlaceGrid(() => places);
        foreach (long who in new long[] { 1, 17, 200, 399 })
            Assert.Equal(Scan(places, who, r), grid.Near(who, r));
    }

    [Fact]
    public void A_flat_world_and_points_on_cell_edges_are_found()
    {
        // Every z at 0 (a 2D game), and neighbours exactly on the radius and on the cell boundaries.
        var places = new List<(long, double, double, double)>
        {
            (1, 0, 0, 0), (2, 8, 0, 0), (3, -8, 0, 0), (4, 0, 8, 0), (5, 8.0001, 0, 0), (6, 16, 0, 0), (7, -0.0001, 0, 0),
        };
        var grid = new PlaceGrid(() => places);
        Assert.Equal(new long[] { 2, 3, 4, 7 }, grid.Near(1, 8.0));
        Assert.Equal(new long[] { 2, 5 }, grid.Near(6, 8.0));
    }

    [Fact]
    public void Who_is_never_near_itself_and_a_radius_of_zero_is_the_very_spot()
    {
        var places = new List<(long, double, double, double)> { (1, 1, 1, 1), (2, 1, 1, 1), (3, 1, 1, 1.5) };
        var grid = new PlaceGrid(() => places);
        Assert.Equal(new long[] { 2 }, grid.Near(1, 0.0));
        Assert.Equal(new long[] { 2, 3 }, grid.Near(1, 0.5));
    }

    [Fact]
    public void Nothing_for_an_unplaced_identity_a_negative_or_NaN_radius_and_everything_for_infinity()
    {
        var places = new List<(long, double, double, double)> { (1, 0, 0, 0), (2, 1e9, 0, 0), (3, -1e9, 5, 5) };
        var grid = new PlaceGrid(() => places);
        Assert.Empty(grid.Near(9, 10.0));
        Assert.Empty(grid.Near(0, 10.0));
        Assert.Empty(grid.Near(1, -1.0));
        Assert.Empty(grid.Near(1, double.NaN));
        Assert.Equal(new long[] { 2, 3 }, grid.Near(1, double.PositiveInfinity));
    }

    [Fact]
    public void A_grid_is_rebuilt_only_after_the_runtime_says_places_moved()
    {
        var places = new List<(long, double, double, double)> { (1, 0, 0, 0), (2, 50, 0, 0) };
        int builds = 0;
        var grid = new PlaceGrid(() => { builds++; return places.ToList(); });

        Assert.Empty(grid.Near(1, 8.0));
        places[1] = (2, 5, 0, 0);
        Assert.Empty(grid.Near(1, 8.0));          // not told: the grid is where things stood
        Assert.Equal(1, builds);

        grid.Moved();
        Assert.Equal(new long[] { 2 }, grid.Near(1, 8.0));
        Assert.Equal(new long[] { 1 }, grid.Near(2, 8.0));   // same radius, same grid
        Assert.Equal(2, builds);

        Assert.Single(grid.Near(1, 2000.0));       // another radius, another grid
        Assert.Equal(3, builds);
    }

    // ---- programs, on the interpreter ----------------------------------------------------------------------------

    private static CompilationResult Compile(string src) =>
        new VeinCompilerService().Compile(new CompileRequest("t.vein", src));

    private static string Run(string body, int ticks = 1)
    {
        var r = Compile(Program(body));
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        var sw = new StringWriter();
        new Interp { Ticks = ticks }.Run(r.Modules[0], new StringReader(""), sw);
        return sw.ToString().Replace("\r\n", "\n");
    }

    private static string Program(string body) =>
        "bundle T by me {\n" +
        "  need \"Vein.Transform\"\n  need \"Vein.Core\"\n" +
        "  shape $Tag { n: int = 0 }\n" +
        "  mark #Guard\n  mark #Hidden\n" +
        body + "\n}";

    private const string Seed = """
          shard Seed { run once {
            let g = spawn()
            attach $Position to g { }
            attach $Tag to g { n: 0 }
            mark g #Guard
            let a = spawn()
            attach $Position to a { x: 3.0 }
            attach $Tag to a { n: 1 }
            let b = spawn()
            attach $Position to b { x: -4.0, z: 4.0 }
            attach $Tag to b { n: 2 }
            mark b #Hidden
            let c = spawn()
            attach $Position to c { y: 7.0 }
            attach $Tag to c { n: 3 }
            let d = spawn()
            attach $Position to d { x: 30.0 }
            attach $Tag to d { n: 4 }
            let e = spawn()
            attach $Position to e { x: 1.0 }
          } }
        """;

    private static string Show(string query) => Seed + $$"""
          shard Show { settled {
            target $Position #Guard as g {
              var seen = ""
              {{query}} { seen = seen + " " + w.Tag.n }
              emit *Vein.Console.Io.@Print { text: "seen:" + seen }
            }
          } }
        """;

    [Fact]
    public void Near_yields_who_carries_the_query_within_the_radius_in_spawn_order_never_who()
    {
        // e is near but has no $Tag; d is too far; g is the guard itself.
        Assert.Contains("seen: 1 2 3", Run(Show("target $Tag on near(g, 8.0) as w")));
    }

    [Fact]
    public void Near_honours_marks_and_not()
    {
        Assert.Contains("seen: 1 3\n", Run(Show("target $Tag not #Hidden on near(g, 8.0) as w")));
        Assert.Contains("seen: 2\n", Run(Show("target $Tag #Hidden on near(g, 8.0) as w")));
    }

    [Fact]
    public void Near_measures_where_things_stood_at_the_last_commit()
    {
        // The walk lands at the tick's commit; `settled` sees it there. Within one hear, a move is not seen until
        // the commit after it — as a scan of another identity's place reads it (RULES 13).
        var output = Run(Seed + """
              event @Step { }
              shard Walk {
                each tick as t { target $Tag $Position as w { if w.Tag.n == 4 { w.Position.x = 5.0 } } }
                hear @Step as s {
                  target $Tag $Position as w { if w.Tag.n == 1 { w.Position.x = 100.0 } }
                  var seen = ""
                  target $Position #Guard as g { target $Tag on near(g, 8.0) as w { seen = seen + " " + w.Tag.n } }
                  emit *Vein.Console.Io.@Print { text: "in the hear:" + seen }
                }
              }
              shard Show { settled {
                var seen = ""
                target $Position #Guard as g { target $Tag on near(g, 8.0) as w { seen = seen + " " + w.Tag.n } }
                emit *Vein.Console.Io.@Print { text: "settled:" + seen }
                emit @Step { }
              } }
            """, ticks: 1);
        Assert.Contains("settled: 1 2 3 4", output);
        Assert.Contains("in the hear: 1 2 3 4", output);
    }

    [Fact]
    public void A_child_is_near_where_it_really_is()
    {
        var output = Run("""
              shard Seed { run once {
                let g = spawn()
                attach $Position to g { }
                mark g #Guard
                let p = spawn()
                attach $Position to p { x: 20.0 }
                let c = spawn()
                attach $Position to c { x: -15.0 }
                attach $Tag to c { n: 7 }
                attach $Parent to c { of: p }
              } }
              shard Show { settled {
                var seen = ""
                target $Position #Guard as g { target $Tag on near(g, 8.0) as w { seen = seen + " " + w.Tag.n } }
                emit *Vein.Console.Io.@Print { text: "seen:" + seen }
              } }
            """, ticks: 2);
        Assert.Contains("seen: 7", output);   // its $Position (-15) is local; its $World is 5
    }

    // ---- the word ----------------------------------------------------------------------------------------------

    [Fact]
    public void Near_anywhere_but_on_is_VS0421_and_a_wrong_count_too()
    {
        var call = Compile(Program("shard S { run once { let n = near(1, 2.0) } }"));
        Assert.Contains(call.Diagnostics, d => d.Code == "VS0421");

        var count = Compile(Program("shard S { run once { target $Tag on near(1) as t { } } }"));
        Assert.Contains(count.Diagnostics, d => d.Code == "VS0421");
    }

    [Fact]
    public void A_local_or_a_fn_called_near_is_still_the_programs_own()
    {
        var output = Run("""
              fn near(a: float, b: float) return bool { return a - b < 0.01 and b - a < 0.01 }
              shard S { run once {
                let near = 3
                emit *Vein.Console.Io.@Print { text: "local " + near }
              } }
              shard F { run once { emit *Vein.Console.Io.@Print { text: "fn " + near(1.0, 1.0) } } }
            """);
        Assert.Contains("local 3", output);
        Assert.Contains("fn true", output);
    }

    // ---- compiled code -------------------------------------------------------------------------------------------

    private static string Emit(string body)
    {
        var diag = new DiagnosticBag();
        var tokens = new Lexer("bundle T by me {\n  shape $Tag { n: int = 0 }\n  mark #Guard\n  mark #Hidden\n" + body + "\n}", "t.vein", diag).Tokenize();
        var unit = new Parser(tokens, diag).ParseUnit();
        var module = new Lower(diag, null).LowerBundle(unit.Bundles[0]);
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items.Select(d => d.ToString())));
        var result = new CSharpBackend().Emit(module);
        Assert.True(result.Success);
        return result.Files[0].Contents;
    }

    [Fact]
    public void Compiled_near_walks_the_grid_and_only_a_program_that_asks_gets_one()
    {
        var asks = Emit("  shape $Position { x: float, y: float, z: float }\n" +
                        "  shard S { settled { target $Position #Guard as g { target $Tag not #Hidden on near(g, 8.0) as w { } } } }");
        Assert.Contains("World.Near<Tag>((int)(", asks);
        Assert.Contains("world.Places = new Vein.Compiler.Ir.PlaceGrid(() => __Places(world));", asks);
        Assert.Contains("World.MarkedAs<Marks.Hidden>", asks);

        var not = Emit("  shape $Position { x: float, y: float, z: float }\n" +
                       "  shard S { settled { target $Position #Guard as g { target $Tag on g as w { } } } }");
        Assert.DoesNotContain("Places", not);
    }
}
