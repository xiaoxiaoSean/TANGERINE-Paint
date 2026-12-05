using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TANGERINE_Paint;

internal enum ExportFormat { Png, Jpeg, Tiff, Bmp }
internal enum TiffCompression { Lzw, None }

internal sealed record ExportOptions(ExportFormat Format, int Width, int Height, int Dpi = 96,
    int Quality = 92, TiffCompression Compression = TiffCompression.Lzw);

internal sealed record ExportFormatInfo(ExportFormat Format, string LabelKey, string Extension, string[] Extensions)
{
    public string Label => LanguageManager.Get(LabelKey);
    public string Filter => $"{Label}|{string.Join(';', Extensions.Select(ext => "*" + ext))}";
    public bool Accepts(string filename) => Extensions.Contains(Path.GetExtension(filename), StringComparer.OrdinalIgnoreCase);
    public override string ToString() => Label;
}

internal static class ImageExport
{
    public static IReadOnlyList<ExportFormatInfo> Formats { get; } =
    [
        new(ExportFormat.Png, "FormatPng", ".png", [".png"]),
        new(ExportFormat.Jpeg, "FormatJpeg", ".jpg", [".jpg", ".jpeg"]),
        new(ExportFormat.Tiff, "FormatTiff", ".tif", [".tif", ".tiff"]),
        new(ExportFormat.Bmp, "FormatBmp", ".bmp", [".bmp"])
    ];
    public static ExportOptions Defaults(PaintImage image) => new(ExportFormat.Png, image.Width, image.Height);

    public static string? Validate(ExportOptions options)
    {
        if (!Raster.ValidSize(options.Width, options.Height))
            return LanguageManager.Get("PositiveSize");
        if (options.Width > (Array.MaxLength - 4) / 3) return LanguageManager.Get("ExportRowTooWide");
        if (options.Format == ExportFormat.Jpeg && Math.Max(options.Width, options.Height) > 65535) return LanguageManager.Get("JpegSizeLimit");
        if ((options.Format == ExportFormat.Bmp || options.Format == ExportFormat.Tiff && options.Compression == TiffCompression.None) &&
            (((long)options.Width * 3 + 3) & ~3L) * options.Height > uint.MaxValue - 65536)
            return LanguageManager.Get("ExportFileTooLarge");
        if (options.Dpi is < 1 or > 1200) return LanguageManager.Get("DpiRange");
        if (options.Format == ExportFormat.Jpeg && options.Quality is < 1 or > 100) return LanguageManager.Get("JpegQualityRange");
        if (options.Format == ExportFormat.Tiff && !Enum.IsDefined(options.Compression)) return LanguageManager.Get("InvalidTiffCompression");
        return Enum.IsDefined(options.Format) ? null : LanguageManager.Get("InvalidImageFormat");
    }

    public static void Save(string path, PaintImage image, ExportOptions options, CancellationToken ct = default,
        Action<long, long?>? progress = null, bool overwrite = true, Action<Action>? commit = null)
    {
        if (Validate(options) is { } error) throw new ArgumentException(error, nameof(options));
        if (!Formats.Single(f => f.Format == options.Format).Accepts(path))
            throw new ArgumentException(LanguageManager.Get("ImageExtensionMismatch"), nameof(path));
        AtomicFile.Write(path, output => WicRows.Encode(output, image, options, ct, progress), ct, overwrite, commit);
    }
}

internal static class AtomicFile
{
    public static void Write(string path, Action<Stream> write, CancellationToken ct = default, bool overwrite = true, Action<Action>? commit = null)
    {
        string destination = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".tangerine-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                created = true;
                write(file);
                file.Flush(flushToDisk: true);
            }
            void Publish() { ct.ThrowIfCancellationRequested(); File.Move(temp, destination, overwrite); }
            if (commit is null) Publish(); else commit(Publish);
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }
}
