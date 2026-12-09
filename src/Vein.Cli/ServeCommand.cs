using System.Net;
using System.Text;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Project;
using Vein.Hosting;



/// `veinc serve <file> --port N` — bind a port and answer real HTTP with the program's @Response.
///
/// stdlib/Web.vein has always declared @Request/@Response, and `veinc render` has always fired a FAKE
/// @Request to prove a page assembles. This is the same pipeline with a socket in front: nothing in the
/// language or the interpreter changes, because a request was already the boot event. That is why this
/// command is ~100 lines rather than a web framework.
///
/// One request = one Render = one fresh interpreter. A page that depended on the last visitor's state
/// would be a bug in a request/response model, and a per-request world makes that structurally
/// impossible — the same reason `veinc render` is one-shot. It is also why requests can run AT ONCE, each
/// on a worker of its own: they share only the lowered module, which nothing writes.
///
/// A served program can ask KITS to answer (stdlib Vein.Rules, D34): `@AskRules` runs the kits under the
/// project's `.veinproj` "Bundles" folders in a fresh world of their own, through Vein.Hosting's rules runner,
/// and the answer is heard in the same request. That is how VeinWagon's API is a VeinScript program.
///
/// Files in the project's `public/` folder are sent as they are (PublicFile): a program answers in text, so a
/// download or an image comes from there.
internal static class ServeCommand
{
    /// Requests answered at once; more wait for a worker, rather than starting a thread each. `--workers N` sets it.
    ///
    /// A served request mostly WAITS: on a database (@Fetch), a kit, another service. Its worker holds a thread while
    /// it does, so one worker per processor (what this was until 2026-11-25) answered a program that asks a database
    /// ~160 ms away about 25 requests a second on four processors, with the processors idle (Syrup Cards' API).
    /// Waiting costs nothing, so a program of ours gets many workers. A guest's code is a stranger's, whose cost is
    /// its own steps more than waiting: it keeps one per processor.
    internal static int DefaultWorkers(bool guest) =>
        guest ? Math.Max(2, Environment.ProcessorCount) : Math.Max(64, Environment.ProcessorCount * 8);

    /// `veinc serve --guest`: the program is a stranger's (VeinHarbor hosts the sites VeinChain handles publish).
    /// Each request runs as Interp.Guesting: nothing on this machine or its network, no env(), no peers or kits,
    /// at most `Steps` steps and `Seconds` seconds, an answer of at most `BodyBytes`, a folder of at most
    /// `FolderBytes`.
    internal sealed record GuestLimits(long Steps, int Seconds, int BodyBytes, long FolderBytes)
    {
        public static GuestLimits Default(long folderMb) => new(5_000_000, 15, 4 * 1024 * 1024, folderMb * 1024 * 1024);
    }

    /// The program as lowered, swapped for a new one when its files change (Fresh). Requests read `Module` once
    /// each, so one already running finishes on the version it started with.
    private sealed class Served(IrModule module, DateTime stamp)
    {
        public volatile IrModule Module = module;
        public DateTime Stamp = stamp;
        public DateTime Looked = DateTime.UtcNow;
        public readonly object Gate = new();
    }

    public static int Serve(string path, string source, int port, string host, GuestLimits? guest = null, int workers = 0)
    {
        if (workers <= 0) workers = DefaultWorkers(guest is not null);
        string projectDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        DateTime stamp = NewestVein(projectDir);
        if (Build(path, source, projectDir) is not var (module, name)) return 1;
        var served = new Served(module, stamp);

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://{host}:{port}/");
        try { listener.Start(); }
        catch (HttpListenerException ex)
        {
            // The overwhelmingly common cause on Windows: a non-loopback prefix needs a URL ACL. Say so,
            // with the command that fixes it, rather than printing "Access is denied".
            Console.Error.WriteLine($"cannot bind http://{host}:{port}/ — {ex.Message}");
            if (!IsLoopback(host))
                Console.Error.WriteLine($"  (a non-localhost prefix needs a reservation: " +
                                        $"netsh http add urlacl url=http://{host}:{port}/ user=%USERNAME%)");
            return 1;
        }

        Console.Error.WriteLine($"serving {name} on http://{host}:{port}/{(guest is null ? "" : " as a guest")}, {workers} requests at once  (Ctrl+C to stop)");

        // The kits a program may ask (Vein.Rules), read on the first ask: a program that asks none never scans.
        var rules = new Lazy<VeinRules>(() => VeinRules.ForProject(projectDir));
        using var slots = new SemaphoreSlim(workers, workers);
        // The pool adds a thread only every half second or so past its minimum: without this, a burst of requests that
        // all wait would queue behind the pool's slow growth instead of running.
        ThreadPool.GetMinThreads(out int minWorker, out int minIo);
        if (minWorker < workers + 8) ThreadPool.SetMinThreads(workers + 8, minIo);

        // Ctrl+C should close the port, not abandon it: an HttpListener left running holds the prefix
        // until the process dies, and a half-dead listener is exactly the state that makes the next run
        // fail to bind.
        using var stopping = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopping.Set(); try { listener.Stop(); } catch { } };

