using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// VeinChain's VeinWallet checks every minute whether a recovery has started against its handle, and must be seen
// when one has. `@Attention` asks the host to bring the window forward; with no window it is printed, never dropped.
// And `every N` had never run in a desktop app at all: the window host stepped frames and not the wall clock.
public class AttentionTests
{
    private static IrModule Module(string src)
    {
        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", src));
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        return r.Entry!;
    }

    private const string Source = """
        bundle T by you {
            need "Vein.Desktop"
            shard S {
                every 60 { emit *Vein.Desktop.Events.@Attention { title: "Wallet", text: "a recovery started" } }
            }
        }
        """;

    [Fact]
    public void With_no_window_attention_is_printed()
    {
        var output = new StringWriter();
        var interp = new Interp { Output = output };
        interp.Boot(Module(Source));
        interp.FireEvery();
        Assert.Contains("⚠ Wallet: a recovery started", output.ToString());
    }

    [Fact]
    public void A_host_that_shows_windows_takes_it_instead()
    {
        var output = new StringWriter();
        var asked = new List<string>();
        var interp = new Interp { Output = output, HostRequest = (name, p) => { asked.Add(name + " " + p["text"]); return true; } };
        interp.Boot(Module(Source));
        interp.AdvanceEvery(59);
        Assert.Empty(asked);
        interp.AdvanceEvery(1);
        Assert.Equal(new[] { "Attention a recovery started" }, asked);
        Assert.DoesNotContain("⚠", output.ToString());
    }
}
