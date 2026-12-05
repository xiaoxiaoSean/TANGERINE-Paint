using System.Globalization;

namespace TANGERINE_Paint;

// Pixels are opaque BGR32. Every render works on a private copy, never on the displayed document.
internal static class Raster
{
    public static bool ValidSize(int w, int h) => w > 0 && h > 0;
    public static int[] Blank(int w, int h) { var p = new int[w * h]; Array.Fill(p, 0xFFFFFF); return p; }
    public static int Color(string hex) => int.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    public static bool ValidColor(string s) => s.Length == 7 && s[0] == '#' && s.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    public static int[] Draw(int[] source, int w, int h, ToolSpec tool, Settings s, PaintPoint[] points, CancellationToken ct)
    {
        var target = (int[])source.Clone();
        int color = tool.Id == "eraser" ? 0xFFFFFF : Color(s.Color);
        switch (tool.Kind)
        {
            case ToolKind.Brush: Stroke(target, w, h, tool.Id, s, color, points, ct); break;
            case ToolKind.Shape: Shape(target, w, h, tool.Id, s, color, points[0], points[1], ct); break;
            case ToolKind.Fill: Fill(target, w, h, s, color, points[0], ct); break;
        }
        return target;
    }

    public static PaintImage Draw(PaintImage image, ToolSpec tool, Settings settings, PaintPoint[] points,
        CancellationToken ct, Action<long, long?>? progress = null)
    {
        if (settings.Opacity == 0) return image;
        int color = tool.Id == "eraser" ? PaintImage.White : Color(settings.Color);
        if (tool.Kind == ToolKind.Fill)
        {
            if (image.Tiles.Count == 0 || settings.Tolerance == 255 && settings.Opacity == 1)
            {
                ct.ThrowIfCancellationRequested();
                int target = Blend(image.Background, color, settings.Opacity);
                if (image.Tiles.Count == 0 && target == image.Background) return image;
                return image with { Background = target, Tiles = image.Tiles.Clear() };
            }
            return FillTiles(image, settings, color, points[0], ct, progress);
        }
        var edit = new TileEdit(image);
        int side = PaintImage.Side, pad = (int)Math.Ceiling(settings.Width * .72 + 3);
        var tileKeys = new HashSet<(int X, int Y)>();
        void Add(double x, double y, double u, double v)
        {
            int left = (int)Math.Max(0, Math.Min(x, u) - pad) / side, right = (int)Math.Min(image.Width - 1, Math.Max(x, u) + pad) / side;
            int top = (int)Math.Max(0, Math.Min(y, v) - pad) / side, bottom = (int)Math.Min(image.Height - 1, Math.Max(y, v) + pad) / side;
            for (int ty = top; ty <= bottom; ++ty)
            for (int tx = left; tx <= right; ++tx) tileKeys.Add((tx, ty));
        }
        if (tool.Kind == ToolKind.Brush || tool.Id == "line")
        {
            double length = 0, stampArea = (double)Math.Min(image.Width, pad * 2 + 3) * Math.Min(image.Height, pad * 2 + 3);
            if (points.Length == 1) Add(points[0].X, points[0].Y, points[0].X, points[0].Y);
            for (int i = 1; i < points.Length; ++i)
            {
                var a = points[i - 1]; var b = points[i];
                double dx = b.X - a.X, dy = b.Y - a.Y, dist = Math.Sqrt(dx * dx + dy * dy); length += dist;
                if (tool.Kind == ToolKind.Brush && (length / Math.Max(.7, settings.Width * .15) + 2d * (points.Length - 1)) * stampArea > 360_000_000)
                    throw new PaintError("STROKE_TOO_LARGE", "Divide the path into shorter strokes and call draw_stroke in order.");
                int n = Math.Max(1, (int)Math.Ceiling(dist / (side / 2d)));
                for (int k = 0; k < n; ++k) { if ((k & 1023) == 0) ct.ThrowIfCancellationRequested(); Add(a.X + dx * k / n, a.Y + dy * k / n, a.X + dx * (k + 1d) / n, a.Y + dy * (k + 1d) / n); }
            }
        }
        else
        {
            // Enumerate tiles lazily for large shapes, including shapes much larger than the viewport.
            int tx0 = (int)Math.Max(0L, (long)Math.Min(points[0].X, points[1].X) - pad) / side;
            int tx1 = (int)Math.Min(image.Width - 1L, (long)Math.Max(points[0].X, points[1].X) + pad) / side;
            int ty0 = (int)Math.Max(0L, (long)Math.Min(points[0].Y, points[1].Y) - pad) / side;
            int ty1 = (int)Math.Min(image.Height - 1L, (long)Math.Max(points[0].Y, points[1].Y) + pad) / side;
            long n = 0, total = (tx1 - tx0 + 1L) * (ty1 - ty0 + 1L);
            for (int ty = ty0; ty <= ty1; ++ty)
            for (int tx = tx0; tx <= tx1; ++tx) { PaintTile(tx, ty); progress?.Invoke(++n, total); }
            return edit.Commit(ct);
        }
        long done = 0;
        foreach (var (x, y) in tileKeys) { PaintTile(x, y); progress?.Invoke(++done, tileKeys.Count); }
        return edit.Commit(ct);

        void PaintTile(int tx, int ty)
        {
            ct.ThrowIfCancellationRequested(); int ox = tx * side, oy = ty * side;
            var data = edit.Get(tx, ty);
            // Storage always has a full stride; partial edge tiles keep their physical padding private.
            int cw = Math.Min(side, image.Width - ox), ch = Math.Min(side, image.Height - oy);
            if (tool.Kind == ToolKind.Brush) Stroke(data, side, ch, tool.Id, settings, color, points, ct, ox, oy);
            else Shape(data, side, ch, tool.Id, settings, color, points[0], points[1], ct, ox, oy);
            if (cw < side) for (int y = 0; y < ch; ++y) data.AsSpan(y * side + cw, side - cw).Fill(image.Background);
        }
    }

