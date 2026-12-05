using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TANGERINE_Paint;

internal static class ProjectFile
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Manifest(int Version, int Width, int Height, int Background = PaintImage.White);
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint v = (uint)i;
        for (int bit = 0; bit < 8; bit++) v = (v & 1) == 0 ? v >> 1 : (v >> 1) ^ 0xedb88320u;
        return v;
    }).ToArray();

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        return ~AddCrc(crc, bytes);
    }
    private static uint AddCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ b)];
        return crc;
    }

    public static byte[] Png(BitmapSource bitmap)
    {
        using var stream = new MemoryStream();
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        png.Save(stream);
        return stream.ToArray();
    }

    public static PaintImage Open(string path, CancellationToken ct = default)
    {
        using var stream = File.OpenRead(path);

        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        byte[] Read(string name, int limit)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException(LanguageManager.Format("TppMissingEntry", name));
            if (entry.Length < 1 || entry.Length > limit) throw new InvalidDataException(LanguageManager.Format("TppEntrySize", name));
            var bytes = new byte[(int)entry.Length];
            using var data = entry.Open();
            data.ReadExactly(bytes);
            if (data.ReadByte() != -1 || Crc32(bytes) != entry.Crc32) throw new InvalidDataException(LanguageManager.Format("TppEntryCorrupt", name));
            return bytes;
        }
        var m = JsonSerializer.Deserialize<Manifest>(Read("manifest.json", 4096), Json);
        if (m is null || m.Version is not (1 or 2)) throw new InvalidDataException(LanguageManager.Get("TppUnsupported"));
        if (!Raster.ValidSize(m.Width, m.Height)) throw new InvalidDataException(LanguageManager.Get("TppInvalidSize"));
        if (zip.Entries.Count(e => e.FullName == "manifest.json") != 1) throw new InvalidDataException(LanguageManager.Get("TppDuplicateManifest"));
        if (m.Version == 2)
        {
            if (m.Background is < 0 or > PaintImage.White) throw new InvalidDataException(LanguageManager.Get("TppInvalidBackground"));
            var tiles = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<(int, int), Tile>();
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.FullName == "manifest.json") continue;
                var parts = entry.FullName.Split('/');
                if (parts.Length != 3 || parts[0] != "tiles" || !parts[2].EndsWith(".rgb", StringComparison.Ordinal) ||
                    !int.TryParse(parts[1], out int y) || !int.TryParse(parts[2].AsSpan(0, parts[2].Length - 4), out int x) ||
                    x < 0 || x > (m.Width - 1) / PaintImage.Side || y < 0 || y > (m.Height - 1) / PaintImage.Side || tiles.ContainsKey((x, y)))
                    throw new InvalidDataException(LanguageManager.Get("TppInvalidTileCoordinates"));
                var data = new int[PaintImage.TileArea];
                var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan());
                using var tileStream = entry.Open();
                if (entry.Length != bytes.Length) throw new InvalidDataException(LanguageManager.Get("TppInvalidTileSize"));
                tileStream.ReadExactly(bytes);
                if (tileStream.ReadByte() != -1 || Crc32(bytes) != entry.Crc32 || data.Any(pixel => pixel is < 0 or > PaintImage.White))
                    throw new InvalidDataException(LanguageManager.Get("TppCorruptTile"));
                tiles.Add((x, y), new Tile(data));
            }
            return new(m.Width, m.Height, m.Background, tiles.ToImmutable());
        }
        if (zip.Entries.Count != 2) throw new InvalidDataException(LanguageManager.Get("TppInvalidV1"));
        var png = zip.GetEntry("canvas.png") ?? throw new InvalidDataException(LanguageManager.Get("TppMissingPng"));
        using var img = new FileStream(Path.Combine(Path.GetTempPath(), $"tangerine-v1-{Guid.NewGuid():N}.png"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        using (var pngStream = png.Open())
        {
            Span<byte> header = stackalloc byte[33]; pngStream.ReadExactly(header);
            if (!header[..8].SequenceEqual(PngSignature) || BinaryPrimitives.ReadInt32BigEndian(header[8..]) != 13 ||
                !header.Slice(12, 4).SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadInt32BigEndian(header[16..]) != m.Width ||
                BinaryPrimitives.ReadInt32BigEndian(header[20..]) != m.Height)
                throw new InvalidDataException(LanguageManager.Get("TppPngMismatch"));
            img.Write(header); uint crc = AddCrc(uint.MaxValue, header);
            byte[] buffer = new byte[65536]; long remaining = png.Length - header.Length;
            if (remaining < 0) throw new InvalidDataException(LanguageManager.Get("PngLength"));
            while (remaining != 0)
            {
                ct.ThrowIfCancellationRequested(); int count = (int)Math.Min(buffer.Length, remaining);
                var slice = buffer.AsSpan(0, count); pngStream.ReadExactly(slice); img.Write(slice); crc = AddCrc(crc, slice); remaining -= count;
            }
            if (~crc != png.Crc32 || pngStream.ReadByte() != -1) throw new InvalidDataException(LanguageManager.Get("PngChecksum"));
        }
        img.Position = 0;
        var frame = new PngBitmapDecoder(img, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames[0];
        if (frame.PixelWidth != m.Width || frame.PixelHeight != m.Height) throw new InvalidDataException(LanguageManager.Get("PngDimensions"));
        var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var result = PaintImage.Blank(m.Width, m.Height); var edit = new TileEdit(result); int side = PaintImage.Side;
        for (int ty = 0; ty <= (m.Height - 1) / side; ++ty)
        for (int tx = 0; tx <= (m.Width - 1) / side; ++tx)
        {
            ct.ThrowIfCancellationRequested(); int x = tx * side, y = ty * side;
            int w = Math.Min(side, m.Width - x), h = Math.Min(side, m.Height - y);
            var data = edit.Get(tx, ty); bgra.CopyPixels(new Int32Rect(x, y, w, h), data, side * 4, 0);
            for (int iy = 0; iy < h; ++iy)
            for (int ix = 0; ix < w; ++ix)
            {
                int i = iy * side + ix, c = data[i], a = (int)((uint)c >> 24);
                int Channel(int shift) => ((((c >> shift) & 255) * a + 255 * (255 - a) + 127) / 255) << shift;
                data[i] = a == 255 ? c & PaintImage.White : Channel(16) | Channel(8) | Channel(0);
            }
        }
        return edit.Commit(ct);
    }

    public static void Save(string path, PaintImage image, CancellationToken ct = default,
        Action<long, long?>? progress = null, bool overwrite = true, Action<Action>? commit = null) => AtomicFile.Write(path, file =>
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        using (var manifest = zip.CreateEntry("manifest.json").Open())
            JsonSerializer.Serialize(manifest, new Manifest(2, image.Width, image.Height, image.Background), Json);
        long done = 0;
        foreach (var (pos, tile) in image.Tiles)
        {
            ct.ThrowIfCancellationRequested();
            using var payload = zip.CreateEntry($"tiles/{pos.Y}/{pos.X}.rgb", CompressionLevel.Fastest).Open();
            payload.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(tile.Read().AsSpan()));
            progress?.Invoke(++done, image.Tiles.Count);
        }
    }, ct, overwrite, commit);

    public static (byte[] Bytes, int Width, int Height) Snapshot(PaintImage img, Crop area, int max, CancellationToken ct = default)
    {
        double factor = Math.Min(1d, max / (double)Math.Max(area.Width, area.Height));
        int width = Math.Max(1, (int)Math.Round(area.Width * factor)), height = Math.Max(1, (int)Math.Round(area.Height * factor));
        return (Png(img.Render(area, width, height, ct)), width, height);
    }
}
