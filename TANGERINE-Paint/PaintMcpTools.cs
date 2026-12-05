using ModelContextProtocol;
using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TANGERINE_Paint;

internal sealed record McpCanvas(PaintSession Session, long Generation)
{
    public SemaphoreSlim SnapshotSlot { get; } = new(1, 1);
}

[McpServerToolType]
internal sealed partial class PaintMcpTools(McpCanvas canvas)
{
    internal const string Instructions = "Read get_paint_guide first. Build the artwork, inspect a full canvas snapshot and detail crops, identify defects, revise, then inspect again. " +
        "Only finish when you judge the artwork ready; the current revision must have both full and detail snapshots before finish_paint_task. " +
        "Use get_canvas_state for dimensions and revision and get_operation_progress for live activity. Files can only be written to a user-authorized workspace. " +
        "Never reuse an old document ID or tool lease after switching projects or restarting.";
    private const string Document = "Current documentId from get_canvas_state; never reuse it after a project change.";
    private const string Lease = "Private lease returned by pick_up_tool. Do not print or share it.";
    private const string Point = "Integer canvas pixel coordinates {x,y}, origin top-left; x grows right, y grows down.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private PaintSession Session => canvas.Session;
    private static CallToolResult Result<T>(T value, byte[]? image = null, bool error = false)
    {
        var json = JsonSerializer.SerializeToElement(value, Json);
        var text = new TextContentBlock { Text = json.GetRawText() };
        return new() { IsError = error, StructuredContent = json, Content = image is null ? [text] : [text, ImageContentBlock.FromBytes(image, "image/png")] };
    }
    private static async Task<CallToolResult> Run(Func<Task<CallToolResult>> action)
    {
        try { return await action(); }
        catch (PaintError ex) { return Result(new { code = ex.Code, message = ex.Message }, error: true); }
    }
    private Task<CallToolResult> Ui<T>(Func<T> action, CancellationToken ct) => Run(async () => Result(await Session.OnUi(canvas.Generation, action, ct)));
    private Task<CallToolResult> Paint(Guid lease, ToolKind kind, PaintPoint[] points, CancellationToken ct, IProgress<ProgressNotificationValue> progress) =>
        Run(async () => Result(await Session.Draw(canvas.Generation, lease, kind, points, ct, progress)));

    private static object Catalog() => new
    {
        parameters = new Dictionary<string, string>
        {
            ["color"] = "#RRGGBB; default #25232B, case insensitive.",
            ["width"] = $"Integer diameter/line width 1..{Palette.MaxToolDiameter} canvas pixels, default per tool. The white cursor follows this width.",
            ["opacity"] = "0..1 source opacity/eraser strength, default per tool; watercolor and marker multiply it by their intrinsic transparency.",
            ["cursorDiameter"] = "Compatibility field (ignored as an input); the white cursor diameter follows tool width. The blue glow is visual only.",
            ["filled"] = "Boolean, default false; true fills the interior instead of outlining it.",
            ["tolerance"] = "Integer 0..255, default 0; maximum per-channel distance from the original seed color."
        },
        tools = Palette.All.Select(t => new { t.Id, t.Name, action = t.Kind switch
        {
            ToolKind.Brush => "draw_stroke", ToolKind.Shape => "draw_shape", _ => "fill_region"
        }, t.Effect, t.Example, parameters = Palette.Parameters(t), defaults = Palette.Defaults(t) })
    };

