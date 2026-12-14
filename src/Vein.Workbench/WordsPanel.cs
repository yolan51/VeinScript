using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vein.Compiler.Tooling;

namespace Vein.Workbench;

// The Words tab: everything this project can write — the Registry's words, the stdlib's, each package's, its own —
// searched as you type, the way `veinc vocab` searches (`VocabCatalog.Search`: by name, meaning or field, by stem).
//
// It answers the question a dev asks before declaring anything: does this word already exist? Each row shows the word as
// code, where it comes from and what it means. Double-click writes it at the cursor, with its bundle's `need` line when
// the file lacks one; a builder is written as `bring X ?` and expanded at once, so its parameters appear as the `?`
// key would write them. The same list is in the project's `.vein/WORDS.md` (`veinc words`), for a reader with no Workbench.
internal sealed class WordsPanel : UserControl
{
    private static readonly (string Label, string? Kind)[] Kinds =
    {
        ("all", null), ("shapes", "shape"), ("marks", "mark"), ("events", "event"),
        ("builders", "builder"), ("functions", "fn"), ("formats", "format"),
    };

    private readonly TextBox _search = new() { Watermark = "search: health, movement, button, coins…", MinWidth = 260, FontSize = 12 };
    private readonly ComboBox _kind = new() { FontSize = 12, MinWidth = 110 };
    private readonly CheckBox _registryOnly = new() { Content = "Registry only", FontSize = 12 };
    private readonly TextBlock _status = new() { Foreground = Brushes.Gray, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly ListBox _list = new() { FontSize = 12 };
    private readonly DispatcherTimer _debounce;

    private IReadOnlyList<VocabCatalog.Entry> _all = Array.Empty<VocabCatalog.Entry>();
    private string? _dir;
    private int _request;

    /// Write the entry at the cursor of the open file. Wired by the window, which owns the editor.
    public Action<VocabCatalog.Entry>? Insert { get; set; }

    public WordsPanel()
    {
        _debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => { _debounce!.Stop(); Show(); });
        foreach (var (label, _) in Kinds) _kind.Items.Add(label);
        _kind.SelectedIndex = 0;

        _search.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _kind.SelectionChanged += (_, _) => Show();
        _registryOnly.IsCheckedChanged += (_, _) => Show();
        _list.DoubleTapped += (_, _) => InsertSelected();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { InsertSelected(); e.Handled = true; } };
        ToolTip.SetTip(_list, "Double-click (or Enter) writes it at the cursor, with the `need` line its bundle takes.");

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 5),
            Children = { _search, _kind, _registryOnly, _status },
        };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_list);
        Content = PanelGuide.Under(PanelGuide.Words, root);
    }

    /// Load what the project holding `dir` can reach. Off the UI thread: the stdlib and every package are parsed on first use.
    public void Update(string? dir)
    {
        if (dir is null) { _status.Text = "Open a folder or a file — the words are a project's."; return; }
        _dir = dir;
        int request = ++_request;
        _status.Text = "reading…";
        Task.Run(() =>
        {
            try { return (VocabCatalog.LoadEverything(dir), (string?)null); }
            catch (Exception ex) { return ((IReadOnlyList<VocabCatalog.Entry>)Array.Empty<VocabCatalog.Entry>(), ex.Message); }
        }).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (request != _request) return;   // a later Update won
            var (entries, error) = t.Result;
            _all = entries;
            if (error is not null) _status.Text = "Could not read the words: " + error;
            else Show();
        }));
    }

    private void Show()
    {
        string? kind = Kinds[Math.Max(0, _kind.SelectedIndex)].Kind;
        IEnumerable<VocabCatalog.Entry> pool = _all;
        if (kind is not null) pool = pool.Where(e => e.Kind == kind);
        if (_registryOnly.IsChecked == true) pool = pool.Where(e => e.Source == VocabCatalog.Registry);
        var query = (_search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = query.Length == 0
            ? pool.OrderBy(e => VocabCatalog.SourceOrder(e.Source)).ToList()
            : VocabCatalog.Search(pool.ToList(), query).ToList();

        const int Shown = 300;   // a list nobody scrolls past; the search narrows it
        _list.ItemsSource = found.Take(Shown).Select(Row).ToList();
        _status.Text = found.Count > Shown ? $"{Shown} of {found.Count} — search to narrow" : $"{found.Count} of {_all.Count}";
    }

    private static Control Row(VocabCatalog.Entry e)
    {
        var head = new TextBlock
        {
            Text = e.Head + (e.Kind != "fn" && e.Detail is { } d ? "   " + d : ""),
            FontFamily = new FontFamily("Cascadia Code,Consolas,monospace"), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var where = new TextBlock
        {
            Text = e.Source == VocabCatalog.Registry || e.Source == VocabCatalog.BuiltIn
                ? e.Source + " · no need"
                : $"{e.Source} · {e.Use}",
            Foreground = Brushes.Gray, FontSize = 11,
        };
        var panel = new StackPanel { Spacing = 1, Tag = e, Children = { head, where } };
        if (!string.IsNullOrWhiteSpace(e.Meaning))
            panel.Children.Insert(1, new TextBlock { Text = e.Meaning, FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });
        ToolTip.SetTip(panel, e.Key);
        return panel;
    }

    private void InsertSelected()
    {
        if (_list.SelectedItem is Control { Tag: VocabCatalog.Entry entry }) Insert?.Invoke(entry);
    }
}
