using System.Reflection;
using System.Windows.Media.Imaging;

namespace TANGERINE_Paint;

internal static class AppIdentity
{
    public const string Product = "TANGERINE Paint";
    public const string ProjectUrl = "https://github.com/xiaoxiaoSean/TANGERINE-Paint";
    public static string Version { get; } = ReadVersion();
    public static string DisplayVersion => "v" + Version;
    private static readonly Lazy<BitmapSource> Artwork = new(LoadLogo);
    public static BitmapSource Logo => Artwork.Value;

    private static string ReadVersion()
    {
        var assembly = typeof(AppIdentity).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
            ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
    private static BitmapSource LoadLogo()
    {
        var bitmap = new BitmapImage(new Uri("pack://application:,,,/TANGERINE-Paint;component/Assets/TPAINT.png", UriKind.Absolute));
        bitmap.Freeze();
        return bitmap;
    }
}
