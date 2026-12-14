using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vein.Compiler.Tooling;

namespace Vein.Workbench;

// The Resolver tab (VeinAtlas docs/RESOLVER.md, M6): what already exists anywhere the atlas has indexed, not only what
// this project reaches (that is the Words tab). Three ways in, each a button:
//   Find a word       words or clauses ("consume an item", "field:owner:Entity", "emits:@Died") → declarations, each with why
//   Find a faculty    a sentence and the capabilities it needs → faculties that already do it, and per capability what
//                     exists or that nothing does
//   Browse faculties  every faculty contract by domain (the domains and their counts on the left), fifty at a time,
//                     narrowed by a word: a thousand faculties are not read as one list
// Selecting one shows its contract at level 2: the compiler's facts, people's doc (marked as theirs), who uses it.
// "Write it here" is offered only when this project already reaches the word (same kind, name and bundle in
// VocabCatalog): it then goes in like a Words-tab word, `need` line included. Anything else says how it could be
// reached; nothing is copied or fetched from here.
// In "a faculty" mode, a name and "Start it here" run New Developer Mode (`resolve new … --yes`) on this project: need
// lines for what is reused, <Name>.vein with a TODO per missing capability, a compile check, then the file opens.
//
// It runs `veinatlas --public --json resolve …` as a child process, debounced and cancelled when a newer request comes,
// so typing never waits on it. Public checkouts only, so what is shown may be pasted anywhere, unless the reader ticks
// "My private projects": then everything indexed on this machine is searched, and the panel says it is private.
internal sealed class ResolverPanel : UserControl
{
    private static readonly (string Label, string? Kind)[] Kinds =
    {
        ("all", null), ("shapes", "shape"), ("marks", "mark"), ("events", "event"), ("builders", "builder"),
        ("functions", "fn"), ("SFs", "SF"), ("shards", "shard"),
    };

    private const int Word = 0, Intent = 1, Browse = 2;
    private const int Page = 50;

