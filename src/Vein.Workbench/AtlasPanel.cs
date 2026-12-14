using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vein.Workbench;

/// The Atlas tab: discover before creating. A description in — for each thing it asks for, what already exists in
/// the owner's projects and in ShardStore, with why and how to reuse it; a search over every declaration; and the
/// open file checked against all of it (VA notes: the same text, the same structure, an event someone already emits,
/// a new capability nobody has yet).
///
/// AN EXTERNAL TOOL, ON PURPOSE, like the DNA tab. VeinAtlas lives in its own repository and reads VeinScript through
/// the packaged compiler; the panel runs `veinatlas … --json` and draws the JSON. Found through `VEIN_ATLAS`, else the
/// VeinAtlas repository beside this one (its Release or Debug build). READ-ONLY: the panel queries; indexing,
/// roots and visibility stay with the owner (`veinatlas index`, or the VeinAtlas app).
internal sealed class AtlasPanel : UserControl
{
    private static readonly IBrush Muted = new SolidColorBrush(Color.FromRgb(0x9A, 0xA2, 0xB2));
    private static readonly IBrush Faint = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
    private static readonly IBrush Green = new SolidColorBrush(Color.FromRgb(0x82, 0xE0, 0xAA));
    private static readonly IBrush Gold = new SolidColorBrush(Color.FromRgb(0xE8, 0xC4, 0x68));
    private static readonly IBrush Purple = new SolidColorBrush(Color.FromRgb(0xB4, 0x8C, 0xF0));
    private static readonly IBrush Warn = new SolidColorBrush(Color.FromRgb(0xF4, 0x70, 0x67));
    private static readonly IBrush Card = new SolidColorBrush(Color.FromArgb(0x22, 0x80, 0x80, 0xA0));
    private static readonly FontFamily Mono = new("Cascadia Code,Consolas,monospace");

