namespace TANGERINE_Paint;

internal sealed record CanvasPreset(string Id, string LabelKey, int Width, int Height)
{
    public string Label => LanguageManager.Get(LabelKey);
    public override string ToString() => $"{Label} · {Width} × {Height}";
    public static readonly CanvasPreset[] All =
    [
        new("1080p_landscape", "Preset1080Landscape", 1920, 1080), new("1080p_portrait", "Preset1080Portrait", 1080, 1920),
        new("4k_landscape", "Preset4K", 3840, 2160), new("8k_landscape", "Preset8K", 7680, 4320),
        new("16k_landscape", "Preset16K", 15360, 8640)
    ];
}