        while (!stopping.IsSet)
        {
            HttpListenerContext ctx;
            try { ctx = listener.GetContext(); }
            catch when (stopping.IsSet) { break; }      // Stop() unblocked us — an ordinary shutdown
            catch (Exception ex) { Console.Error.WriteLine($"accept failed: {ex.Message}"); continue; }

            slots.Wait();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Fresh(served, path, projectDir); Handle(ctx, served.Module, projectDir, rules, guest); }
                finally { slots.Release(); }
            });
        }

        Console.Error.WriteLine("stopped.");
        return 0;
    }

    private static void Handle(HttpListenerContext ctx, IrModule module, string baseDir, Lazy<VeinRules> rules, GuestLimits? guest)
    {
        string requestPath = ctx.Request.Url?.AbsolutePath ?? "/";
        try
        {
            // A file in the project's public/ folder goes out as it is — a download, an image: a program answers in
            // text, so bytes come from here. GET and HEAD only; every other path is the program's, as before.
            if (ctx.Request.HttpMethod is "GET" or "HEAD" && PublicFile(baseDir, requestPath) is { } file)
            {
                SendFile(ctx, file);
                return;
            }

            // Query string arrives as boot payload fields, so `?name=x` reads as `r.name` — the same
            // shape `veinc render --set name=x` already produces. One surface, two drivers.
            var inputs = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (string? k in ctx.Request.QueryString.AllKeys)
                if (k is not null) inputs[k] = ctx.Request.QueryString[k];

            // AFTER the query string, deliberately. These describe what the client actually did, so a
            // request carrying `?method=DELETE` must not be able to talk the program into believing it.
            inputs["method"] = ctx.Request.HttpMethod;
            inputs["body"] = ReadBody(ctx.Request);
            // `Name: Value` per line, as @Fetch carries them: an API key arrives here, never in the URL.
            inputs["headers"] = string.Join("\n", ctx.Request.Headers.AllKeys
                .Where(k => k is not null).Select(k => k + ": " + ctx.Request.Headers[k]));

            // A submitted form arrives as application/x-www-form-urlencoded, so its fields land beside
            // the query string ones and `hear @Request as r { r.name }` reads either without caring which
            // it was — the same field, whether typed in a URL or posted from a form.
            if (IsFormPost(ctx.Request))
                foreach (var (key, value) in ParseForm(Str(inputs["body"])))
                    inputs[key] = value;

            // CONFINED: the program runs once per REQUEST, so a path it is handed is the client's. Its files stay
            // inside the project folder, and a refusal it does not hear is printed here (Interp.Serving).
            var interp = guest is null
                ? Interp.Serving(baseDir, Console.Error)
                : Interp.Guesting(baseDir, guest.Steps, guest.FolderBytes, Console.Error);
            interp.HostRequest = (name, payload) => VeinRules.Answer(interp, () => rules.Value, name, payload);

            Interp.RenderResult result;
            if (guest is null)
            {
                result = interp.Render(module, requestPath, inputs);
            }
            else
            {
                // A guest's steps are capped by its budget; this caps its waiting too. A request that runs past it
                // is answered, and its worker ends when the budget does.
                var running = Task.Run(() => interp.Render(module, requestPath, inputs));
                if (!running.Wait(TimeSpan.FromSeconds(guest.Seconds))) { Write(ctx, 503, TookTooLong); return; }
                result = running.Result;
                if (result.Body is { } big && Encoding.UTF8.GetByteCount(big) > guest.BodyBytes)
                {
                    Write(ctx, 500, $"this site's answer is larger than {guest.BodyBytes / (1024 * 1024)} MB");
                    return;
                }
            }

            // No @Response is a 404, not a crash: the program simply had nothing to say about this path,
            // which is what an unrouted URL IS.
            if (result.Body is null) { Write(ctx, 404, $"no @Response for {requestPath}"); return; }
            Write(ctx, (int)result.Status, result.Body, result.Headers);
        }
        catch (Exception ex) when (ex is OutOfGas || ex.InnerException is OutOfGas)
        {
            // A guest that used its whole step budget: the request is answered, the server goes on.
            Console.Error.WriteLine($"  ! {requestPath}: {(ex as OutOfGas ?? ex.InnerException)!.Message}");
            try { Write(ctx, 503, TookTooLong); } catch { }
        }
        catch (Exception ex)
        {
            // One failing request must never take the server down — the console loop learned the same
            // lesson (Interp.Run guards each action separately).
            Console.Error.WriteLine($"  ! {requestPath}: {ex.Message}");
            try { Write(ctx, 500, "internal error"); } catch { }
        }
    }

    private const string TookTooLong = "this site took too long to answer";

    /// Load, link and lower the program, with its diagnostics printed; null when it does not compile.
    ///
    /// RULES 18, a need links: a bundle that needs one installed in its project's bundles/ is linked with it, as
    /// `veinc render` and `run` do, so the needed bundle's shards answer here too. Lowered alone, its events were
    /// declared and nobody heard them (the VeinChain Door's @AskProfile).
    private static (IrModule Module, string Name)? Build(string path, string source, string projectDir)
    {
        var diagnostics = new DiagnosticBag();
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        foreach (var d in diagnostics.Items) Console.Error.WriteLine(d);
        if (diagnostics.HasErrors) return null;

        var bundle = unit.Bundles.FirstOrDefault();
        if (bundle is null)
        {
            // An `app` manifest holds `load`s, not bundles, so it lands here with nothing to serve.
            // Naming that explicitly beats "no bundle to serve", which reads like the file was empty.
            Console.Error.WriteLine(unit.Apps.Count > 0
                ? $"`veinc serve` cannot serve an app manifest yet — `app {unit.Apps[0].Name}` loads " +
                  $"{unit.Apps[0].Loads.Count} bundle(s); linking them into one program is the app " +
                  $"link+run follow-on (docs/RUNTIME.md §5). Serve a single bundle file instead."
                : "no bundle to serve");
            return null;
        }

        var linkDiagnostics = new DiagnosticBag();
        var linked = AppLinker.LinkNeeds(path, source, linkDiagnostics);
        foreach (var d in linkDiagnostics.Items) Console.Error.WriteLine(d);
        if (linkDiagnostics.HasErrors) return null;

        if (linked is not null)
        {
            Console.Error.WriteLine($"linked {linked.Bundles.Count} bundle(s) [{string.Join(", ", linked.Bundles)}]");
            LockCommand.Record(projectDir, linked.OutsideUses);
            return (linked.Module, bundle.Name);
        }

        var lower = new Lower(diagnostics, projectDir);
        var module = lower.LowerBundle(bundle);
        if (diagnostics.HasErrors)
        {
            foreach (var d in diagnostics.Items) Console.Error.WriteLine(d);
            return null;
        }
        LockCommand.Record(projectDir, lower.OutsideUses);
        return (module, bundle.Name);
    }

    /// The program is lowered once, not per request (lowering is pure, and the per-request freshness that matters is
    /// the interpreter's world). But a site deploys by copying its files: so, at most every 2 s, on a request, the
    /// newest `.vein` in its folder is looked at, and a program whose files changed is lowered again. One that no
    /// longer compiles keeps answering with the last version that did, and says why on the console.
    private static void Fresh(Served served, string path, string projectDir)
    {
        lock (served.Gate)
        {
            if (DateTime.UtcNow - served.Looked < TimeSpan.FromSeconds(2)) return;
            served.Looked = DateTime.UtcNow;
            DateTime newest = NewestVein(projectDir);
            if (newest <= served.Stamp) return;
            served.Stamp = newest;
            string source;
            try { source = File.ReadAllText(path); }
            catch (Exception ex) { Console.Error.WriteLine($"changed, but not readable ({ex.Message}): the last version still answers"); return; }
            if (Build(path, source, projectDir) is var (module, name))
            {
                served.Module = module;
                Console.Error.WriteLine($"reloaded {name}: its files changed");
            }
            else
            {
                Console.Error.WriteLine("changed, and does not compile: the last version still answers");
            }
        }
    }

    /// When a `.vein` file in the project folder last changed (its public/ files are sent as they are, and need none).
    private static DateTime NewestVein(string projectDir)
    {
        DateTime newest = DateTime.MinValue;
        try
        {
            foreach (string file in Directory.EnumerateFiles(projectDir, "*.vein", SearchOption.AllDirectories))
            {
                var at = File.GetLastWriteTimeUtc(file);
                if (at > newest) newest = at;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return newest;
    }

    /// The file under `<project>/public/` a request path names, or null: confined to that folder (no `..`, no hidden
    /// `.name` part), and only a file that exists.
    internal static string? PublicFile(string projectDir, string requestPath)
    {
        string relative = Uri.UnescapeDataString(requestPath).Replace('\\', '/').Trim('/');
        if (relative.Length == 0 || relative.Split('/').Any(part => part.Length == 0 || part.StartsWith('.'))) return null;
        string root = Path.GetFullPath(Path.Combine(projectDir, "public")) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    private static void SendFile(HttpListenerContext ctx, string file)
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".txt" or ".md" or ".sh" or ".ps1" or ".cmd" or ".vein" => "text/plain; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
            ".json" => "application/json",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".ico" => "image/x-icon",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".gz" or ".tgz" => "application/gzip",
            _ => "application/octet-stream",
        };
        using var input = File.OpenRead(file);
        ctx.Response.ContentLength64 = input.Length;
        using var output = ctx.Response.OutputStream;
        if (ctx.Request.HttpMethod != "HEAD") input.CopyTo(output);
    }

    /// The request body as text, or "" when there is none. Capped: a body is read fully into memory to
    /// become one payload field, so an unbounded one would be an unbounded allocation from any client.
    private const int MaxBody = 1024 * 1024;

    private static string ReadBody(HttpListenerRequest request)
    {
        if (!request.HasEntityBody) return "";
        try
        {
            using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
            var buffer = new char[MaxBody];
            int read = reader.Read(buffer, 0, MaxBody);
            return read <= 0 ? "" : new string(buffer, 0, read);
        }
        catch { return ""; }   // a truncated or aborted upload is not the program's problem
    }

    private static bool IsFormPost(HttpListenerRequest request) =>
        request.ContentType is { } t &&
        t.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    /// `a=1&b=two+words` → the pairs, percent-decoded. Deliberately minimal: repeated keys keep the last
    /// value, which is what a single-valued payload field can represent.
    private static IEnumerable<(string Key, string Value)> ParseForm(string body)
    {
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            yield return (Uri.UnescapeDataString(pair[..eq].Replace('+', ' ')),
                          Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')));
        }
    }

    private static string Str(object? o) => o?.ToString() ?? "";

    private static void Write(HttpListenerContext ctx, int status, string body, string headers = "")
    {
        var bytes = new UTF8Encoding(false).GetBytes(body);
        ctx.Response.StatusCode = status;
        // Charset stated explicitly: a browser that guesses gets the em-dashes and arrows in a Vein page
        // wrong in exactly the way the console did before it was switched to UTF-8.
        ctx.Response.ContentType = LooksLikeHtml(body) ? "text/html; charset=utf-8" : "text/plain; charset=utf-8";
        // The program's own headers (@Response.headers, `Name: Value` per line); its Content-Type wins.
        foreach (string line in headers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string key = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
            if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) ctx.Response.ContentType = value;
            else if (!key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) ctx.Response.Headers[key] = value;
        }
        ctx.Response.ContentLength64 = bytes.Length;
        using var output = ctx.Response.OutputStream;
        output.Write(bytes, 0, bytes.Length);
    }

    private static bool LooksLikeHtml(string body)
    {
        var t = body.TrimStart();
        return t.StartsWith("<!", StringComparison.OrdinalIgnoreCase) || t.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("<", StringComparison.Ordinal) && t.Contains('>');
    }

    private static bool IsLoopback(string host) =>
        host is "localhost" or "127.0.0.1" or "::1";
}