    private readonly ComboBox _mode = new() { FontSize = 12, MinWidth = 100 };
    private readonly TextBox _query = new() { FontSize = 12, MinWidth = 360, Watermark = "Describe what you want to build — e.g. an inventory with sorting, trading and persistence" };
    private readonly Button _run = new() { Content = "Run", Padding = new Thickness(10, 2), FontSize = 12 };
    private readonly Button _check = new() { Content = "Check this file", Padding = new Thickness(10, 2), FontSize = 12 };
    private readonly Button _app = new() { Content = "Open VeinAtlas ↗", Padding = new Thickness(10, 2), FontSize = 12 };
    private readonly TextBlock _status = new() { Foreground = Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _results = new() { Spacing = 6, Margin = new Thickness(8, 4) };
    private readonly StackPanel _detail = new() { Spacing = 8, Margin = new Thickness(10, 6) };

    private string? _file;
    private string? _selected;   // the atlas: id shown on the right, handed to the app
    private int _request;
    private bool _introduced;

    /// Opens a file at a line in the editor. Set by the window.
    public Func<string, int, Task>? Open { get; set; }

    public AtlasPanel()
    {
        _mode.ItemsSource = new[] { "Discover", "Search" };
        _mode.SelectedIndex = 0;
        _mode.SelectionChanged += (_, _) => _query.Watermark = _mode.SelectedIndex == 0
            ? "Describe what you want to build — e.g. an inventory with sorting, trading and persistence"
            : "Words in a name, a doc or a contract — e.g. produced goods";
        _query.KeyDown += (_, e) => { if (e.Key == Key.Enter) RunQuery(); };
        _run.Click += (_, _) => RunQuery();
        _check.Click += (_, _) => CheckFile();
        _app.Click += (_, _) => OpenApp();
        ToolTip.SetTip(_app, "The full VeinAtlas app: Explore by project and kind, DNA and duplicates, the graph, history. Opens on what is shown here.");
        ToolTip.SetTip(_check, "Compare the open file with everything indexed: the same text, the same structure, an event someone already emits, or something new nobody has.");

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 5),
            Children = { new TextBlock { Text = "Atlas", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, _mode, _query, _run, _check, _app, _status },
        };
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,*") };
        var left = new ScrollViewer { Content = _results, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible };
        var split = new GridSplitter { Background = Brushes.Transparent };
        var right = new ScrollViewer { Content = _detail, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Visible, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Grid.SetColumn(left, 0); Grid.SetColumn(split, 1); Grid.SetColumn(right, 2);
        columns.Children.Add(left); columns.Children.Add(split); columns.Children.Add(right);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Avalonia.Controls.Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(columns);
        Content = PanelGuide.Under(PanelGuide.Atlas, root);
        _status.Text = "Describe what you want to build, or check the open file.";
    }

    /// Called when the tab is selected: remembers the file for "Check this file", and says what the atlas holds.
    public void Update(string? file)
    {
        _file = file is not null && (file.EndsWith(".vein", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".vss", StringComparison.OrdinalIgnoreCase)) ? file : null;
        _check.IsEnabled = _file is not null;
        if (!_introduced) { _introduced = true; Introduce(); }
    }

    private static string? Tool() => Vein.Cloud.VeinTools.AtlasTool(AppContext.BaseDirectory);

    private const string Missing = "veinatlas not found — build C:\\…\\VeinAtlas (dotnet build) next to this repository, or set VEIN_ATLAS to veinatlas.exe.";

    /// Runs `veinatlas <args> --json` off the UI thread; the latest request wins.
    private async Task<JsonElement?> Ask(params string[] args)
    {
        int request = ++_request;
        if (Tool() is not { } tool) { _status.Text = Missing; return null; }
        var (json, error) = await Task.Run(() => Vein.Cloud.VeinTools.Atlas(tool, args));
        if (request != _request) return null;
        if (json is null) { _status.Text = "veinatlas: " + error; return null; }
        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e)) { _status.Text = "veinatlas: " + e.GetString(); return null; }
            return root;
        }
        catch (JsonException ex) { _status.Text = "veinatlas answered something that is not JSON: " + ex.Message; return null; }
    }

    private async void Introduce()
    {
        if (await Ask("stats") is not { } stats) return;
        int decls = stats.GetProperty("declarations").GetInt32(), repos = stats.GetProperty("repos").GetInt32();
        string? newest = null;
        if (Tool() is { } tool && await Task.Run(() => Vein.Cloud.VeinTools.Atlas(tool, new[] { "checkouts" })) is ({ } json, _))
            try
            {
                newest = JsonDocument.Parse(json).RootElement.EnumerateArray()
                    .Select(c => c.TryGetProperty("indexedAt", out var t) ? t.GetString() : null).Where(t => t is not null).Max();
            }
            catch (JsonException) { }
        string age = DateTime.TryParse(newest, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var at)
            ? " · indexed " + Ago(DateTime.UtcNow - at) : "";
        _status.Text = $"{decls:N0} declarations in {repos} repositories (your projects and ShardStore){age} — `veinatlas index` refreshes";
    }

    private static string Ago(TimeSpan t) =>
        t.TotalMinutes < 2 ? "just now" : t.TotalHours < 2 ? $"{(int)t.TotalMinutes} min ago" : t.TotalDays < 2 ? $"{(int)t.TotalHours} h ago" : $"{(int)t.TotalDays} days ago";

    private async void RunQuery()
    {
        string text = (_query.Text ?? "").Trim();
        if (text.Length == 0) return;
        bool discover = _mode.SelectedIndex == 0;
        _status.Text = discover ? "looking across every project…" : "searching…";
        // Search answers in capabilities: each piece of code once, at its home, with how many copies exist.
        var args = discover ? new[] { "discover", text } : new[] { "search" }.Concat(text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Concat(new[] { "--capabilities", "--limit", "50" }).ToArray();
        if (await Ask(args) is not { } root) return;
        if (discover) RenderDiscover(root); else RenderSearch(root);
    }

    private async void CheckFile()
    {
        if (_file is null) { _status.Text = "Open a .vein file to check it."; return; }
        _status.Text = "checking " + Path.GetFileName(_file) + "…";
        if (await Ask("check", _file) is { } root) ShowCheck(root);
    }

    /// Opens the VeinAtlas app on what this tab shows: the declaration on the right (Explore), else the description
    /// typed in Discover, else its start page. Returns what to tell the user.
    public string OpenApp()
    {
        if (Vein.Cloud.VeinTools.AtlasApp(AppContext.BaseDirectory) is not { } app)
            return _status.Text = "VeinAtlas app not found — build C:\\…\\VeinAtlas (dotnet build VeinAtlas.sln), or set VEIN_ATLAS_APP to VeinAtlas.exe.";
        string text = (_query.Text ?? "").Trim();
        string[] args = _selected is not null ? new[] { "--capability", _selected }
            : text.Length > 0 && _mode.SelectedIndex == 0 ? new[] { "--discover", text }
            : Array.Empty<string>();
        string? error = Vein.Cloud.VeinTools.OpenAtlasApp(app, args);
        string on = args.Length == 0 ? "" : args[0] == "--capability" ? " on " + _selected : " on \"" + text + "\"";
        return _status.Text = error is null ? "VeinAtlas opened" + on : "VeinAtlas did not open: " + error;
    }

    // ---- drawing --------------------------------------------------------------------------------------

    private static string Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static IEnumerable<JsonElement> Arr(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static IBrush StatusColor(string status) => status switch { "reusable" => Green, "in-development" or "not-shared" => Gold, _ => Purple };
    private static string StatusLabel(string status) => status switch
    {
        "reusable" => "Reusable", "in-development" => "In development", "not-shared" => "Exists, not shared", _ => "Missing",
    };

    private static Border Badge(string text, IBrush color) => new()
    {
        Background = color, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 1), VerticalAlignment = VerticalAlignment.Top,
        Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.Black },
    };

    private static TextBlock Line(string text, IBrush? brush = null, double size = 12, bool mono = false, bool bold = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal };
        if (brush is not null) t.Foreground = brush;
        if (mono) t.FontFamily = Mono;
        return t;
    }

    private static Border Boxed(Control child) => new() { Background = Card, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8), Child = child };

    private static int Int(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    /// One declaration (or capability, at its home) as a clickable row: kind, path, where it lives — and, for a
    /// capability, how many copies exist.
    private Control DeclRow(JsonElement d, string? prefix = null)
    {
        var stack = new StackPanel { Spacing = 1 };
        stack.Children.Add(Line($"{prefix}{Str(d, "kind"),-7} *{Str(d, "path")}", null, 12, mono: true));
        int copies = Int(d, "copies");
        string where = (copies > 0 ? "home " : "") + $"{Str(d, "repo")} · {Str(d, "file")}:{Int(d, "startLine")}" +
                       (copies > 0 ? $"  ·  ×{copies} cop{(copies == 1 ? "y" : "ies")} in {Int(d, "repos")} project(s)" : "") +
                       (Int(d, "alternatives") is > 0 and var alts ? $"  ·  {alts} alternative(s)" : "");
        stack.Children.Add(Line(where + (Str(d, "doc") is { Length: > 0 } doc ? "  —  " + doc : ""), Muted, 11));
        var row = new Button { Content = stack, Background = Brushes.Transparent, Padding = new Thickness(4, 2), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        string id = Str(d, "id");
        row.Click += (_, _) => Select(id);
        return row;
    }

    private void RenderDiscover(JsonElement r)
    {
        _results.Children.Clear();
        var needs = Arr(r, "needs").ToList();
        _status.Text = $"{needs.Count} part(s) found in the description";
        foreach (var need in needs)
        {
            string status = Str(need, "status");
            bool builtin = need.TryGetProperty("builtin", out var b) && b.ValueKind == JsonValueKind.True;
            var stack = new StackPanel { Spacing = 3 };
            var head = new DockPanel();
            var badge = Badge(StatusLabel(status), StatusColor(status));
            DockPanel.SetDock(badge, Avalonia.Controls.Dock.Right);
            head.Children.Add(badge);
            string text = Str(need, "text");
            head.Children.Add(Line(text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text, null, 14, bold: true));
            stack.Children.Add(head);
            if (Str(need, "language") is { Length: > 0 } lang) stack.Children.Add(Line(lang, Green, 12));

            var candidates = Arr(need, "candidates").ToList();
            JsonElement? best = status == "missing" || builtin ? null
                : candidates.Cast<JsonElement?>().FirstOrDefault(c => Str(c!.Value, "category") is "reusable" or "configurable") ?? candidates.Cast<JsonElement?>().FirstOrDefault();
            if (best is { } c)
            {
                stack.Children.Add(DeclRow(c.GetProperty("decl")));
                if (Int(c, "copies") is > 0 and var copies)
                    stack.Children.Add(Line($"one capability, {copies + 1} declarations — home {Str(c, "home")}", Faint, 11));
                stack.Children.Add(Line(Str(c, "howTo"), null, 11.5, mono: true));
                stack.Children.Add(Line("why: " + Str(c, "why"), Faint, 11));
            }
            else if (!builtin) stack.Children.Add(Line("Nothing indexed does this well enough — a new implementation.", Muted));

            if (status != "missing")
                foreach (var other in candidates.Where(x => best is null || Str(x.GetProperty("decl"), "id") != Str(best.Value.GetProperty("decl"), "id")).Take(3))
                    stack.Children.Add(DeclRow(other.GetProperty("decl"), "also  "));
            foreach (var ev in Arr(need, "events").Take(2))
            {
                var emitters = Arr(ev, "emitters").ToList();
                string by = string.Join(", ", emitters.GroupBy(x => Str(x, "repo")).Select(g => $"{g.Key} ({g.Count()})"));
                stack.Children.Add(Line($"@{Str(ev, "event")}: emitted by {emitters.Count}{(by.Length > 0 ? " — " + by : "")}; heard by {Arr(ev, "hearers").Count()}", Gold, 11.5));
            }
            _results.Children.Add(Boxed(stack));
        }
        int reuse = r.GetProperty("reuse").GetInt32(), collab = r.GetProperty("collaborate").GetInt32(), create = r.GetProperty("create").GetInt32();
        var summary = new StackPanel { Spacing = 4 };
        summary.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 14,
            Children = { Line($"Reuse {reuse}", Green, 13, bold: true), Line($"Collaborate {collab}", Gold, 13, bold: true), Line($"Create {create}", Purple, 13, bold: true) },
        });
        summary.Children.Add(Line(Str(r, "summary"), null, 12.5));
        _results.Children.Add(Boxed(summary));
    }

    private void RenderSearch(JsonElement page)
    {
        _results.Children.Clear();
        var items = Arr(page, "items").ToList();
        int total = page.TryGetProperty("total", out var t) ? t.GetInt32() : items.Count;
        _status.Text = total == 0 ? "nothing indexed matches" : $"{items.Count} of {total:N0} capabilities — each piece of code once, at its home";
        foreach (var d in items) _results.Children.Add(DeclRow(d));
    }

    /// A `check --json` answer — from the button, or handed over by the window's notice bar.
    public void ShowCheck(JsonElement r)
    {
        _results.Children.Clear();
        string file = Str(r, "file");
        if (r.TryGetProperty("broken", out var broken) && broken.ValueKind == JsonValueKind.True)
        {
            _status.Text = Path.GetFileName(file) + " does not compile — fix it first; notes compare declarations that compile";
            foreach (var e in Arr(r, "errors").Take(5)) _results.Children.Add(Line(e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString(), Warn, 12));
            return;
        }
        var notes = Arr(r, "notes").ToList();
        _status.Text = notes.Count == 0 ? $"{Path.GetFileName(file)}: nothing to note" : $"{Path.GetFileName(file)}: {notes.Count} note(s)";
        foreach (var n in notes)
        {
            string code = Str(n, "code");
            int line = n.TryGetProperty("line", out var l) ? l.GetInt32() : 1;
            IBrush color = code switch { "VA020" => Purple, "VA001" or "VA002" or "VA003" => Gold, _ => Muted };
            var stack = new StackPanel { Spacing = 3 };
            var head = new DockPanel();
            var badge = Badge(code switch { "VA020" => "New", "VA001" => "Same text", "VA002" => "Same shape", "VA003" => "Exists", "VA004" => "Compatible", "VA010" => "No doc", _ => code }, color);
            DockPanel.SetDock(badge, Avalonia.Controls.Dock.Right);
            head.Children.Add(badge);
            var where = new Button
            {
                Content = Line($"{code}  line {line}  {Str(n, "declaration")}", null, 12, mono: true),
                Background = Brushes.Transparent, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            string noteFile = Str(n, "file") is { Length: > 0 } nf ? nf : file;
            where.Click += (_, _) => { if (Open is { } open) _ = open(noteFile, line); };
            head.Children.Add(where);
            stack.Children.Add(head);
            stack.Children.Add(Line(Str(n, "message"), Muted, 12));
            foreach (var d in Arr(n, "related").Take(4)) stack.Children.Add(DeclRow(d));
            _results.Children.Add(Boxed(stack));
        }
    }

    private async void Select(string id)
    {
        if (id.Length == 0) return;
        _selected = id;
        _status.Text = "reading " + id + "…";
        if (await Ask("show", id, "--source") is not { } r) return;
        _status.Text = "";
        RenderShow(r);
    }

    private void RenderShow(JsonElement r)
    {
        _detail.Children.Clear();
        var detail = r.GetProperty("detail");
        var d = detail.GetProperty("decl");
        int start = d.GetProperty("startLine").GetInt32(), end = d.GetProperty("endLine").GetInt32();
        _detail.Children.Add(Line("*" + Str(d, "path"), null, 16, bold: true));
        var where = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        where.Children.Add(Line($"{Str(d, "kind")} · {Str(d, "repo")} · {Str(d, "file")}:{start}-{end} · {Str(d, "visibility")}", Muted, 12));
        string full = Str(d, "fullPath");
        if (full.Length > 0 && File.Exists(full))
        {
            var open = new Button { Content = "Open", Padding = new Thickness(10, 1), FontSize = 11 };
            open.Click += (_, _) => { if (Open is { } o) _ = o(full, start); };
            where.Children.Add(open);
        }
        _detail.Children.Add(where);
        if (Str(d, "doc") is { Length: > 0 } doc) _detail.Children.Add(Line(doc, null, 12.5));

        if (detail.TryGetProperty("contract", out var contract) && contract.ValueKind == JsonValueKind.Object)
        {
            var lines = contract.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0)
                .Select(p => $"{p.Name,-9} {string.Join("  ", p.Value.EnumerateArray().Select(x => x.ToString()))}").ToList();
            if (lines.Count > 0) { _detail.Children.Add(Line("Contract", Muted, 12, bold: true)); _detail.Children.Add(Line(string.Join("\n", lines), null, 11.5, mono: true)); }
        }
        var settings = Arr(detail, "settings").ToList();
        if (settings.Count > 0)
        {
            _detail.Children.Add(Line("Settings (tune)", Muted, 12, bold: true));
            foreach (var s in settings)
                _detail.Children.Add(Line($"{Str(s, "name")}: {Str(s, "type")} = {Str(s, "default")}" + (Str(s, "doc") is { Length: > 0 } sd ? "  — " + sd : ""), null, 11.5, mono: true));
        }
        foreach (var (title, key, arrow) in new[] { ("Uses", "dependencies", "→"), ("Used by", "dependents", "←") })
        {
            var edges = Arr(detail, key).ToList();
            if (edges.Count == 0) continue;
            _detail.Children.Add(Line($"{title} ({edges.Count})", Muted, 12, bold: true));
            foreach (var e in edges.Take(40))
            {
                if (e.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object)
                    _detail.Children.Add(DeclRow(target, $"{Str(e, "relation")} {arrow} "));
                else
                    _detail.Children.Add(Line($"{Str(e, "relation")} {arrow} {Str(e, "written")}   (unresolved: ambiguous, or outside the indexed projects)", Faint, 11.5, mono: true));
            }
            if (edges.Count > 40) _detail.Children.Add(Line($"… and {edges.Count - 40} more", Faint, 11));
        }
        if (r.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
        {
            _detail.Children.Add(Line("Source", Muted, 12, bold: true));
            if (source.TryGetProperty("current", out var cur) && cur.ValueKind == JsonValueKind.False)
                _detail.Children.Add(Line("The file changed since it was indexed: " + Str(source, "why"), Warn, 11.5));
            _detail.Children.Add(new SelectableTextBlock { Text = Str(source, "text"), FontFamily = Mono, FontSize = 12, TextWrapping = TextWrapping.NoWrap });
        }
    }
}
