using System.Globalization;
using System.IO;
using System.Resources;
using System.Windows.Markup;

namespace TANGERINE_Paint;

internal sealed record UiLanguage(string Code, string NativeName);

public static class LanguageManager
{
    private static readonly ResourceManager Resources = new("TANGERINE_Paint.Localization.UiStrings", typeof(LanguageManager).Assembly);
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private static readonly string PreferencePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TANGERINE-Paint", "language.txt");
    internal static IReadOnlyList<UiLanguage> Supported { get; } = Array.AsReadOnly<UiLanguage>([
        new("zh-CN", "简体中文"), new("zh-TW", "繁體中文（台灣）"), new("zh-HK", "繁體中文（香港）"),
        new("zh-MO", "繁體中文（澳門）"), new("en-US", "English (United States)")]);
    public static CultureInfo Culture { get; private set; } = English;
    internal static string? Preference { get; private set; }

    internal static void Initialize(string? preference, CultureInfo system)
    {
        Preference = Supported.Any(x => x.Code.Equals(preference, StringComparison.OrdinalIgnoreCase)) ? preference!.ToLowerInvariant() : null;
        Culture = Resolve(Preference, system);
        CultureInfo.DefaultThreadCurrentUICulture = Culture;
        CultureInfo.CurrentUICulture = Culture;
    }

    internal static CultureInfo Resolve(string? preference, CultureInfo system)
    {
        var explicitChoice = Supported.FirstOrDefault(x => x.Code.Equals(preference, StringComparison.OrdinalIgnoreCase));
        if (explicitChoice is not null) return CultureInfo.GetCultureInfo(explicitChoice.Code);
        for (var actual = system; actual.Name.Length != 0; actual = actual.Parent)
        {
            var match = Supported.FirstOrDefault(x => x.Code.Equals(actual.Name, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return CultureInfo.GetCultureInfo(match.Code);
            if (actual.Name.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return CultureInfo.GetCultureInfo("zh-TW");
            if (actual.Name is "zh" or "zh-Hans") return CultureInfo.GetCultureInfo("zh-CN");
        }
        return English;
    }

    internal static void InitializeFromSystem()
    {
        string? code = null;
        try { code = File.ReadAllText(PreferencePath).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Initialize(code, CultureInfo.CurrentUICulture);
    }

    // Save the next-startup selection; do not interrupt MCP work or discard the current canvas.
    internal static void SavePreference(string? code)
    {
        if (code is not null && !Supported.Any(x => x.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentOutOfRangeException(nameof(code));
        Directory.CreateDirectory(Path.GetDirectoryName(PreferencePath)!);
        AtomicFile.Write(PreferencePath, stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write(code ?? "system");
        });
        Preference = code?.ToLowerInvariant();
    }

    public static string Get(string key) => Resources.GetString(key, Culture) ?? Resources.GetString(key, English) ?? key;
    public static string Format(string key, params object?[] args) => string.Format(Culture, Get(key), args);
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocalizeExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => LanguageManager.Get(key);
}
