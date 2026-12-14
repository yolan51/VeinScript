using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vein.Workbench;

// What each Vocabulary panel is, said once and shown in three places: the Vocabulary menu (icon, name, one line), the
// panel's tab (icon, name) and a header band at the top of the panel itself (icon, name, how far it looks, one line,
// and "How it works" opened on request).
//
// WHY ONE TABLE. Five panels answer five different questions about words and faculties, and their names alone do not
// say which: "Words" and "Resolver" both search, "Atlas" and "Resolver" both look at every project. A reader who opens
// one has to be told, on the panel, what it is looking at and how far (this project, everything indexed, this bundle,
// a chain network). Written here, the menu, the tab and the panel cannot disagree.
//
// THE ORDER IS THE ORDER OF USE: what my project can already write, then what exists anywhere, then checking my file
// against it, then comparing my bundle, then publishing it.
internal sealed record PanelInfo(int Tab, string Title, string Scope, string Tagline, string[] How, string Icon, Color Hue);

internal static class PanelGuide
{
    // Icons are stroked paths on a 24 x 24 grid, drawn by hand: no art file to ship, and they take the panel's colour.
    private const string Book = "M4 5 H10 A2 2 0 0 1 12 7 V20 A2 2 0 0 0 10 18 H4 Z M20 5 H14 A2 2 0 0 0 12 7 V20 A2 2 0 0 1 14 18 H20 Z";
    private const string Lens = "M4 10 A6 6 0 1 0 16 10 A6 6 0 1 0 4 10 M14.5 14.5 L20.5 20.5 M8 10 H12 M10 8 V12";
    private const string Globe = "M4 12 A8 8 0 1 0 20 12 A8 8 0 1 0 4 12 M4 12 H20 M12 4 C8 8 8 16 12 20 M12 4 C16 8 16 16 12 20";
    private const string Helix = "M7 3 C7 9 17 9 17 15 C17 18 15 20 12 21 M17 3 C17 9 7 9 7 15 C7 18 9 20 12 21 M8.5 6 H15.5 M9.5 12 H14.5 M8.5 17 H15.5";
    private const string Links = "M10 8 H7 A4 4 0 0 0 7 16 H10 M14 8 H17 A4 4 0 0 1 17 16 H14 M8.5 12 H15.5";

    public static readonly PanelInfo Words = new(18, "Words", "this project",
        "The words your project can write right now.",
        new[]
        {
            "Lists every shape, mark, event, builder and function this project reaches: the Registry, the standard library, its packages and its own files.",
            "Search by name, by meaning or by a field. Double-click a row (or press Enter) to write it at the cursor, with the need line its bundle takes.",
            "Look here first, before declaring anything: the word may already be yours to use.",
        }, Book, Color.FromRgb(0x82, 0xE0, 0xAA));

    public static readonly PanelInfo Resolver = new(19, "Resolver", "every indexed project",
        "Find a word, or a whole faculty, that already exists somewhere.",
        new[]
        {
            "Find a word: describe it (consume an item) or give a fact (field:owner:Entity, emits:@Died). Select a result to read its contract.",
            "Find a faculty: say in a sentence what it does and list its capabilities. Each one is answered: it exists, or it is yours to write. Give a name and press Start it here to get a starter file.",
            "Browse faculties: every faculty by domain, a page at a time. Select one to read its card: what it consumes, emits and modifies, its guarantees and their tests.",
            "It looks at public projects unless you tick My private projects. What a private project shows is yours: do not paste it elsewhere.",
        }, Lens, Color.FromRgb(0x4A, 0x84, 0xF5));

    public static readonly PanelInfo Atlas = new(16, "Atlas", "every indexed project",
        "Check the open file against everything indexed: copies, look-alikes, events somebody already emits.",
        new[]
        {
            "Check this file: compares the open file with every indexed declaration and notes the same text, the same structure, or a word nobody has yet.",
            "Discover: describe what you want to build. For each thing it asks for, the panel lists what already exists and how to reuse it.",
            "Search: words in a name, a doc or a contract. Open VeinAtlas shows the same result in the full app (projects, graph, history).",
        }, Globe, Color.FromRgb(0xE8, 0xC4, 0x68));

