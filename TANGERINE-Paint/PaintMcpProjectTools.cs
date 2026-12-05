using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TANGERINE_Paint;

internal sealed partial class PaintMcpTools
{
    [McpServerTool(Name = "new_project", OpenWorld = false)]
    [Description("Create a blank project. Will not discard unsaved changes. Provide one preset or both explicit dimensions.")]
    public Task<CallToolResult> NewProject(CancellationToken ct, IProgress<ProgressNotificationValue> progress,
        [Description("1080p_landscape, 1080p_portrait, 4k_landscape, 8k_landscape or 16k_landscape; omit for custom dimensions.")] string? preset = null,
        [Description("Custom positive canvas pixel width.")] int? width = null,
        [Description("Custom positive canvas pixel height.")] int? height = null) => Ui(() =>
    {
        if (preset is not null)
        {
            if (width is not null || height is not null) throw new PaintError("INVALID_SIZE", "Choose a preset or custom dimensions, not both.");
            var p = CanvasPreset.All.FirstOrDefault(p => p.Id == preset) ?? throw new PaintError("UNKNOWN_PRESET", "Read get_paint_guide for preset IDs.");
            return Session.NewProject(p.Width, p.Height, ct, progress);
        }
        return Session.NewProject(width ?? 0, height ?? 0, ct, progress);
    }, ct);

    [McpServerTool(Name = "save_project", OpenWorld = false)]
    [Description("Save the current TPP. On first save specify a .tpp workspace-relative path; after that omit it. Drafts may be saved before visual review.")]
    public Task<CallToolResult> SaveProject([Description(Document)] Guid documentId, CancellationToken ct, IProgress<ProgressNotificationValue> progress,
        string? relativePath = null, bool overwrite = false) => File("save_project", documentId, relativePath, overwrite, null, null, ct, progress);

    [McpServerTool(Name = "save_project_as", OpenWorld = false)]
    [Description("Save to a different .tpp workspace-relative path and bind the current project there. Replacing other files requires explicit permission.")]
    public Task<CallToolResult> SaveProjectAs([Description(Document)] Guid documentId,
        [Description("Existing subdirectory (optional) and .tpp filename relative to the workspace.")] string relativePath,
        CancellationToken ct, IProgress<ProgressNotificationValue> progress, bool overwrite = false) =>
        File("save_project_as", documentId, relativePath, overwrite, null, null, ct, progress);

    [McpServerTool(Name = "export_image", OpenWorld = false)]
    [Description("Export the specified committed revision to PNG, JPEG, TIFF or BMP. Does not save or change the TPP. Read get_paint_guide for defaults.")]
    public Task<CallToolResult> Export([Description(Document)] Guid documentId, [Description("Current revision from state or visual review.")] long revision,
        [Description("Output filename relative to the workspace. Extension must match format.")] string relativePath,
        [Description("png, jpg/jpeg, tif/tiff, bmp.")] string format, CancellationToken ct, IProgress<ProgressNotificationValue> progress,
        int? width = null, int? height = null, int dpi = 96, int quality = 92, string compression = "lzw", bool overwrite = false) => Run(async () =>
    {
        var f = format?.ToLowerInvariant() switch
        {
            "png" => ExportFormat.Png, "jpg" or "jpeg" => ExportFormat.Jpeg, "tif" or "tiff" => ExportFormat.Tiff, "bmp" => ExportFormat.Bmp,
            _ => throw new PaintError("INVALID_FORMAT", "Choose png, jpeg, tiff or bmp with a matching extension.")
        };
        var state = await Session.OnUi(canvas.Generation, Session.GetState, ct);
        if (state.DocumentId != documentId) throw new PaintError("DOCUMENT_CHANGED", "Read the current documentId.");
        if ((width is null) != (height is null)) throw new PaintError("INVALID_EXPORT_SETTINGS", "Supply both width and height or omit both for original dimensions.");
        var mode = compression switch { "lzw" => TiffCompression.Lzw, "none" => TiffCompression.None, _ => (TiffCompression)(-1) };
        var options = new ExportOptions(f, width ?? state.Width!.Value, height ?? state.Height!.Value, dpi, quality, mode);
        if (ImageExport.Validate(options) is { } error) throw new PaintError("INVALID_EXPORT_SETTINGS", error);
        if (string.IsNullOrEmpty(relativePath) || !ImageExport.Formats.Single(x => x.Format == f).Accepts(relativePath))
            throw new PaintError("INVALID_FORMAT", "The output extension must match the selected format.");
        return await File("export_image", documentId, relativePath, overwrite, revision, options, ct, progress);
    });

    [McpServerTool(Name = "get_operation_progress", ReadOnly = true, OpenWorld = false)]
    [Description("Poll current and recent operations; optionally supply a returned operation ID. Completed/total are phase work units, not ETA.")]
    public Task<CallToolResult> GetOperationProgress(CancellationToken ct, string? operationId = null) =>
        Ui(() => new { operations = Session.Progress(operationId) }, ct);

    [McpServerTool(Name = "finish_paint_task", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Finish only after viewing full and detail PNGs at the current revision, refining until satisfied, and putting down the tool. Does not save.")]
    public Task<CallToolResult> Finish([Description(Document)] Guid documentId, long revision,
        [Description("Short account of what you visually verified, any corrections and why the painting is ready.")] string reviewSummary, CancellationToken ct) =>
        Ui(() => Session.Finish(documentId, revision, reviewSummary), ct);

    private Task<CallToolResult> File(string kind, Guid id, string? path, bool overwrite, long? revision, ExportOptions? options,
        CancellationToken ct, IProgress<ProgressNotificationValue> progress) =>
        Run(async () => Result(await Session.FileOperation(canvas.Generation, kind, id, path, overwrite, revision, options, ct, progress)));
}