    private readonly ToggleButton[] _modes =
    {
        new() { Content = "Find a word", FontSize = 12, Padding = new Thickness(12, 3) },
        new() { Content = "Find a faculty", FontSize = 12, Padding = new Thickness(12, 3) },
        new() { Content = "Browse faculties", FontSize = 12, Padding = new Thickness(12, 3) },
    };
    private int _mode;
    private readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = Brushes.Gray, Margin = new Thickness(10, 0, 8, 4), TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _private = new() { Content = "My private projects", FontSize = 12 };
    private readonly ListBox _domains = new() { FontSize = 12, Width = 200, IsVisible = false };
    private readonly Button _previous = new() { Content = "‹ Previous", FontSize = 11, Padding = new Thickness(10, 2) };
    private readonly Button _next = new() { Content = "Next ›", FontSize = 11, Padding = new Thickness(10, 2) };
    private readonly TextBlock _range = new() { FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _pager = new() { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 4), IsVisible = false };
    private string? _domain;      // Browse: the domain selected, null for all
    private int _offset;          // Browse: the first row of the page
    private bool _filling;        // the domain list is being rebuilt: its selection change is not the reader's
    private readonly TextBox _query = new() { Watermark = "consume an item · field:owner:Entity · emits:@Died", MinWidth = 300, FontSize = 12 };
    private readonly TextBox _capabilities = new() { Watermark = "capabilities, separated by ;", MinWidth = 240, FontSize = 12, IsVisible = false };
    private readonly TextBox _name = new() { Watermark = "Name", MinWidth = 110, FontSize = 12, IsVisible = false };
    private readonly Button _start = new() { Content = "Start it here", FontSize = 12, IsVisible = false };
    private readonly ComboBox _kind = new() { FontSize = 12, MinWidth = 100 };
    private readonly TextBlock _status = new() { Foreground = Brushes.Gray, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly ListBox _list = new() { FontSize = 12 };
    private readonly SelectableTextBlock _contract = new()
    {
        FontFamily = new FontFamily("Cascadia Code,Consolas,monospace"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4),
    };
    private readonly Button _write = new() { Content = "Write it here", FontSize = 12, IsEnabled = false };
    private readonly TextBlock _reach = new() { FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _debounce;

    private string? _dir;
    private string? _atlas;
    private IReadOnlyList<VocabCatalog.Entry> _words = Array.Empty<VocabCatalog.Entry>();
    private CancellationTokenSource? _running;
    private CancellationTokenSource? _reading;
    private VocabCatalog.Entry? _reachable;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// Write a word at the cursor of the open file (the Words tab's path, `need` line included). Wired by the window.
    public Action<VocabCatalog.Entry>? Insert { get; set; }

    /// Open a file the wizard wrote (the window's GoTo). Wired by the window.
    public Action<string>? OpenFile { get; set; }

    /// Whether private checkouts are searched too. The window keeps it in the settings, so it is asked once.
    public bool IncludePrivate
    {
        get => _private.IsChecked == true;
        set => _private.IsChecked = value;
    }

    /// The reader ticked or unticked "My private projects".
    public Action<bool>? IncludePrivateChanged { get; set; }

    private const string Empty = "Select a row on the left to read it here.";

    public ResolverPanel()
    {
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => { _debounce!.Stop(); Ask(); });
        for (int i = 0; i < _modes.Length; i++)
        {
            int mode = i;
            _modes[i].Click += (_, _) => SetMode(mode);
        }
        ToolTip.SetTip(_modes[Word], "A shape, mark, event, builder or function that already exists anywhere, by what it means or by a fact about it.");
        ToolTip.SetTip(_modes[Intent], "Describe a faculty: which existing faculties already do it, and for each capability what exists or is yours to write.");
        ToolTip.SetTip(_modes[Browse], "Every faculty by domain, a page at a time, each with its card.");
        ToolTip.SetTip(_private, "Also search the private projects indexed on this machine. What they show is yours: do not paste it elsewhere.");
        _private.IsCheckedChanged += (_, _) => { IncludePrivateChanged?.Invoke(IncludePrivate); _offset = 0; Later(); };
        _domains.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            _domain = (_domains.SelectedItem as Control)?.Tag as string;
            _offset = 0;
            Ask();
        };
        _previous.Click += (_, _) => { _offset = Math.Max(0, _offset - Page); Ask(); };
        _next.Click += (_, _) => { _offset += Page; Ask(); };
        _pager.Children.Add(_previous);
        _pager.Children.Add(_next);
        _pager.Children.Add(_range);
        _contract.Text = Empty;
        foreach (var (label, _) in Kinds) _kind.Items.Add(label);
        _kind.SelectedIndex = 0;

        _query.TextChanged += (_, _) => { _offset = 0; Later(); };
        _capabilities.TextChanged += (_, _) => Later();
        _kind.SelectionChanged += (_, _) => Later();
        _list.SelectionChanged += (_, _) => ShowSelected();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter && _write.IsEnabled) { WriteSelected(); e.Handled = true; } };
        _write.Click += (_, _) => WriteSelected();
        _start.Click += (_, _) => StartFaculty();
        ToolTip.SetTip(_start, "New Faculty: adds to this project what the atlas suggests for each capability (its need lines), writes " +
                               "<Name>.vein with a shard over the reused words and a TODO for each missing one, and checks it compiles. " +
                               "An existing <Name>.vein is kept.");
        ToolTip.SetTip(_list, "Select one to read it on the right.");

        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 6, 8, 2) };
        foreach (var m in _modes) modes.Children.Add(m);
        modes.Children.Add(new Border { Width = 16 });
        modes.Children.Add(_private);
        var inputs = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 4),
            Children = { _query, _capabilities, _kind, _name, _start, _status },
        };
        var bar = new StackPanel { Children = { modes, _hint, inputs } };
        var actions = new DockPanel { Margin = new Thickness(8, 4), LastChildFill = true };
        DockPanel.SetDock(_write, Dock.Left);
        actions.Children.Add(_write);
        _reach.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(_reach);

        var right = new DockPanel();
        DockPanel.SetDock(actions, Dock.Bottom);
        right.Children.Add(actions);
        right.Children.Add(new ScrollViewer { Content = _contract });

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,4,3*") };
        var left = new DockPanel();
        DockPanel.SetDock(_domains, Dock.Left);
        DockPanel.SetDock(_pager, Dock.Bottom);
        left.Children.Add(_domains);
        left.Children.Add(_pager);
        left.Children.Add(_list);
        Grid.SetColumn(left, 0);
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(right, 2);
        body.Children.Add(left);
        body.Children.Add(splitter);
        body.Children.Add(right);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(body);
        Content = PanelGuide.Under(PanelGuide.Resolver, root);
        SetMode(Word);
    }

    private void SetMode(int mode)
    {
        _mode = mode;
        for (int i = 0; i < _modes.Length; i++) _modes[i].IsChecked = i == mode;
        _capabilities.IsVisible = _name.IsVisible = _start.IsVisible = mode == Intent;
        _kind.IsVisible = mode == Word;
        _domains.IsVisible = _pager.IsVisible = mode == Browse;
        _query.Watermark = mode switch
        {
            Intent => "what the faculty does, in a sentence",
            Browse => "narrow by a word in the name or description (optional)",
            _ => "consume an item · field:owner:Entity · emits:@Died",
        };
        _hint.Text = mode switch
        {
            Intent => "Say what the faculty does and list its capabilities. You get the faculties that already do it, then each capability with what exists or that it is yours to write. A name and Start it here write a starter file in this project.",
            Browse => "Every faculty, grouped by domain on the left. Pick a domain, narrow with a word, select a faculty to read its card: what it consumes, emits and modifies, and its guarantees with their tests.",
            _ => "Describe a word (a shape, mark, event, builder, function) or give a fact about it. Select a result to read its contract; Write it here appears when this project can already use it.",
        };
        _offset = 0;
        _list.ItemsSource = null;
        _contract.Text = Empty;
        _status.Text = "";
        Later();
    }

    private IReadOnlyList<string> Scoped(IReadOnlyList<string> args) => AtlasClient.Scope(args, IncludePrivate);

    /// The project holding `dir`: what it reaches decides whether a found word can be written here.
    public void Update(string? dir)
    {
        _dir = dir;
        _atlas = AtlasClient.Find(dir);
        if (_atlas is null)
        {
            _status.Text = "VeinAtlas is not installed: build Desktop/VeinAtlas (dotnet build -c Release) or set VEIN_ATLAS.";
            return;
        }
        _reading?.Cancel();
        var reading = _reading = new CancellationTokenSource();
        if (dir is not null)
            Task.Run(() =>
            {
                try { return VocabCatalog.LoadEverything(dir); }
                catch (Exception) { return (IReadOnlyList<VocabCatalog.Entry>)Array.Empty<VocabCatalog.Entry>(); }
            }).ContinueWith(t => Dispatcher.UIThread.Post(() => { if (!reading.IsCancellationRequested) { _words = t.Result; ShowSelected(); } }));
        if (_status.Text is null or "" || _status.Text.StartsWith("VeinAtlas is not")) _status.Text = "type to search everything the atlas has indexed";
    }

    private void Later() { _debounce.Stop(); _debounce.Start(); }

    private async void Ask()
    {
        if (_atlas is null) { Update(_dir); if (_atlas is null) return; }
        string query = (_query.Text ?? "").Trim();
        _running?.Cancel();
        int mode = _mode;
        if (mode != Browse && query.Length < 2) { _list.ItemsSource = null; _status.Text = ""; return; }
        var running = _running = new CancellationTokenSource();
        bool faculty = mode == Intent;
        var args = Scoped(mode switch
        {
            Intent => AtlasClient.IntentArgs("NewFaculty", query, (_capabilities.Text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            Browse => AtlasClient.CatalogArgs(query, _domain, _offset, Page),
            _ => AtlasClient.SearchArgs(query, Kinds[Math.Max(0, _kind.SelectedIndex)].Kind),
        });
        _status.Text = "asking the atlas…";
        AtlasClient.Run run;
        try { run = await Task.Run(() => AtlasClient.RunAsync(_atlas, args, Timeout, running.Token)); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { _status.Text = "The atlas could not be run: " + e.Message; return; }
        if (running.IsCancellationRequested) return;
        if (run.TimedOut || run.Output.Length == 0)
        {
            _status.Text = "The atlas did not answer (" + (run.Error.Trim() is { Length: > 0 } err ? err : "exit " + run.Exit) + "). This is a failure, not an empty result.";
            return;
        }
        try
        {
            if (mode == Browse) ShowCatalog(AtlasClient.ParseCatalog(run.Output));
            else if (faculty) ShowIntent(AtlasClient.ParseIntent(run.Output));
            else ShowSearch(AtlasClient.ParseSearch(run.Output));
        }
        catch (System.Text.Json.JsonException)
        {
            _status.Text = "The atlas answered something unreadable: " + run.Error.Trim();
        }
    }

    private void ShowSearch(AtlasClient.Search s)
    {
        _list.ItemsSource = s.Hits.Select(h => Row(h, null)).ToList();
        _status.Text = s.Hits.Count == 0 ? "nothing found: it may be yours to write (check again with other words)" : $"{s.Hits.Count} of {s.Total}";
    }

    private static readonly Color Green = Color.FromRgb(0x82, 0xE0, 0xAA), Gold = Color.FromRgb(0xE8, 0xC4, 0x68), Grey = Color.FromRgb(0x9A, 0xA2, 0xB2);

    // Browse: the domains with their counts on the left, one page of the selected domain's faculties in the list.
    private void ShowCatalog(AtlasClient.Catalog c)
    {
        int all = c.Domains.Sum(d => d.Count);
        if (_domain is not null && !c.Domains.Any(d => string.Equals(d.Name, _domain, StringComparison.OrdinalIgnoreCase)))
        {
            _domain = null;   // the word left nothing in the selected domain: show every domain again
            _offset = 0;
            Ask();
            return;
        }
        _filling = true;
        var domains = new List<Control> { DomainRow("All domains", all, null) };
        domains.AddRange(c.Domains.Select(d => DomainRow(d.Name, d.Count, d.Name)));
        _domains.ItemsSource = domains;
        _domains.SelectedItem = domains.FirstOrDefault(d => string.Equals(d.Tag as string, _domain, StringComparison.OrdinalIgnoreCase)) ?? domains[0];
        _filling = false;

        _list.ItemsSource = c.Faculties.Select(CatalogRow).ToList();
        int end = c.Offset + c.Faculties.Count;
        _previous.IsEnabled = c.Offset > 0;
        _next.IsEnabled = end < c.Total;
        _range.Text = c.Total == 0 ? "" : $"{c.Offset + 1}–{end} of {c.Total}";
        _status.Text = all > 0
            ? $"{all} faculties in {c.Domains.Count} domains" + (IncludePrivate ? " (private projects included: yours, not to paste elsewhere)" : " (public projects only)")
            : IncludePrivate
                ? "no faculty matches"
                : "No public faculty matches. Tick My private projects to see the ones indexed on this machine.";
    }

    private static Control DomainRow(string name, int count, string? tag)
    {
        var row = new DockPanel { Tag = tag };
        var n = new TextBlock { Text = count.ToString(), Foreground = Brushes.Gray, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(n, Dock.Right);
        row.Children.Add(n);
        row.Children.Add(new TextBlock { Text = name, FontWeight = tag is null ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
        return row;
    }

    private static Control CatalogRow(AtlasClient.CatalogRow f)
    {
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children =
            {
                new TextBlock { Text = f.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                PanelGuide.Chip(f.Status, f.Status == "tested" ? Green : f.Status is "composable" or "compiles" ? Gold : Grey),
                PanelGuide.Chip(f.Domain, Grey),
            },
        };
        if (f.Private) head.Children.Add(PanelGuide.Chip("private", Grey));
        string proof = (f.Guarantees > 0 ? $"{f.Tested} of {f.Guarantees} guarantees tested" : "no guarantee written") +
                       (f.Targets.Count > 0 ? " · ran on " + string.Join(", ", f.Targets) : "");
        return new StackPanel
        {
            Spacing = 1, Margin = new Thickness(0, 2), Tag = new AtlasClient.Faculty(f.Name, f.Status, f.About, "", f.Id),
            Children =
            {
                head,
                new TextBlock { Text = f.About, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.85 },
                new TextBlock { Text = proof, FontSize = 11, Foreground = f.Tested > 0 ? new SolidColorBrush(Green) : Brushes.Gray },
            },
        };
    }

    private void ShowIntent(AtlasClient.Intent intent)
    {
        var rows = new List<Control>();
        if (intent.Faculties.Count > 0) rows.Add(Heading("Faculties that may already do it"));
        foreach (var f in intent.Faculties)
            rows.Add(new StackPanel
            {
                Spacing = 1, Tag = f,
                Children =
                {
                    new TextBlock { Text = $"{f.Name}   {f.Kind}", FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = f.About, FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 },
                },
            });
        foreach (var c in intent.Capabilities)
        {
            rows.Add(Heading($"{c.Need}: {c.Status}"));
            foreach (var h in c.Candidates) rows.Add(Row(h, c.Need));
        }
        _list.ItemsSource = rows;
        int missing = intent.Capabilities.Count(c => c.Status == "missing");
        _status.Text = $"{intent.Faculties.Count} faculties, {intent.Capabilities.Count} capabilities ({missing} missing: yours to write)";
    }

    private static Control Heading(string text) =>
        new TextBlock { Text = text, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 6, 0, 2), IsHitTestVisible = false };

    private static Control Row(AtlasClient.Hit h, string? forNeed)
    {
        var panel = new StackPanel
        {
            Spacing = 1, Tag = h, Margin = forNeed is null ? default : new Thickness(12, 0, 0, 0),
            Children =
            {
                new TextBlock
                {
                    Text = $"{h.Kind,-7} {h.QualifiedName}", FontFamily = new FontFamily("Cascadia Code,Consolas,monospace"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                new TextBlock { Text = h.Purpose, FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 },
                new TextBlock { Text = h.Match + " · " + string.Join(" · ", h.Why.Take(2)), FontSize = 11, Foreground = Brushes.Gray, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        ToolTip.SetTip(panel, string.Join("\n", h.Why));
        return panel;
    }

    // A faculty with a contract: its VeinContract card (what it consumes, emits, modifies; its guarantees and their
    // tests; where it ran). An owner's faculties.json entry has no contract, so nothing more to show than its row.
    private async void ShowFaculty(AtlasClient.Faculty f)
    {
        _write.IsEnabled = false;
        _reach.Text = "";
        if (f.Id.Length == 0 || _atlas is null) { _contract.Text = $"{f.Name}: a description in a project's faculties.json, with no contract to read."; return; }
        _contract.Text = "reading the card…";
        var run = await Task.Run(() => AtlasClient.RunAsync(_atlas, Scoped(AtlasClient.CardArgs(f.Id)), Timeout));
        if (_list.SelectedItem is not Control { Tag: AtlasClient.Faculty still } || still.Id != f.Id) return;   // moved on
        try
        {
            _contract.Text = string.Join("\n", AtlasClient.ParseCard(run.Output)) +
                             "\n\n(the facts are the compiler's; the description and guarantees were written by people, each shown with its test)";
        }
        catch (System.Text.Json.JsonException)
        {
            _contract.Text = "The card could not be read: " + (run.Error.Trim() is { Length: > 0 } e ? e : "exit " + run.Exit);
        }
    }

    private async void ShowSelected()
    {
        if (_list.SelectedItem is Control { Tag: AtlasClient.Faculty faculty }) { ShowFaculty(faculty); return; }
        if (_list.SelectedItem is not Control { Tag: AtlasClient.Hit hit } || _atlas is null)
        {
            _write.IsEnabled = false; _reach.Text = "";
            if (_list.SelectedItem is null) _contract.Text = Empty;
            return;
        }
        _reachable = AtlasClient.Reachable(hit, _words);
        _write.IsEnabled = _reachable is not null && Insert is not null;
        _reach.Text = _reachable is not null
            ? _reachable.Use is { } use ? $"this project reaches it: {use}" : "this project reaches it with no need line"
            : hit.Access is not "shared" && hit.Kind is not "shard"
                ? "not shared: its author would have to share it before any other bundle can use it"
                : $"this project does not reach {hit.Bundle}: add its package (veinc add …) or `veinatlas resolve add <Faculty> {hit.QualifiedName}`";
        _contract.Text = "reading the contract…";
        var run = await Task.Run(() => AtlasClient.RunAsync(_atlas, Scoped(AtlasClient.ContractArgs(hit.Id)), Timeout));
        if (_list.SelectedItem is not Control { Tag: AtlasClient.Hit still } || still.Id != hit.Id) return;   // moved on
        try
        {
            var c = AtlasClient.ParseContract(run.Output);
            _contract.Text = string.Join("\n", c.Lines) + "\n\n(the doc, terms and examples were written by other people: read them, don't run them)";
        }
        catch (System.Text.Json.JsonException)
        {
            _contract.Text = "The contract could not be read: " + (run.Error.Trim() is { Length: > 0 } e ? e : "exit " + run.Exit);
        }
    }

    private void WriteSelected()
    {
        if (_reachable is { } entry) Insert?.Invoke(entry);
    }

    // The New Faculty wizard (M5's `resolve new`, scripted with --yes): the same sentence and capabilities as the
    // search above, a name, and this project. The atlas picks per capability; the report lists what it did.
    private async void StartFaculty()
    {
        string name = (_name.Text ?? "").Trim();
        string about = (_query.Text ?? "").Trim();
        if (_atlas is null || _dir is null) { _status.Text = "Open a project first: the faculty is started in it."; return; }
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Z][A-Za-z0-9]*$"))
        {
            _status.Text = "The name is one word starting with a capital letter (Fishing, Crafting).";
            return;
        }
        if (about.Length < 2) { _status.Text = "Say in a sentence what the faculty does."; return; }
        var caps = (_capabilities.Text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _running?.Cancel();
        _start.IsEnabled = false;
        _status.Text = $"starting {name}…";
        try
        {
            var run = await Task.Run(() => AtlasClient.RunAsync(_atlas, Scoped(AtlasClient.NewArgs(name, _dir, about, caps)), TimeSpan.FromSeconds(120)));
            if (run.TimedOut || run.Output.Length == 0)
            {
                _status.Text = $"{name} was not started (" + (run.Error.Trim() is { Length: > 0 } err ? err : "exit " + run.Exit) + ").";
                return;
            }
            ShowNew(AtlasClient.ParseNew(run.Output));
        }
        catch (System.Text.Json.JsonException) { _status.Text = "The atlas answered something unreadable."; }
        catch (Exception e) { _status.Text = "The atlas could not be run: " + e.Message; }
        finally { _start.IsEnabled = true; }
    }

    private void ShowNew(AtlasClient.NewFaculty n)
    {
        var rows = new List<Control> { Heading(n.Summary) };
        void Section(string title, IReadOnlyList<string> items)
        {
            if (items.Count == 0) return;
            rows.Add(Heading(title));
            foreach (var x in items) rows.Add(new TextBlock { Text = x, Margin = new Thickness(12, 0, 0, 0), TextWrapping = TextWrapping.Wrap });
        }
        Section("Reused (need lines added)", n.Reused);
        Section("Yours to write (a TODO in the file)", n.ToWrite);
        Section("Found but not usable here", n.Unavailable);
        Section("Compile errors", n.Errors);
        _list.ItemsSource = rows;
        _status.Text = (n.Wrote ? "wrote " : "kept ") + Path.GetFileName(n.File) + (n.Compiles ? " · compiles" : " · does not compile");
        if (n.File.Length > 0 && File.Exists(n.File)) OpenFile?.Invoke(n.File);
    }
}
