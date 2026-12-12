using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vein.Compiler.Tooling;

namespace Vein.Workbench;

// The Resolver tab (VeinAtlas docs/RESOLVER.md, M6): what already exists anywhere the atlas has indexed, not only what
// this project reaches (that is the Words tab). Two ways in:
//   by meaning   words or clauses ("consume an item", "field:owner:Entity", "emits:@Died") → declarations, each with why
//   a faculty    a sentence and the capabilities it needs → faculties that already do it, and per capability what
//                exists or that nothing does
// Selecting one shows its contract at level 2: the compiler's facts, people's doc (marked as theirs), who uses it.
// "Write it here" is offered only when this project already reaches the word (same kind, name and bundle in
// VocabCatalog): it then goes in like a Words-tab word, `need` line included. Anything else says how it could be
// reached; nothing is copied or fetched from here.
// In "a faculty" mode, a name and "Start it here" run New Developer Mode (`resolve new … --yes`) on this project: need
// lines for what is reused, <Name>.vein with a TODO per missing capability, a compile check, then the file opens.
//
// It runs `veinatlas --public --json resolve …` as a child process, debounced and cancelled when a newer request comes,
// so typing never waits on it. Public checkouts only: what is shown here may be pasted anywhere.
internal sealed class ResolverPanel : UserControl
{
    private static readonly (string Label, string? Kind)[] Kinds =
    {
        ("all", null), ("shapes", "shape"), ("marks", "mark"), ("events", "event"), ("builders", "builder"),
        ("functions", "fn"), ("SFs", "SF"), ("shards", "shard"),
    };

    private readonly ComboBox _mode = new() { FontSize = 12, MinWidth = 120 };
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

    public ResolverPanel()
    {
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => { _debounce!.Stop(); Ask(); });
        _mode.Items.Add("by meaning");
        _mode.Items.Add("a faculty");
        _mode.SelectedIndex = 0;
        foreach (var (label, _) in Kinds) _kind.Items.Add(label);
        _kind.SelectedIndex = 0;

        _query.TextChanged += (_, _) => Later();
        _capabilities.TextChanged += (_, _) => Later();
        _kind.SelectionChanged += (_, _) => Later();
        _mode.SelectionChanged += (_, _) =>
        {
            bool faculty = _mode.SelectedIndex == 1;
            _capabilities.IsVisible = faculty;
            _name.IsVisible = faculty;
            _start.IsVisible = faculty;
            _kind.IsVisible = !faculty;
            _query.Watermark = faculty ? "what the faculty does, in a sentence" : "consume an item · field:owner:Entity · emits:@Died";
            Later();
        };
        _list.SelectionChanged += (_, _) => ShowSelected();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter && _write.IsEnabled) { WriteSelected(); e.Handled = true; } };
        _write.Click += (_, _) => WriteSelected();
        _start.Click += (_, _) => StartFaculty();
        ToolTip.SetTip(_start, "New Faculty: adds to this project what the atlas suggests for each capability (its need lines), writes " +
                               "<Name>.vein with a shard over the reused words and a TODO for each missing one, and checks it compiles. " +
                               "An existing <Name>.vein is kept.");
        ToolTip.SetTip(_list, "Select one to read its contract. Only public checkouts are searched.");

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 5),
            Children = { _mode, _query, _capabilities, _kind, _name, _start, _status },
        };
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
        Grid.SetColumn(_list, 0);
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(right, 2);
        body.Children.Add(_list);
        body.Children.Add(splitter);
        body.Children.Add(right);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(body);
        Content = root;
    }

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
        if (query.Length < 2) { _list.ItemsSource = null; _status.Text = ""; return; }
        var running = _running = new CancellationTokenSource();
        bool faculty = _mode.SelectedIndex == 1;
        var args = faculty
            ? AtlasClient.IntentArgs("NewFaculty", query, (_capabilities.Text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : AtlasClient.SearchArgs(query, Kinds[Math.Max(0, _kind.SelectedIndex)].Kind);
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
            if (faculty) ShowIntent(AtlasClient.ParseIntent(run.Output));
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
        var run = await Task.Run(() => AtlasClient.RunAsync(_atlas, AtlasClient.CardArgs(f.Id), Timeout));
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
            _write.IsEnabled = false; _reach.Text = ""; return;
        }
        _reachable = AtlasClient.Reachable(hit, _words);
        _write.IsEnabled = _reachable is not null && Insert is not null;
        _reach.Text = _reachable is not null
            ? _reachable.Use is { } use ? $"this project reaches it: {use}" : "this project reaches it with no need line"
            : hit.Access is not "shared" && hit.Kind is not "shard"
                ? "not shared: its author would have to share it before any other bundle can use it"
                : $"this project does not reach {hit.Bundle}: add its package (veinc add …) or `veinatlas resolve add <Faculty> {hit.QualifiedName}`";
        _contract.Text = "reading the contract…";
        var run = await Task.Run(() => AtlasClient.RunAsync(_atlas, AtlasClient.ContractArgs(hit.Id), Timeout));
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
            var run = await Task.Run(() => AtlasClient.RunAsync(_atlas, AtlasClient.NewArgs(name, _dir, about, caps), TimeSpan.FromSeconds(120)));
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
