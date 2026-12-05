using System.Collections;
using System.Collections.Immutable;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TANGERINE_Paint;

internal sealed class Tile
{
    private static readonly object Gate = new();
    private static readonly LinkedList<Tile> Cache = new();
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "TANGERINE-Paint", Guid.NewGuid().ToString("N"));
    private const int Limit = 64;
    private LinkedListNode<Tile>? _node;
    private int[]? _pixels;
    private string? _path;
    static Tile() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    };
    public Tile(int[] pixels) { lock (Gate) Insert(pixels); }
    public int[] Read()
    {
        lock (Gate)
        {
            if (_node is not null) { Cache.Remove(_node); Cache.AddFirst(_node); return _pixels!; }
            var result = new int[PaintImage.TileArea];
            using var file = File.OpenRead(_path!); file.ReadExactly(MemoryMarshal.AsBytes(result.AsSpan()));
            Insert(result); return result;
        }
    }
    private void Insert(int[] pixels)
    {
        if (Cache.Count >= Limit)
        {
            var tail = Cache.Last!.Value;
            if (tail._path is null)
            {
                Directory.CreateDirectory(Folder);
                string path = Path.Combine(Folder, Guid.NewGuid().ToString("N"));
                try { using var file = File.Create(path); file.Write(MemoryMarshal.AsBytes(tail._pixels!.AsSpan())); }
                catch { TryDelete(path); throw; }
                tail._path = path;
            }
            Cache.RemoveLast(); tail._node = null; tail._pixels = null;
        }
        _pixels = pixels; _node = Cache.AddFirst(this);
    }
    ~Tile() { if (_path is { } path) TryDelete(path); }
    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}

internal sealed record PaintImage(int Width, int Height, int Background, ImmutableDictionary<(int X, int Y), Tile> Tiles)
{
    public const int Side = 512, TileArea = Side * Side, White = 0xFFFFFF;
    public static PaintImage Blank(int width, int height) => new(width, height, White, ImmutableDictionary<(int, int), Tile>.Empty);
    public static PaintImage Create(int width, int height, int[] pixels)
    {
        var image = Blank(width, height); var edit = new TileEdit(image);
        for (int y = 0, i = 0; y < height; ++y)
        for (int x = 0; x < width; ++x, ++i) if ((pixels[i] & White) != White) edit.Write(x, y, pixels[i] & White);
        return edit.Commit(CancellationToken.None);
    }
    public int[] Pixels // Compatibility for small test fixtures only.
    {
        get
        {
            var pixels = new int[checked(Width * Height)];
            for (int y = 0; y < Height; ++y) ReadRow(y, 0, pixels.AsSpan(y * Width, Width));
            return pixels;
        }
    }
    public BitmapSource Preview => Render(new(0, 0, Width, Height), Math.Min(Width, Math.Max(1, (int)Math.Round(Width * PreviewRatio))),
        Math.Min(Height, Math.Max(1, (int)Math.Round(Height * PreviewRatio))));
    private double PreviewRatio => Math.Min(1, 1600d / Math.Max(Width, Height));
    public int Read(int x, int y) => Tiles.TryGetValue((x / Side, y / Side), out var t) ? t.Read()[(y % Side) * Side + x % Side] : Background;
    public void ReadRow(int y, int x, Span<int> dest)
    {
        for (int i = 0; i < dest.Length;)
        {
            var span = dest.Slice(i, Math.Min(Side - x % Side, dest.Length - i));
            if (Tiles.TryGetValue((x / Side, y / Side), out var tile)) tile.Read().AsSpan((y % Side) * Side + x % Side, span.Length).CopyTo(span);
            else span.Fill(Background);
            i += span.Length; x += span.Length;
        }
    }
    public BitmapSource Render(Crop r, int width, int height, CancellationToken ct = default)
    {
        var data = new int[checked(width * height)];
        for (int y = 0; y < height; ++y) { ct.ThrowIfCancellationRequested(); ResampleRow(r, y, width, height, data.AsSpan(y * width, width)); }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, data, width * 4); bitmap.Freeze(); return bitmap;
    }
    public void ResampleRow(Crop r, int y, int width, int height, Span<int> row)
    {
        double yy = Math.Clamp((y + .5) * r.Height / height - .5, 0, r.Height - 1d);
        int sy = r.Y + (int)yy; double fy = yy - (int)yy;
        if (width == r.Width && height == r.Height) { ReadRow(sy, r.X, row); return; }
        if (Tiles.Count == 0) { row.Fill(Background); return; }
        int by = Math.Min(sy + 1, r.Y + r.Height - 1);
        int[]? a = null, b = null, aa = null, bb = null;
        int prior = -1, priorRight = -1;
        for (int x = 0; x < width; x++)
        {
            double xx = Math.Clamp((x + .5) * r.Width / width - .5, 0, r.Width - 1d);
            int sx = r.X + (int)xx, bx = Math.Min(sx + 1, r.X + r.Width - 1), tx = sx / Side, tr = bx / Side;
            if (tx != prior) { a = Get(tx, sy); b = Get(tx, by); prior = tx; }
            if (tr != priorRight) { aa = tr == tx ? a : Get(tr, sy); bb = tr == tx ? b : Get(tr, by); priorRight = tr; }
            double fx = xx - (int)xx;
            int c0 = a?[(sy % Side) * Side + sx % Side] ?? Background, c1 = aa?[(sy % Side) * Side + bx % Side] ?? Background;
            int c2 = b?[(by % Side) * Side + sx % Side] ?? Background, c3 = bb?[(by % Side) * Side + bx % Side] ?? Background;
            int Ch(int n) => (int)Math.Round((((c0 >> n) & 255) * (1 - fx) + ((c1 >> n) & 255) * fx) * (1 - fy) +
                (((c2 >> n) & 255) * (1 - fx) + ((c3 >> n) & 255) * fx) * fy);
            row[x] = Ch(16) << 16 | Ch(8) << 8 | Ch(0);
        }
        int[]? Get(int x, int originalY) => Tiles.TryGetValue((x, originalY / Side), out var t) ? t.Read() : null;
    }
}

