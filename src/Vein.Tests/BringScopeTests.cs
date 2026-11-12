using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// A `bring` binds its builder's parameters as locals, and the interpreter's blocks share their parent's locals: so
// `bring Subheading("a heading")` inside an SF with a parameter named `text` set that SF's `text` to "a heading".
// The VeinChain Door's sign page showed its own heading where the text to sign belonged, and the browser signed
// that. A bring's block now keeps its parameters to itself (IrBlock.Own), as the C# backend's braces always did.
public class BringScopeTests
{
    private static IrModule Module(string src)
    {
        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", src));
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        return r.Entry!;
    }

    [Fact]
    public void A_bring_does_not_overwrite_the_callers_variable_of_the_same_name()
    {
        var module = Module("""
            bundle T by you {
                need "Vein.Web"
                SF page(text: string) {
                    bring Subheading("a heading")
                    emit @Response { status: 200, headers: "", body: "text is " + text }
                }
                shard S {
                    hear @Request as r { do page("mine") }
                }
            }
            """);

        Assert.Equal("text is mine", new Interp().Render(module, "/").Body);
    }

    [Fact]
    public void A_bring_still_sees_the_callers_variables()
    {
        // Its own parameters are its own; what it reads from around it is unchanged.
        var module = Module("""
            bundle T by you {
                need "Vein.Web"
                shard S {
                    hear @Request as r {
                        let who = "ada"
                        bring Paragraph("hello " + who)
                        emit @Render { path: "/" }
                    }
                }
                shard V {
                    var page: string = ""
                    hear @Html as h { page += h.markup }
                    hear @Render as v { emit @Response { status: 200, headers: "", body: page } }
                }
            }
            """);

        Assert.Equal("<p>hello ada</p>", new Interp().Render(module, "/").Body);
    }
}