    private static PaintImage FillTiles(PaintImage image, Settings settings, int color, PaintPoint start, CancellationToken ct,
        Action<long, long?>? progress)
    {
        int seed = image.Read(start.X, start.Y), side = PaintImage.Side;
        if (settings.Tolerance == 0 && Blend(seed, color, settings.Opacity) == seed) return image;
        var edit = new TileEdit(image);
        using var visited = new FillVisited();
        var pending = new Dictionary<(int, int), Queue<(int X, int Y)>>();
        var tiles = new Queue<(int X, int Y)>(); long done = 0;
        void Add(int x, int y)
        {
            var key = (x / side, y / side);
            if (!pending.TryGetValue(key, out var q)) { pending[key] = q = new(); tiles.Enqueue(key); }
            q.Enqueue((x % side, y % side));
        }
        Add(start.X, start.Y);
        while (tiles.TryDequeue(out var key))
        {
            ct.ThrowIfCancellationRequested(); var queue = pending[key]; pending.Remove(key);
            int ox = key.X * side, oy = key.Y * side;
            int w = Math.Min(side, image.Width - ox), h = Math.Min(side, image.Height - oy);
            var bits = visited.Get(key);
            var source = image.Tiles.TryGetValue(key, out var sourceTile) ? sourceTile.Read() : null;
            int[]? destination = null;
            int Pixel(int pos) => source?[pos] ?? image.Background;
            bool Match(int x, int y)
            {
                if (x < 0 || x >= w || y < 0 || y >= h) return false;
                int pos = y * side + x;
                if ((bits[pos >> 3] & (1 << (pos & 7))) != 0) return false;
                int c = Pixel(pos);
                return Math.Abs((c & 255) - (seed & 255)) <= settings.Tolerance && Math.Abs(((c >> 8) & 255) - ((seed >> 8) & 255)) <= settings.Tolerance && Math.Abs((c >> 16) - (seed >> 16)) <= settings.Tolerance;
            }
            while (queue.TryDequeue(out var pos))
            {
                ct.ThrowIfCancellationRequested(); if (!Match(pos.X, pos.Y)) continue;
                int x0 = pos.X, x1 = pos.X, y = pos.Y;
                while (Match(x0 - 1, y)) --x0;
                while (Match(x1 + 1, y)) ++x1;
                if (x0 == 0 && ox > 0) Add(ox - 1, oy + y);
                if (x1 == w - 1 && ox + w < image.Width) Add(ox + w, oy + y);
                destination ??= edit.Get(key.X, key.Y);
                bool up = false, down = false;
                for (int x = x0; x <= x1; ++x)
                {
                    int index = y * side + x;
                    bits[index >> 3] |= (byte)(1 << (index & 7));
                    destination[index] = Blend(Pixel(index), color, settings.Opacity);
                    if (y == 0 && oy > 0) Add(ox + x, oy - 1);
                    if (y == h - 1 && oy + h < image.Height) Add(ox + x, oy + h);
                    bool a = Match(x, y - 1), b = Match(x, y + 1);
                    if (a && !up) queue.Enqueue((x, y - 1)); if (b && !down) queue.Enqueue((x, y + 1));
                    up = a; down = b;
                }
                done += x1 - x0 + 1L;
            }
            progress?.Invoke(done, null);
        }
        return edit.Commit(ct);
    }

