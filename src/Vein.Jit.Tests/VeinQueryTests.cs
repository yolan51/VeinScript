using ShardECS.SECS.Systems;
using Vein.Compiler.Service;
using Vein.Jit;
using Vein.Runtime.SECS;
using Xunit;

namespace Vein.Jit.Tests;

// A target keeps its population and is TOLD what changed (VeinWorld.Query, docs/PERF.md "Targets that update"):
// a change to a type it does not read leaves it alone, a change to one it reads re-tests only that identity, and the
// answer is always the one a full scan would give, ascending by id.
public class VeinQueryTests
{
    private struct P : IVeinComponent<P>
    {
        public int X;
        public static P Fold(P committed, ReadOnlySpan<(P Snapshot, P Current)> contributions) => committed;
    }
    private struct Other : IVeinComponent<Other>
    {
        public static Other Fold(Other committed, ReadOnlySpan<(Other Snapshot, Other Current)> contributions) => committed;
    }
    private struct Mob : IIdentityTag { }
    private struct Frozen : IIdentityTag { }
    private struct Flag : IIdentityTag { }

    private static readonly VeinQuery MobNotFrozen = new("$P|#Mob|!#Frozen",
        [VeinQuery.Needs<P>(), VeinQuery.Needs<Mob>()], [typeof(Frozen)],
        static (w, id) => w.Has<P>(id) && w.MarkedAs<Mob>(id) && !w.MarkedAs<Frozen>(id));

    private static (VeinWorld World, int[] Ids) World(int n)
    {
        var w = new VeinWorld();
        var ids = new int[n];
        for (int i = 0; i < n; i++)
        {
            ids[i] = w.Spawn();
            w.Attach(ids[i], new P { X = i });
            w.MarkLater<Mob>(ids[i]);
        }
        w.Commit();
        return (w, ids);
    }

    [Fact]
    public void A_change_to_a_type_the_target_does_not_read_keeps_its_population()
    {
        var (w, ids) = World(100);
        var first = w.Query(MobNotFrozen);
        Assert.Equal(ids, first);

        w.MarkLater<Flag>(ids[5]);
        int loner = w.Spawn();
        w.Attach(loner, new Other());
        w.Commit();

        Assert.Same(first, w.Query(MobNotFrozen));   // not even copied: nothing it reads changed
    }

    [Fact]
    public void Gaining_or_losing_a_mark_moves_an_identity_in_or_out_in_id_order()
    {
        var (w, ids) = World(100);
        w.Query(MobNotFrozen);

        w.MarkLater<Frozen>(ids[10]);   // excluded: leaves
        w.UnmarkLater<Mob>(ids[20]);    // required: leaves
        w.Commit();
        Assert.Equal(ids.Where((_, i) => i != 10 && i != 20), w.Query(MobNotFrozen));

        w.UnmarkLater<Frozen>(ids[10]); // comes back, in its place
        w.Destroy(ids[30]);             // gone with everything it carried
        w.Commit();
        Assert.Equal(ids.Where((_, i) => i != 20 && i != 30), w.Query(MobNotFrozen));

        int late = w.Spawn();           // a new identity joins once it qualifies
        w.Attach(late, new P());
        w.MarkLater<Mob>(late);
        w.Commit();
        Assert.Equal(late, w.Query(MobNotFrozen)[^1]);
    }

    [Fact]
    public void Many_changes_at_once_give_the_same_answer_as_a_scan()
    {
        var (w, ids) = World(1000);
        w.Query(MobNotFrozen);
        for (int i = 0; i < ids.Length; i += 3) w.MarkLater<Frozen>(ids[i]);   // a third: rebuilt, not updated
        w.Commit();
        Assert.Equal(ids.Where((_, i) => i % 3 != 0), w.Query(MobNotFrozen));
    }

    [Fact]
    public void A_target_on_four_marks_and_a_not_mark_agrees_compiled_as_interpreted()
    {
        // The backend used to leave out any target on more than three marks, with only a note. Now the whole
        // target is one query, and the identities going in and out of it each frame are the interpreter's.
        const string src = """
            bundle T by you {
                shape $H { hp: int }
                shape $Turn { n: int }
                mark #A
                mark #B
                mark #C
                mark #D
                mark #X
                builder Unit { $H   mark #A   mark #B   mark #C   mark #D }
                shard Make { run once {
                    bring Unit(1)
                    bring Unit(2)
                    bring Unit(3)
                    bring Unit(4)
                    let c = spawn()
                    attach $Turn to c { n: 0 }
                } }
                shard Step { each tick {
                    target $Turn as c {
                        c.Turn.n += 1
                        target $H as u {
                            if u.H.hp == c.Turn.n { mark u #X }
                            if u.H.hp == c.Turn.n - 1 { unmark u #X }
                        }
                    }
                } }
                shard Show { settled {
                    target $H #A #B #C #D not #X as u { emit *Vein.Console.Io.@Print { text: "in " + u.H.hp } }
                } }
            }
            """;

        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", src));
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));

        var interpreted = new StringWriter();
        new Vein.Compiler.Ir.Interp { Ticks = 3 }.Run(r.Entry!, new StringReader(""), interpreted);
        string expected = interpreted.ToString().Replace("\r\n", "\n").Trim();
        Assert.Equal("in 2\nin 3\nin 4\nin 1\nin 3\nin 4\nin 1\nin 2\nin 4", expected);

        var compiled = VeinBuild.Compile(r.Entry!);
        Assert.True(compiled.Success, compiled.Report());
        var original = Console.Out;
        var buffer = new StringWriter();
        Console.SetOut(buffer);
        try { VeinBuild.Run(compiled.Assembly!, 3); }
        finally { Console.SetOut(original); }
        Assert.Equal(expected, buffer.ToString().Replace("\r\n", "\n").Trim());
    }
}