internal sealed class TileEdit(PaintImage image)
{
    private readonly Dictionary<(int, int), int[]> _pending = [];
    private ImmutableDictionary<(int, int), Tile>.Builder? _tiles;
    private bool _changed;
    public int Read(int x, int y)
    {
        var key = (x / PaintImage.Side, y / PaintImage.Side);
        var i = (y % PaintImage.Side) * PaintImage.Side + x % PaintImage.Side;
        if (_pending.TryGetValue(key, out var p)) return p[i];
        if (_tiles is null) return image.Read(x, y);
        return _tiles.TryGetValue(key, out var t) ? t.Read()[i] : image.Background;
    }
    public int[] Get(int tx, int ty)
    {
        var key = (tx, ty);
        if (_pending.TryGetValue(key, out var p)) return p;
        if (_pending.Count == 16) Flush();
        Tile? tile;
        if (_tiles is null) image.Tiles.TryGetValue(key, out tile); else _tiles.TryGetValue(key, out tile);
        if (tile is not null) p = (int[])tile.Read().Clone();
        else { p = new int[PaintImage.TileArea]; Array.Fill(p, image.Background); }
        return _pending[key] = p;
    }
    public void Write(int x, int y, int rgb) => Get(x / PaintImage.Side, y / PaintImage.Side)[(y % PaintImage.Side) * PaintImage.Side + x % PaintImage.Side] = rgb;
    private void Flush()
    {
        _tiles ??= image.Tiles.ToBuilder();
        foreach (var (key, data) in _pending)
        {
            var exists = _tiles.TryGetValue(key, out var previous);
            if (exists ? previous!.Read().AsSpan().SequenceEqual(data) : data.AsSpan().IndexOfAnyExcept(image.Background) < 0) continue;
            if (data.AsSpan().IndexOfAnyExcept(image.Background) < 0) _tiles.Remove(key); else _tiles[key] = new(data);
            _changed = true;
        }
        _pending.Clear();
    }
    public PaintImage Commit(CancellationToken ct) { ct.ThrowIfCancellationRequested(); Flush(); return _changed ? image with { Tiles = _tiles!.ToImmutable() } : image; }
}