    // Store the fill visit map in a small LRU; a huge canvas does not imply a huge resident bitset.
    private sealed class FillVisited : IDisposable
    {
        private const int ByteCount = PaintImage.TileArea / 8, Capacity = 32;
        private readonly Dictionary<(int, int), long> _offsets = [];
        private readonly Dictionary<(int, int), LinkedListNode<((int, int) Key, byte[] Bits)>> _resident = [];
        private readonly LinkedList<((int, int) Key, byte[] Bits)> _order = new();
        private System.IO.FileStream? _file;
        public byte[] Get((int, int) key)
        {
            if (_resident.TryGetValue(key, out var node)) { _order.Remove(node); _order.AddFirst(node); return node.Value.Bits; }
            if (_order.Count >= Capacity)
            {
                var last = _order.Last!.Value; _order.RemoveLast(); _resident.Remove(last.Key);
                _file ??= new System.IO.FileStream(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tangerine-fill-{Guid.NewGuid():N}.tmp"),
                    System.IO.FileMode.CreateNew, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None, 4096, System.IO.FileOptions.DeleteOnClose);
                if (!_offsets.TryGetValue(last.Key, out var offset)) _offsets[last.Key] = offset = _file.Length;
                _file.Position = offset; _file.Write(last.Bits);
            }
            var bits = new byte[ByteCount];
            if (_offsets.TryGetValue(key, out var existing)) { _file!.Position = existing; _file.ReadExactly(bits); }
            _resident[key] = _order.AddFirst((key, bits)); return bits;
        }
        public void Dispose() => _file?.Dispose();
    }

    private static double Cover(double distance, double radius) => Math.Clamp(radius + .5 - distance, 0, 1);
    private static double Noise(int x, int y)
    {
        uint n = unchecked((uint)x * 0x9e3779b1u ^ (uint)y * 0x85ebca6bu);
        n ^= n >> 16; n *= 0x7feb352du; n ^= n >> 15;
        return (n & 255) / 255.0;
    }
    private static int Blend(int dest, int src, double amount)
    {
        if (amount <= 0) return dest;
        if (amount >= 1) return src;
        int C(int shift) => (int)Math.Round(((dest >> shift) & 255) * (1 - amount) + ((src >> shift) & 255) * amount);
        return C(16) << 16 | C(8) << 8 | C(0);
    }