    [McpServerTool(Name = "get_paint_guide", ReadOnly = true, OpenWorld = false)]
    [Description("Read first. Detailed workflow, geometry, media/settings, file permissions, progress, mandatory visual review, error recovery and examples.")]
    public Task<CallToolResult> Guide(CancellationToken ct) => Ui(() => new
    {
        workflow = new[]
        {
            "Call get_canvas_state; use current documentId and dimensions. If a fresh document is needed, call new_project with a preset or explicit dimensions; never discard unsaved work.",
            "Call set_ai_status with a concise status in the user's language. The program controls the activity text after '|'.",
            "Call pick_up_tool with a tool ID and starting point. Save the returned lease privately. Only one tool can be held.",
            "Call configure_tool to change only the needed settings; omitted settings persist until put down. Each new tool starts with its own defaults.",
            "Call move_tool to reposition the white cursor without painting. Follow with draw_stroke, draw_shape or fill_region as shown in the catalog. Each drawing call uses the supplied points, not the previous cursor position.",
            "Await each operation. Successful paints report the new state and cursor position; revision changes only when pixels change. Use get_canvas_snapshot to inspect the result.",
            "Put down the tool before changing media. Before declaring completion, inspect the latest full and detail snapshots, correct defects and repeat, put down the tool, and call finish_paint_task. Save or export only as requested."
        },
        coordinates = "Canvas pixels are integer x=0..width-1, y=0..height-1, top-left origin. Window size and DPI do not change coordinates. The tool cursor is centered on its position; stroke tips are clipped at the canvas edge. Paths are connected in order, 1..2048 points; one point makes a dab.",
        snapshot = "Snapshot is PNG with no cursor; default maxEdge 1600, range 1..4096, never upscaled. Optional crop is {x,y,width,height}. Map a PNG pixel center to source by region.x+(u+0.5)*region.width/outputWidth and likewise for y, then floor. Revision identifies the captured image.",
        media = Catalog(),
        presets = CanvasPreset.All.Select(p => new { p.Id, p.Label, p.Width, p.Height }),
        uiLanguage = LanguageManager.Culture.Name,
        workspace = new { enabled = Session.Workspace.Enabled, overwriteAllowed = Session.Workspace.AllowOverwrite,
            instructions = "Use user-authorized workspace-relative paths only. Never supply absolute paths, dot segments, device names or links. Save an unbound project with a relativePath ending in .tpp; a bound project saves without that argument. Use save_project_as to change its destination. New-project requests never discard unsaved changes. Overwriting a different file requires both user setting and overwrite=true.",
            exportFormats = ImageExport.Formats.Select(f => new { format = f.Format.ToString().ToLowerInvariant(), f.Extensions }),
            exportDefaults = "Current pixel dimensions, 96 DPI, JPEG quality 92 and TIFF LZW. Export requires the current document revision and does not make the project clean." },
        progress = "Long calls can receive protocol progress when the client supplies a progress token. Alternatively call get_operation_progress concurrently; completed / total are work units for the current stage, not wall-clock estimates. Inspect state after disconnect before replaying.",
        localizedReview = LanguageManager.Get("ReviewInstruction"),
        review = new[] { "Look at the actual full PNG and at one or more meaningful crops; compare them against the user's brief.",
            "Check framing, recognizable subjects, silhouette, lighting, color, fine detail, seams and stray marks. Identify and repair what is wrong; repeat whole and detail reviews after every correction. Keep refining until you believe no meaningful defect remains.",
            "Never claim completion from command success or from generating a PNG without viewing it. If unable to see the image, report that visual review is unavailable; do not pretend to have inspected it. After review put down the tool and call finish_paint_task with the current revision and a short, specific review summary. Draft saves and exports are allowed before finishing." },
        deliveryExample = "new_project(preset=1080p_landscape) → paint in stages → get_canvas_snapshot(documentId) and a representative region → correct defects, then obtain both views again for the latest revision → put_down_tool(lease) → finish_paint_task(documentId,revision,reviewSummary) → save_project(documentId,relativePath=study.tpp) → export_image(documentId,revision,relativePath=study.png,format=png).",
        cityExample = "For a whole-city bird’s-eye view, check the main districts, coast and distant terrain in the full view. Zoom into multiple districts and check readable rooftop planes, facades and windows; check that major roads have actual widths, lane markings and intersections. If the result looks like a network of light points, add building volumes and road surfaces and inspect again.",
        errors = new Dictionary<string, string>
        {
            ["NO_DOCUMENT"] = "Ask the user to open or create a project.", ["DOCUMENT_CHANGED"] = "Read state, then use the new ID.",
            ["FILE_BUSY"] = "The user is managing a project. Wait, then read state.", ["DRAWING_BUSY"] = "Wait for the previous drawing call.",
            ["TOOL_HELD"] = "Wait for the holder to release it; the user can stop MCP to recover an abandoned lease.",
            ["INVALID_LEASE"] = "Read state and acquire a fresh lease only when the tool slot is free.",
            ["WRONG_TOOL"] = "Put down the current tool, then pick up one matching the drawing action.",
            ["INVALID_SETTINGS"] = "Read list_paint_tools and fix the parameters.", ["UNKNOWN_TOOL"] = "Use a listed tool ID.",
            ["INVALID_POINTS"] = "Supply 1..2048 stroke points.", ["OUT_OF_BOUNDS"] = "Use current dimensions to correct coordinates.",
            ["STROKE_TOO_LARGE"] = "Split the stroke into shorter successive requests; thick strokes cost more.",
            ["INVALID_CROP"] = "Use a crop fully inside the current canvas and maxEdge in range.",
            ["SNAPSHOT_BUSY"] = "Wait for the pending snapshot request before retrying.",
            ["INVALID_STATUS"] = "Use one line (max 120 characters), without the separator '|'.",
            ["DRAW_CANCELLED"] = "Nothing from this operation was committed; refresh state before retrying.",
            ["REVIEW_REQUIRED"] = "Inspect full and cropped views at the current painted revision before finishing.",
            ["REVISION_CHANGED"] = "Refresh canvas state, then review or export the current revision.",
            ["WORKSPACE_DISABLED"] = "Ask the user to authorize a directory in MCP Settings.",
            ["UNSAVED_CHANGES"] = "Save first or have the user explicitly discard.",
            ["FILE_EXISTS"] = "Choose a new filename or request an overwrite only if allowed by the user.",
            ["INVALID_WORKSPACE_PATH"] = "Use an ordinary relative path within the workspace; no directory traversal or links.",
            ["SERVER_STOPPED"] = "Ask the user to restart MCP, then reconnect. A lost response may follow a successful commit; inspect state before replaying."
        },
        examples = new[]
        {
            new { title = "House outline and fill", steps = "Assume at least 180x160 or scale coordinates. Use the current documentId as D. set_ai_status(D, 'Sketching a house'); pick_up_tool(D, pencil, (30,75)) → A; configure_tool(A,width=3); draw_stroke(A,[(30,75),(90,20),(150,75)]); put_down_tool(A). pick_up_tool(D,line,(35,75)) → B; configure_tool(B,color=#50382F,width=5); draw_shape(B,(35,75),(145,75)); draw_shape(B,(145,75),(145,135)); draw_shape(B,(145,135),(35,135)); draw_shape(B,(35,135),(35,75)); put_down_tool(B). pick_up_tool(D,bucket,(75,103)) → C; configure_tool(C,color=#F9C982,tolerance=0); fill_region(C,(75,103)); get_canvas_snapshot(D); put_down_tool(C)." },
            new { title = "Watercolor wash with oil highlight", steps = "Assume at least 180x160 or scale points and widths. set_ai_status(D,'Laying a watercolor wash'); pick_up_tool(D,watercolor,(42,58)) → A; configure_tool(A,color=#639FD4,width=64,opacity=.75); draw_stroke(A,[(42,58),(80,60),(132,66)]); configure_tool(A,color=#985DB2); draw_stroke(A,[(48,76),(95,81),(139,84)]); put_down_tool(A). pick_up_tool(D,oil_brush,(52,52)) → B; configure_tool(B,color=#FFF4CC,width=12); draw_stroke(B,[(52,52),(74,53),(92,54)]); get_canvas_snapshot(D,region={x:15,y:20,width:157,height:105}); put_down_tool(B); inspect the full image and crop again after any fixes, then call finish_paint_task." }
        }
    }, ct);