    public static readonly PanelInfo Dna = new(15, "DNA", "this bundle",
        "Compare the open bundle with its closest relatives in ShardStore or in this folder.",
        new[]
        {
            "Left: the bundles most like the open one, closest first. Select one to see both side by side.",
            "Right: every statistic for both, the difference, how many genes they share per kind, and what was only renamed.",
            "Use it before publishing, to see whether the bundle is new or a near copy of an existing one.",
        }, Helix, Color.FromRgb(0xFF, 0x7A, 0x90));

    public static readonly PanelInfo Chain = new(17, "Chain", "a VeinChain network",
        "Register and publish this bundle on a VeinChain network, and see what your account earned.",
        new[]
        {
            "Left: your account: its balance, what it earned for useful VeinScript, its packages.",
            "Right: the open bundle's package and its verified versions, with the actions: register, publish a version, endorse, link your ShardStore account.",
            "It needs a running VeinChain node. With none, the panel says how to start the demo network.",
        }, Links, Color.FromRgb(0xB4, 0x8C, 0xF0));

    /// In the order of use.
    public static readonly PanelInfo[] Vocabulary = { Words, Resolver, Atlas, Dna, Chain };

    public static Control Icon(PanelInfo info, double size) => Icon(info.Icon, new SolidColorBrush(info.Hue), size);

    public static Control Icon(string path, IBrush brush, double size)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(path), Stroke = brush, StrokeThickness = 1.7,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        });
        return new Viewbox { Width = size, Height = size, Child = canvas, VerticalAlignment = VerticalAlignment.Center };
    }

    /// A small label saying how far a panel looks ("this project", "every indexed project").
    public static Control Chip(string text, Color hue) => new Border
    {
        Background = new SolidColorBrush(hue, 0.16), CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 10.5, Foreground = new SolidColorBrush(hue), FontWeight = FontWeight.SemiBold },
    };

    /// A tab's header: the icon beside the name.
    public static Control TabHeader(PanelInfo info) => new StackPanel
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children = { Icon(info, 15), new TextBlock { Text = info.Title, VerticalAlignment = VerticalAlignment.Center } },
    };

    /// A menu item: the icon, the name, and under it the one line saying what the panel is for.
    public static MenuItem MenuItem(PanelInfo info)
    {
        var text = new StackPanel
        {
            Spacing = 1, Margin = new Thickness(0, 3),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new TextBlock { Text = info.Title, FontWeight = FontWeight.SemiBold }, Chip(info.Scope, info.Hue) },
                },
                new TextBlock { Text = info.Tagline, FontSize = 11, Foreground = Palette.Muted, MaxWidth = 420, TextWrapping = TextWrapping.Wrap },
            },
        };
        return new MenuItem { Header = text, Icon = Icon(info, 20), Tag = info.Tab.ToString() };
    }

    /// The band at the top of a panel: what you are looking at, how far it looks, and how it works on request.
    public static Control Header(PanelInfo info)
    {
        var how = new StackPanel { Spacing = 3, Margin = new Thickness(38, 6, 0, 2), IsVisible = false };
        foreach (string line in info.How)
            how.Children.Add(new TextBlock { Text = "•  " + line, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Palette.Ink, Opacity = 0.9 });

        var toggle = new Button { Content = "How it works ▾", FontSize = 11, Padding = new Thickness(10, 2), VerticalAlignment = VerticalAlignment.Center };
        toggle.Click += (_, _) =>
        {
            how.IsVisible = !how.IsVisible;
            toggle.Content = how.IsVisible ? "Hide ▴" : "How it works ▾";
        };

        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Children =
            {
                Icon(info, 26),
                new TextBlock { Text = info.Title, FontSize = 15, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center },
                Chip("looks at " + info.Scope, info.Hue),
                new TextBlock { Text = info.Tagline, FontSize = 12, Foreground = Palette.Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var top = new DockPanel();
        DockPanel.SetDock(toggle, Dock.Right);
        top.Children.Add(toggle);
        top.Children.Add(title);

        return new Border
        {
            Background = Palette.Header, BorderBrush = new SolidColorBrush(info.Hue, 0.55), BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 6),
            Child = new StackPanel { Children = { top, how } },
        };
    }

    /// A panel's content under its header band.
    public static Control Under(PanelInfo info, Control content)
    {
        var root = new DockPanel();
        var header = Header(info);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(content);
        return root;
    }
}
