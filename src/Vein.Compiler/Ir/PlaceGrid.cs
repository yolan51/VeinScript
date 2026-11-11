using System.Collections.Concurrent;

namespace Vein.Compiler.Ir;

/// `target $S on near(who, r) as x` (D35) — ONE implementation, for the interpreter and the compiled runtime alike,
/// as PayloadFold and CollectionRules are: the two must find the same identities in the same order.
///
/// WHAT IT ANSWERS. Every placed identity within `r` of `who` (3D, inclusive), never `who` itself, ascending by id —
/// the order a scan gives, so a loop that keeps the nearest breaks ties exactly as the scan it replaces did. Both the
/// centre and the others are where they stood at the LAST COMMIT: a scan already reads every other identity there
/// (RULES 13), and reading `who` there too keeps the two runtimes equal — compiled code holds a binding's pending
/// writes in a local copy no runtime call can see.
///
/// HOW. A uniform hash grid per cell size, the next power of two at or above the radius, so a query looks at no more
/// than three cells along each axis. A program asking for radii 2 and 8 keeps two grids. A grid is rebuilt on the
/// first query after the runtime says places changed (`Moved`) — a commit that wrote `$Position` or `$World`, an
/// attach or destroy, a compose — so a frame where a thousand bodies each ask pays one O(N) build and then a few
/// cells each, where a scan paid O(N) per ask.
///
/// The runtime feeds it: `places` lists every placed identity, ascending by id, with its committed place (`$World`
/// when the identity carries it, else `$Position` — where a host draws it).
public sealed class PlaceGrid(Func<IEnumerable<(long Id, double X, double Y, double Z)>> places)
{
    private readonly record struct Point(long Id, double X, double Y, double Z);

    private sealed class Grid(int version)
    {
        public readonly int Version = version;
        public readonly Dictionary<(long, long, long), List<Point>> Cells = new();
        public readonly Dictionary<long, Point> ById = new();
        public readonly List<Point> All = new();
    }

    /// Past this a radius is "everywhere": every placed identity is measured, no cells.
    private const int MaxExponent = 60;

    private int _version;
    private readonly object _gate = new();
    // Workers sharing a phase may ask at once (P4); a phase never changes places, so a built grid is read-only.
    private readonly ConcurrentDictionary<int, Grid> _grids = new();

    /// Places changed: the next query rebuilds. Called by the runtime between units, never during one.
    public void Moved() => Interlocked.Increment(ref _version);

    public long[] Near(long who, double radius)
    {
        if (who <= 0 || double.IsNaN(radius) || radius < 0) return Array.Empty<long>();

        int exponent = Exponent(radius);
        var grid = GridFor(exponent);
        if (!grid.ById.TryGetValue(who, out var centre)) return Array.Empty<long>();

        double r2 = radius * radius;
        var found = new List<long>();
        if (exponent > MaxExponent)
        {
            foreach (var p in grid.All)
                if (p.Id != who && Dist2(p, centre) <= r2) found.Add(p.Id);
            return found.ToArray();   // All is ascending already
        }

        double size = Math.ScaleB(1.0, exponent);
        long x0 = Cell(centre.X - radius, size), x1 = Cell(centre.X + radius, size);
        long y0 = Cell(centre.Y - radius, size), y1 = Cell(centre.Y + radius, size);
        long z0 = Cell(centre.Z - radius, size), z1 = Cell(centre.Z + radius, size);
        for (long x = x0; x <= x1; x++)
        for (long y = y0; y <= y1; y++)
        for (long z = z0; z <= z1; z++)
            if (grid.Cells.TryGetValue((x, y, z), out var cell))
                foreach (var p in cell)
                    if (p.Id != who && Dist2(p, centre) <= r2) found.Add(p.Id);
        found.Sort();
        return found.ToArray();
    }

    private Grid GridFor(int exponent)
    {
        int version = Volatile.Read(ref _version);
        if (_grids.TryGetValue(exponent, out var grid) && grid.Version == version) return grid;
        lock (_gate)
        {
            if (_grids.TryGetValue(exponent, out grid) && grid.Version == version) return grid;
            grid = Build(exponent, version);
            _grids[exponent] = grid;
            return grid;
        }
    }

    private Grid Build(int exponent, int version)
    {
        var grid = new Grid(version);
        double size = Math.ScaleB(1.0, Math.Min(exponent, MaxExponent));
        foreach (var (id, x, y, z) in places())
        {
            var p = new Point(id, x, y, z);
            grid.ById[id] = p;
            grid.All.Add(p);
            if (exponent > MaxExponent) continue;
            var key = (Cell(x, size), Cell(y, size), Cell(z, size));
            if (!grid.Cells.TryGetValue(key, out var cell)) grid.Cells[key] = cell = new List<Point>();
            cell.Add(p);
        }
        return grid;
    }

    /// The cell size's power of two: the smallest at or above the radius, never below 1 (a radius under a metre
    /// shares the 1 m grid). Infinity, or anything past 2^60, is "everywhere".
    private static int Exponent(double radius)
    {
        if (double.IsInfinity(radius)) return MaxExponent + 1;
        int e = 0;
        double size = 1.0;
        while (size < radius && e <= MaxExponent) { size *= 2; e++; }
        return e;
    }

    private static long Cell(double v, double size) => (long)Math.Floor(v / size);

    private static double Dist2(Point a, Point b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z);
}