    private static void Stroke(int[] pixels, int w, int h, string id, Settings s, int color, PaintPoint[] path, CancellationToken ct, int ox = 0, int oy = 0)
    {
        var coverage = new byte[pixels.Length];
        var ridge = id == "oil_brush" ? new byte[pixels.Length] : null;
        double r = s.Width / 2.0;
        double step = Math.Max(.7, r * .30);
        void Stamp(double cx, double cy, double ux, double uy)
        {
            ct.ThrowIfCancellationRequested();
            int pad = (int)Math.Ceiling(r * 1.43 + 2);
            for (int y = (int)Math.Clamp(Math.Floor(cy - oy) - pad, 0, h); y <= Math.Min(h - 1, Math.Ceiling(cy - oy) + pad); y++)
            for (int x = (int)Math.Clamp(Math.Floor(cx - ox) - pad, 0, w); x <= Math.Min(w - 1, Math.Ceiling(cx - ox) + pad); x++)
            {
                double dx = x + (double)ox - cx, dy = y + (double)oy - cy;
                double d = Math.Sqrt(dx * dx + dy * dy), across = dy * ux - dx * uy;
                double a; byte sheen = 128;
                switch (id)
                {
                    case "pencil": a = Cover(d, r) * (.22 + .75 * Noise(x + ox, y + oy)); break;
                    case "watercolor":
                        double t = d / r;
                        a = (.25 + .30 * Math.Exp(-Math.Pow((t - .82) * 7, 2))) * Math.Clamp((1.18 - t) * 3.8, 0, 1) * (.77 + .23 * Noise(x + ox, y + oy));
                        break;
                    case "oil_brush":
                        double bristle = Math.Sin(across * 2.4) * .5 + .5;
                        a = Cover(d, r) * (.75 + .25 * bristle);
                        sheen = (byte)(bristle * 255);
                        break;
                    case "marker":
                        double tipX = .866 * dx + .5 * dy, tipY = -.5 * dx + .866 * dy;
                        a = Cover(Math.Max(Math.Abs(tipX), Math.Abs(tipY) * 2.1), r) * .63;
                        break;
                    case "charcoal":
                        a = Math.Clamp(1 - d / (r + .5), 0, 1) * Math.Pow(Noise(x + ox, y + oy), 1.65); break;
                    default: a = Cover(d, r); break;
                }
                int i = y * w + x, v = (int)Math.Round(a * 255);
                if (v <= coverage[i]) continue;
                coverage[i] = (byte)v;
                if (ridge is not null) ridge[i] = sheen;
            }
        }
        if (path.Length == 1) Stamp(path[0].X, path[0].Y, 1, 0);
        for (int i = 1; i < path.Length; i++)
        {
            var a = path[i - 1]; var b = path[i];
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            int n = Math.Max(1, (int)Math.Ceiling(len / step));
            int pad = (int)Math.Ceiling(r * 1.43 + 3);
            double lo = 0, hi = 1;
            bool Clip(double v, double delta, double min, double max)
            {
                if (delta == 0) return v >= min && v <= max;
                double t1 = (min - v) / delta, t2 = (max - v) / delta;
                lo = Math.Max(lo, Math.Min(t1, t2)); hi = Math.Min(hi, Math.Max(t1, t2)); return lo <= hi;
            }
            if (!Clip(a.X, dx, ox - (double)pad, ox + (double)w + pad) || !Clip(a.Y, dy, oy - (double)pad, oy + (double)h + pad)) continue;
            for (int j = Math.Max(0, (int)Math.Floor(lo * n)); j <= Math.Min(n, (int)Math.Ceiling(hi * n)); j++)
                Stamp(a.X + dx * j / n, a.Y + dy * j / n, len == 0 ? 1 : dx / len, len == 0 ? 0 : dy / len);
        }
        for (int i = 0; i < pixels.Length; i++)
        {
            if ((i & 8191) == 0) ct.ThrowIfCancellationRequested();
            if (coverage[i] == 0) continue;
            int paint = ridge is null ? color : ridge[i] >= 128
                ? Blend(color, 0xFFFFFF, (ridge[i] - 128) / 700.0)
                : Blend(color, 0, (128 - ridge[i]) / 950.0);
            pixels[i] = Blend(pixels[i], paint, coverage[i] / 255.0 * s.Opacity);
        }
    }

