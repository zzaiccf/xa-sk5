namespace WindowSocks.Core;

public readonly record struct LayoutRect(int X, int Y, int Width, int Height);

// Tiles N windows over a monitor work area, or spreads them over several monitors.
public static class WindowGrid
{
    // Columns × rows whose cells stay closest to a desktop-window shape (16:10) with few empty cells.
    public static (int Columns, int Rows) Shape(int count, int width, int height)
    {
        if (count <= 0 || width <= 0 || height <= 0) return (0, 0);
        (int, int) best = (1, count); double bestScore = double.MaxValue;
        for (int columns = 1; columns <= count; columns++) {
            int rows = (count + columns - 1) / columns;
            double cell = width / (double)columns / (height / (double)rows);
            double score = Math.Abs(Math.Log(cell / 1.6)) + (columns * rows - count) * 0.2;
            if (score < bestScore - 1e-9) { bestScore = score; best = (columns, rows); }
        }
        return best;
    }
    public static LayoutRect[] Cells(int count, LayoutRect area)
    {
        var (columns, rows) = Shape(count, area.Width, area.Height);
        var cells = new LayoutRect[Math.Max(0, count)];
        for (int i = 0; i < cells.Length; i++) {
            int row = i / columns, column = i % columns;
            int x0 = area.X + (int)((long)area.Width * column / columns), x1 = area.X + (int)((long)area.Width * (column + 1) / columns);
            int y0 = area.Y + (int)((long)area.Height * row / rows), y1 = area.Y + (int)((long)area.Height * (row + 1) / rows);
            cells[i] = new(x0, y0, x1 - x0, y1 - y0);
        }
        return cells;
    }
    // Windows per monitor in proportion to each work area (largest remainder), in monitor order.
    public static int[] Split(int count, IReadOnlyList<LayoutRect> areas)
    {
        var result = new int[areas.Count];
        if (count <= 0 || areas.Count == 0) return result;
        double total = areas.Sum(a => (double)Math.Max(0, a.Width) * Math.Max(0, a.Height));
        if (total <= 0) { result[0] = count; return result; }
        var exact = areas.Select(a => count * ((double)Math.Max(0, a.Width) * Math.Max(0, a.Height)) / total).ToArray();
        for (int i = 0; i < result.Length; i++) result[i] = (int)Math.Floor(exact[i]);
        foreach (int i in Enumerable.Range(0, result.Length).OrderByDescending(i => exact[i] - result[i]).ThenBy(i => i).Take(count - result.Sum())) result[i]++;
        return result;
    }
    // Cells for every window: on one monitor, or spread over all of them.
    public static LayoutRect[] Plan(int count, IReadOnlyList<LayoutRect> areas, int monitor)
    {
        if (count <= 0 || areas.Count == 0) return [];
        if (monitor >= 0) return Cells(count, areas[Math.Min(monitor, areas.Count - 1)]);
        var split = Split(count, areas);
        return split.SelectMany((n, i) => Cells(n, areas[i])).ToArray();
    }
}
