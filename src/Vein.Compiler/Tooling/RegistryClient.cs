using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Vein.Compiler.Parsing;

namespace Vein.Compiler.Tooling;

/// The VeinScript Registry service (D36; Desktop/VeinRegistry, `registry.vein` on `veinc serve`) as `veinc vocab` and the
/// editors call it. VEIN_REGISTRY names the service (`http://localhost:5090`); VEIN_REGISTRY_KEY is a proposer's key.
/// Unset, nothing here is called: a proposal is a file in the registry's proposals/ folder, as before the service.
public static class RegistryClient
{
    /// An ask the service holds, not yet a word.
    public sealed record Pending(string Name, string Meaning, string Fields, int Support);

    /// What the service said to an ask: kept (or counted as support for the same pending name), or why not.
    public sealed record Answer(bool Ok, bool Supported, int Support, string Message, IReadOnlyList<string> Nearest);

    public static string? Service() =>
        Environment.GetEnvironmentVariable("VEIN_REGISTRY") is { Length: > 0 } url ? url.TrimEnd('/') : null;

    /// The pending asks; null with `error` when the service does not answer.
    public static IReadOnlyList<Pending>? PendingAsks(string service, out string? error)
    {
        error = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var doc = JsonDocument.Parse(http.GetStringAsync(service + "/v1/proposals").GetAwaiter().GetResult());
            return doc.RootElement.GetProperty("pending").EnumerateArray()
                .Select(p => new Pending(p.GetProperty("name").GetString() ?? "", p.GetProperty("meaning").GetString() ?? "",
                                         p.GetProperty("fields").GetString() ?? "", p.GetProperty("support").GetInt32()))
                .ToList();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            error = e.Message;
            return null;
        }
    }

    /// Ask for a word. A name already pending is counted as support for it, never a rival.
    public static Answer Propose(string service, string sigiled, string meaning, IReadOnlyList<string> fields, string why)
    {
        string kind = sigiled[0] switch { '$' => "shape", '#' => "mark", _ => "event" };
        string body = JsonSerializer.Serialize(new { kind, name = sigiled, meaning, fields = string.Join(", ", fields), why });
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var ask = new HttpRequestMessage(HttpMethod.Post, service + "/v1/proposals") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            ask.Headers.Add("X-Vein-Key", Environment.GetEnvironmentVariable("VEIN_REGISTRY_KEY") ?? "");
            using var answer = http.Send(ask);
            string text = answer.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            int status = (int)answer.StatusCode;
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (status == 201)
            {
                var near = root.TryGetProperty("nearest", out var n) ? n.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new List<string>();
                return new Answer(true, false, 1, $"asked for {sigiled} at {service}: pending", near);
            }
            if (status == 200 && root.TryGetProperty("supported", out var s))
            {
                int support = s.GetProperty("support").GetInt32();
                return new Answer(true, true, support, $"{sigiled} was already asked for: you support it now ({support} asks)", Array.Empty<string>());
            }
            return new Answer(false, false, 0, $"{status}: {(root.TryGetProperty("error", out var e) ? e.GetString() : text)}", Array.Empty<string>());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new Answer(false, false, 0, $"the Registry service at {service} did not answer ({e.Message})", Array.Empty<string>());
        }
    }

    /// The ask a declaration on `line` (1-based) makes: its sigiled name, its `shared("…")` meaning, its fields as
    /// written (literal defaults kept, so the registry's word is the one the bundle has). Null when no shape, mark or
    /// event is declared there.
    public static (string Sigiled, string Meaning, List<string> Fields)? AskFor(CompilationUnit ast, int line)
    {
        foreach (var b in ast.Bundles)
            if (Find(b.Members) is { } hit) return hit;
        return null;

        (string, string, List<string>)? Find(IEnumerable<Decl> members)
        {
            foreach (var m in members)
            {
                if (m is PublicatorDecl p && Find(p.Members) is { } inner) return inner;
                if (m.Span.Line != line) continue;
                switch (m)
                {
                    case ShapeDecl s: return ("$" + s.Name, s.Doc ?? "", s.Members.OfType<FieldDecl>().Select(Field).ToList());
                    case MarkDecl k: return ("#" + k.Name, k.Doc ?? "", new List<string>());
                    case EventDecl e: return ("@" + e.Name, e.Doc ?? "", e.Members.OfType<FieldDecl>().Select(Field).ToList());
                }
            }
            return null;
        }
    }

    /// `name: type [folds f] [= literal]`.
    public static string Field(FieldDecl f) =>
        f.Name + ": " + (f.Type?.Name ?? "?") + (f.Fold is { } fold ? " folds " + fold : "") +
        (f.Default is LiteralExpr { Value: var v } ? " = " + v switch
        {
            string text => "\"" + text + "\"",
            bool yes => yes ? "true" : "false",
            IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
            null => "0",
            _ => v.ToString(),
        } : "");
}