    private static void Shape(int[] pixels, int w, int h, string id, Settings s, int color, PaintPoint a, PaintPoint b, CancellationToken ct, int ox = 0, int oy = 0)
    {
        double r = s.Width / 2.0, cx = (a.X + (double)b.X) / 2.0, cy = (a.Y + (double)b.Y) / 2.0;
        double rx = Math.Abs(a.X - b.X) / 2.0, ry = Math.Abs(a.Y - b.Y) / 2.0;
        int pad = (int)Math.Ceiling(r + 1);
        for (int y = (int)Math.Clamp((long)Math.Min(a.Y, b.Y) - pad - oy, 0, h); y <= Math.Min(h - 1, (long)Math.Max(a.Y, b.Y) + pad - oy); y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = (int)Math.Clamp((long)Math.Min(a.X, b.X) - pad - ox, 0, w); x <= Math.Min(w - 1, (long)Math.Max(a.X, b.X) + pad - ox); x++)
            {
                double d;
                if (id == "line" || rx == 0 || ry == 0)
                {
                    double vx = b.X - a.X, vy = b.Y - a.Y, ll = vx * vx + vy * vy;
                    double t = ll == 0 ? 0 : Math.Clamp(((x + (double)ox - a.X) * vx + (y + (double)oy - a.Y) * vy) / ll, 0, 1);
                    double dx = x + (double)ox - a.X - t * vx, dy = y + (double)oy - a.Y - t * vy;
                    d = Math.Sqrt(dx * dx + dy * dy);
                }
                else if (id == "rectangle")
                {
                    double dx = Math.Abs(x + (double)ox - cx) - rx, dy = Math.Abs(y + (double)oy - cy) - ry;
                    d = Math.Sqrt(Math.Pow(Math.Max(0, dx), 2) + Math.Pow(Math.Max(0, dy), 2)) + Math.Min(0, Math.Max(dx, dy));
                }
                else
                {
                    double px = (x + (double)ox - cx) / rx, py = (y + (double)oy - cy) / ry;
                    double k0 = Math.Sqrt(px * px + py * py), k1 = Math.Sqrt(Math.Pow(px / rx, 2) + Math.Pow(py / ry, 2));
                    d = k1 == 0 ? -Math.Min(rx, ry) : k0 * (k0 - 1) / k1;
                }
                double alpha = s.Filled && id != "line" ? Cover(d, 0) : Cover(Math.Abs(d), r);
                int i = y * w + x;
                pixels[i] = Blend(pixels[i], color, alpha * s.Opacity);
            }
        }
    }

    private static void Fill(int[] pixels, int w, int h, Settings s, int color, PaintPoint p, CancellationToken ct)
    {
        if (s.Opacity == 0) return;
        int index = p.Y * w + p.X, start = pixels[index];
        if (s.Tolerance == 0 && Blend(start, color, s.Opacity) == start) return;
        var seen = new System.Collections.BitArray(pixels.Length);
        var queue = new Queue<int>(); Push(index);
        int iterations = 0;
        while (queue.TryDequeue(out int i))
        {
            if ((++iterations & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (i % w != 0) Push(i - 1);
            if (i % w != w - 1) Push(i + 1);
            if (i >= w) Push(i - w);
            if (i < (h - 1) * w) Push(i + w);
        }
        void Push(int i)
        {
            if (seen[i]) return;
            seen[i] = true;
            int c = pixels[i];
            if (Math.Abs((c & 255) - (start & 255)) > s.Tolerance || Math.Abs(((c >> 8) & 255) - ((start >> 8) & 255)) > s.Tolerance || Math.Abs((c >> 16) - (start >> 16)) > s.Tolerance) return;
            pixels[i] = Blend(c, color, s.Opacity);
            queue.Enqueue(i);
        }
    }
}
