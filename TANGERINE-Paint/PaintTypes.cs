using System.Text.Json.Serialization;

namespace TANGERINE_Paint;

public sealed record PaintPoint([property: JsonRequired] int X, [property: JsonRequired] int Y);
public sealed record Crop([property: JsonRequired] int X, [property: JsonRequired] int Y, [property: JsonRequired] int Width, [property: JsonRequired] int Height);
internal enum ToolKind { Brush, Shape, Fill }
internal sealed record ToolSpec(string Id, string NameKey, ToolKind Kind, string Effect, string Example, int Width, double Opacity)
{
    public string Name => LanguageManager.Get(NameKey);
}
internal sealed record Settings(string Color, int Width, double Opacity, int CursorDiameter, bool Filled, int Tolerance);
internal sealed class PaintError(string code, string message) : Exception(message) { public string Code => code; }

internal static class Palette
{
    public const int MaxToolDiameter = 4096;
    public static readonly ToolSpec[] All =
    [
        new("pencil", "ToolPencil", ToolKind.Brush, "Grainy graphite, fine broken marks; good for sketching and hatching.", "Use graphite #3A3531, width 3, and several short hatch strokes.", 3, .8),
        new("ink_pen", "ToolInkPen", ToolKind.Brush, "Smooth, solid ink with crisp edges; good for outlines and lettering.", "Use a dark 4 px pen along a contour once.", 4, 1),
        new("watercolor", "ToolWatercolor", ToolKind.Brush, "Translucent wash, soft bleed and a darker pigment rim; separate calls glaze over earlier washes.", "Lay a 70 px blue wash, then overlap it with a translucent purple wash.", 65, .7),
        new("oil_brush", "ToolOilBrush", ToolKind.Brush, "Opaque paint with streaks along the stroke and bright bristle ridges; good for thick highlights.", "Drag a 20 px warm white brush along the lit edge of a form.", 24, 1),
        new("marker", "ToolMarker", ToolKind.Brush, "Broad, flat chisel-tip mark; overlapping calls deepen the color.", "Try an 18 px yellow pass under a dark outline.", 20, .8),
        new("charcoal", "ToolCharcoal", ToolKind.Brush, "Rough granular deposits and soft edges; good for shading.", "Use width 32 and several passes to shade a corner.", 28, .85),
        new("eraser", "ToolEraser", ToolKind.Brush, "Blends painted pixels toward the white paper; full opacity clears the core.", "Use width 30 and opacity 1 to remove an unwanted mark.", 30, 1),
        new("line", "ToolLine", ToolKind.Shape, "Draws a straight line with rounded ends.", "Draw from one roof corner to the next.", 4, 1),
        new("rectangle", "ToolRectangle", ToolKind.Shape, "Draws a box bounded by opposite corners; optional solid fill.", "Set filled=true to block in a wall.", 4, 1),
        new("ellipse", "ToolEllipse", ToolKind.Shape, "Draws an ellipse within the box formed by opposite corners; optional solid fill.", "Set filled=true to add a sun.", 4, 1),
        new("bucket", "ToolBucket", ToolKind.Fill, "Fills four-connected pixels whose RGB channels are within tolerance of the seed color.", "Fill inside a closed ink outline; start with tolerance 0.", 1, 1)
    ];
    public static ToolSpec Find(string id) => All.FirstOrDefault(t => t.Id == id)
        ?? throw new PaintError("UNKNOWN_TOOL", "Use list_paint_tools and select a listed tool ID.");
    public static Settings Defaults(ToolSpec spec) => new("#25232B", spec.Width, spec.Opacity, spec.Width, false, 0);
    public static string[] Parameters(ToolSpec spec) => spec.Kind switch
    {
        ToolKind.Fill => ["color", "opacity", "tolerance"],
        ToolKind.Shape when spec.Id != "line" => ["color", "width", "opacity", "filled"],
        _ when spec.Id == "eraser" => ["width", "opacity"],
        _ => ["color", "width", "opacity"]
    };
}
