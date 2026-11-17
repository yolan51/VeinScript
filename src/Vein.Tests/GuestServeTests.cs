using System.Net;
using System.Net.Sockets;
using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// `veinc serve --guest` (Interp.Guest): a stranger's site, as VeinHarbor runs the ones VeinChain handles publish. It
// may not reach this machine or its network, read its secrets, open a peer network, ask kits, run without end, or
// fill the disk. Each refusal is checked next to the same program served as the operator's own, which may.
public class GuestServeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-guest-test-" + Guid.NewGuid().ToString("N"));

    public GuestServeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp folder this test made */ }
    }

    private static IrModule Module(string source)
    {
        var compiled = new VeinCompilerService().Compile(new CompileRequest("guest.vein", source));
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        return compiled.Modules[0];
    }

    private Interp.RenderResult Own(IrModule module, string path = "/") => Interp.Serving(_dir).Render(module, path);

    private Interp.RenderResult Guest(IrModule module, string path = "/", long budget = 5_000_000, long folderBytes = 0) =>
        Interp.Guesting(_dir, budget, folderBytes).Render(module, path);

    // A program that fetches `url` and answers what came back: "200 …" or "failed: <reason>".
    private static IrModule Fetcher(string url) => Module($$"""
        bundle Fetcher by me {
            need "Vein.Web"
            need "Vein.Net"
            shard Ask {
                hear @Request as r { do *Vein.Net.Http.get("{{url}}") }
                hear @Fetched as f { emit @Response { status: 200, body: string(f.status) + " " + f.body } }
                hear @Failed as f { emit @Response { status: 200, body: "failed: " + f.reason } }
            }
        }
        """);

    // A one-line HTTP server on loopback: what a guest must never reach (this machine's node, its dashboard).
    private static (TcpListener Listener, int Port) LocalServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    try { await stream.ReadAsync(buffer); } catch { continue; }
                    var answer = "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nsecret"u8.ToArray();
                    await stream.WriteAsync(answer);
                }
            }
        });
        return (listener, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    [Fact]
    public void A_guest_cannot_fetch_this_machine_by_address_or_by_name()
    {
        var (listener, port) = LocalServer();
        try
        {
            // The operator's own program reaches it: the server is there.
            Assert.Equal("200 secret", Own(Fetcher($"http://127.0.0.1:{port}/")).Body);
            // A guest does not: written as an address, as a name that resolves to it, or as IPv6.
            foreach (var url in new[] { $"http://127.0.0.1:{port}/", $"http://localhost:{port}/", $"http://[::1]:{port}/" })
                Assert.Equal("failed: " + Interp.GuestRefusal, Guest(Fetcher(url)).Body);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void A_guest_cannot_fetch_a_private_network()
    {
        foreach (var url in new[] { "http://10.0.0.1/", "http://192.168.1.1/", "http://172.16.0.1/", "http://169.254.169.254/latest/meta-data/" })
            Assert.Equal("failed: " + Interp.GuestRefusal, Guest(Fetcher(url)).Body);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.0.10", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("64:ff9b::7f00:1", false)]
    public void Public_addresses_are_told_apart(string address, bool isPublic) =>
        Assert.Equal(isPublic, NetHttp.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void A_guest_reads_no_secrets_from_the_environment()
    {
        Environment.SetEnvironmentVariable("VEIN_GUEST_TEST_SECRET", "hunter2");
        try
        {
            var module = Module("""
                bundle Peek by me {
                    need "Vein.Web"
                    shard Look { hear @Request as r { emit @Response { status: 200, body: "[" + env("VEIN_GUEST_TEST_SECRET") + "]" } } }
                }
                """);
            Assert.Equal("[hunter2]", Own(module).Body);
            Assert.Equal("[]", Guest(module).Body);
        }
        finally { Environment.SetEnvironmentVariable("VEIN_GUEST_TEST_SECRET", null); }
    }

    [Fact]
    public void A_guest_that_never_stops_runs_out_of_steps()
    {
        var module = Module("""
            bundle Spin by me {
                need "Vein.Web"
                shard Loop {
                    hear @Request as r {
                        var n = 0
                        while n >= 0 { n += 1 }
                        emit @Response { status: 200, body: "never" }
                    }
                }
            }
            """);
        Assert.Throws<OutOfGas>(() => Guest(module, budget: 100_000));
    }

    [Fact]
    public void A_guest_cannot_fill_the_disk()
    {
        var module = Module("""
            bundle Fill by me {
                need "Vein.Web"
                need "Vein.Files"
                shard Write {
                    hear @Request as r { emit @WriteFile { path: "big.txt", text: "0123456789012345678901234567890123456789", append: true } }
                    hear @FileWritten as w { emit @Response { status: 200, body: "written" } }
                    hear @FileMissing as m { emit @Response { status: 200, body: "refused: " + m.reason } }
                }
            }
            """);
        Assert.Equal("written", Guest(module, folderBytes: 100).Body);
        Assert.Equal("written", Guest(module, folderBytes: 100).Body);
        Assert.StartsWith("refused: ", Guest(module, folderBytes: 100).Body);   // the third would make 120 bytes
        Assert.Equal(80, new FileInfo(Path.Combine(_dir, "big.txt")).Length);
    }

    [Fact]
    public void A_guest_opens_no_peer_network_and_asks_no_kits()
    {
        var module = Module("""
            bundle Reach by me {
                need "Vein.Web"
                need "Vein.Net"
                need "Vein.Rules"
                shard Try {
                    var said: string = ""
                    hear @Request as r {
                        emit *Vein.Net.Peer.@Link { name: #Node, at: "127.0.0.1:9811", key: "k" }
                        emit @AskRules { request: "{}" }
                    }
                    hear @RulesFailed as f { emit @Response { status: f.status, body: f.error } }
                }
            }
            """);
        var answer = Guest(module);
        Assert.Equal(403, answer.Status);
        Assert.Equal("a guest may not ask this machine's kits", answer.Body);
    }
}