    [McpServerTool(Name = "list_paint_tools", ReadOnly = true, OpenWorld = false)]
    [Description("List drawing media, tool IDs, supported settings with defaults and ranges, and technique tips.")]
    public Task<CallToolResult> List(CancellationToken ct) => Ui(Catalog, ct);

    [McpServerTool(Name = "get_canvas_state", ReadOnly = true, OpenWorld = false)]
    [Description("Get documentId, canvas dimensions, pixel revision, dirty flag, status and held tool/settings. No lease is disclosed.")]
    public Task<CallToolResult> State(CancellationToken ct) => Ui(Session.GetState, ct);

    [McpServerTool(Name = "get_canvas_snapshot", ReadOnly = true, OpenWorld = false)]
    [Description("Return a PNG of committed pixels (never the tool cursor) plus source region, revision and output dimensions.")]
    public Task<CallToolResult> Snapshot([Description(Document)] Guid documentId, CancellationToken ct,
        [Description("Optional crop {x,y,width,height} wholly within the canvas.")] Crop? region = null,
        [Description("Longest output side, 1..4096 px. Defaults to 1600. Never upscales.")] int maxEdge = 1600) => Run(async () =>
    {
        if (!canvas.SnapshotSlot.Wait(0)) throw new PaintError("SNAPSHOT_BUSY", "Wait for the current snapshot to finish.");
        try
        {
            var s = await Session.OnUi(canvas.Generation, () => Session.Capture(documentId, region, maxEdge), ct);
            var png = await Task.Run(() => ProjectFile.Snapshot(s.Image, s.Region, s.MaxEdge, ct), ct);
            await Session.OnUi(canvas.Generation, () => { Session.SnapshotDelivered(s); return true; }, ct);
            return Result(new { s.DocumentId, s.Revision, sourceRegion = s.Region, outputWidth = png.Width, outputHeight = png.Height }, png.Bytes);
        }
        finally { canvas.SnapshotSlot.Release(); }
    });

    [McpServerTool(Name = "set_ai_status", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Set only the first half of the status bar. Empty text clears it. This does not change the project.")]
    public Task<CallToolResult> SetStatus([Description(Document)] Guid documentId,
        [Description("One line, up to 120 UTF-16 characters; no vertical bar or control characters.")] string text, CancellationToken ct) => Ui(() => Session.SetStatus(documentId, text), ct);

    [McpServerTool(Name = "pick_up_tool", Destructive = false, OpenWorld = false)]
    [Description("Acquire the only drawing-tool slot, show the white cursor at point, and return a lease. Does not paint.")]
    public Task<CallToolResult> Pick([Description(Document)] Guid documentId, [Description("Tool ID from list_paint_tools.")] string tool,
        [Description(Point)] PaintPoint point, CancellationToken ct) => Ui(() => { var v = Session.Pick(documentId, tool, point); return new { v.Lease, v.State }; }, ct);

    [McpServerTool(Name = "configure_tool", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Update only supplied settings of the held tool. Unsupported settings are rejected; consult list_paint_tools.")]
    public Task<CallToolResult> Configure([Description(Lease)] Guid lease, CancellationToken ct,
        [Description("Paint color #RRGGBB.")] string? color = null,
        [Description("Brush diameter or line width, 1..4096 canvas pixels. Also controls the white cursor diameter.")] int? width = null,
        [Description("Opacity or eraser strength, 0..1.")] double? opacity = null,
        [Description("Deprecated compatibility field; ignored. The white cursor follows the tool width.")] int? cursorDiameter = null,
        [Description("For rectangle or ellipse: true fills the interior.")] bool? filled = null,
        [Description("For bucket: max distance per RGB channel, 0..255.")] int? tolerance = null) =>
        Ui(() => Session.Configure(lease, color, width, opacity, cursorDiameter, filled, tolerance), ct);

    [McpServerTool(Name = "move_tool", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Move the white tool cursor without leaving a mark.")]
    public Task<CallToolResult> Move([Description(Lease)] Guid lease, [Description(Point)] PaintPoint point, CancellationToken ct) => Ui(() => Session.Move(lease, point), ct);

    [McpServerTool(Name = "put_down_tool", Destructive = false, OpenWorld = false)]
    [Description("Release the tool lease and hide its cursor. Call this when finished or before changing tools.")]
    public Task<CallToolResult> PutDown([Description(Lease)] Guid lease, CancellationToken ct) => Ui(() => Session.PutDown(lease), ct);

    [McpServerTool(Name = "draw_stroke", OpenWorld = false)]
    [Description("Paint with the held brush/eraser through the ordered points. One point makes a dab. Cursor ends at the last point.")]
    public Task<CallToolResult> Stroke([Description(Lease)] Guid lease,
        [Description("Array of 1..2048 integer canvas points {x,y}. Split lengthy paths over sequential calls.")] PaintPoint[] points, CancellationToken ct, IProgress<ProgressNotificationValue> progress) =>
        Paint(lease, ToolKind.Brush, points, ct, progress);

    [McpServerTool(Name = "draw_shape", OpenWorld = false)]
    [Description("Draw with held line, rectangle or ellipse. Rectangle and ellipse use opposite bounds, not center and radius.")]
    public Task<CallToolResult> Shape([Description(Lease)] Guid lease, [Description(Point)] PaintPoint from, [Description(Point)] PaintPoint to, CancellationToken ct, IProgress<ProgressNotificationValue> progress) =>
        Paint(lease, ToolKind.Shape, [from, to], ct, progress);

    [McpServerTool(Name = "fill_region", OpenWorld = false)]
    [Description("With bucket held, fill the matching four-connected region from the supplied seed point.")]
    public Task<CallToolResult> Fill([Description(Lease)] Guid lease, [Description(Point)] PaintPoint point, CancellationToken ct, IProgress<ProgressNotificationValue> progress) =>
        Paint(lease, ToolKind.Fill, [point], ct, progress);
}
