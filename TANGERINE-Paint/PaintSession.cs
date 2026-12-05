using ModelContextProtocol;
using System.Windows.Threading;

namespace TANGERINE_Paint;

internal sealed class PaintSession(Dispatcher ui)
{
    internal sealed record HeldTool(ToolSpec Spec, Guid Token, PaintPoint Point, Settings Settings);
    internal sealed record CanvasState(Guid? DocumentId, int? Width, int? Height, long? Revision, bool Dirty,
        string AiStatus, string Activity, bool ServerRunning, bool FileBusy, string? Tool, PaintPoint? Position, Settings? Settings, string TaskStatus, bool WholeReviewed, bool DetailReviewed);
    internal sealed record SnapshotInfo(PaintImage Image, Guid DocumentId, long Revision, Crop Region, int MaxEdge);

    public event Action? Changed;
    public PaintImage? Image { get; private set; }
    public string? Path { get; private set; }
    public HeldTool? Held { get; private set; }
    public string AiStatus { get; private set; } = "";
    public bool Dirty { get; private set; }
    public bool FileBusy { get; private set; }
    public bool ServerRunning { get; private set; }
    public bool Drawing => _edit is not null;
    private Guid? _document;
    private long _revision, _server;
    private PaintOperation? _edit, _file;
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, PaintOperation> _operations = new();
    private long _whole = -1, _detail = -1, _finished = -1;
    public WorkspaceAccess Workspace { get; set; } = new();
    private string TaskStatus => Image is null ? "not_started" : _finished == _revision ? "finished" : _revision > 0 ? "in_progress" : "not_started";
    private string? ProgressText()
    {
        var work = _file ?? _edit;
        if (work is null || work.State.Status != "running") return null;
        var p = work.State;
        string kind = p.Kind switch { "new_project" => LanguageManager.Get("ActivityCreating"), "save_project" or "save_project_as" => LanguageManager.Get("ActivitySaving"), "export_image" => LanguageManager.Get("ActivityExporting"), _ => Held is null ? LanguageManager.Get("ActivityDrawing") : LanguageManager.Format("ActivityDrawingWith", Held.Spec.Name) };
        string stage = p.Stage switch { "prepare" => " · " + LanguageManager.Get("StagePrepare"), "tiles" => " · " + LanguageManager.Get("StageTiles"), "pixels" => " · " + LanguageManager.Get("StagePixels"), "encode" => " · " + LanguageManager.Get("StageEncode"), "write" => " · " + LanguageManager.Get("StageWrite"), "commit" => " · " + LanguageManager.Get("StageCommit"), _ => "" };
        return kind + stage + (p.Total is > 0 && p.Completed is long done ? $" {done * 100d / p.Total.Value:0}%" : "");
    }
    public OperationProgress[] Progress(string? id) => id is null ? _order.Reverse().Select(x => _operations[x].State).ToArray() :
        _operations.TryGetValue(id, out var op) ? [op.State] : throw new PaintError("UNKNOWN_OPERATION", "Refresh the operation list; older entries expire.");
    private PaintOperation Begin(string kind, CancellationToken request, IProgress<ProgressNotificationValue>? client)
    {
        var op = new PaintOperation(kind, request, () =>
        {
            if (ui.CheckAccess()) Changed?.Invoke();
            else if (!ui.HasShutdownStarted) ui.BeginInvoke(DispatcherPriority.Background, () => Changed?.Invoke());
        }, client);
        var id = op.State.OperationId;
        _operations.Add(id, op); _order.Enqueue(id);
        while (_order.Count > 24) _operations.Remove(_order.Dequeue());
        return op;
    }
    public string Activity => !ServerRunning ? LanguageManager.Get("McpStopped") : ProgressText() is { } progress ? progress : FileBusy ? LanguageManager.Get("ActivityProjectFile") : Image is null ? LanguageManager.Get("NoCanvas") :
        Held is null ? (_finished == _revision ? LanguageManager.Get("ActivityFinished") : LanguageManager.Get("ActivityNoTool")) : Drawing ? LanguageManager.Format("ActivityDrawingWith", Held.Spec.Name) : LanguageManager.Format("ActivityUsingTool", Held.Spec.Name);

    public void Replace(PaintImage? image, string? path)
    {
        CancelEdit();
        Image = image; Path = path; Dirty = false; _revision = 0;
        _document = image is null ? null : Guid.NewGuid();
        Held = null; AiStatus = ""; _whole = _detail = _finished = -1;
        Changed?.Invoke();
    }

    public void Saved(string path) { Path = path; Dirty = false; Changed?.Invoke(); }
    public void SetFileBusy(bool value)
    {
        FileBusy = value;
        if (value) CancelEdit();
        Changed?.Invoke();
    }
    public void ServerStarted(long generation) { _server = generation; ServerRunning = true; if (_finished != _revision) _whole = _detail = -1; _order.Clear(); _operations.Clear(); Changed?.Invoke(); }
    public void ServerStopped() { ServerRunning = false; CancelEdit(); _file?.Cancel(); Held = null; AiStatus = ""; Changed?.Invoke(); }
    private void CancelEdit() { var edit = _edit; _edit = null; edit?.Cancel(); }

    private void CheckServer(long g)
    {
        if (!ServerRunning || _server != g) throw new PaintError("SERVER_STOPPED", "Reconnect after the user starts MCP again.");
    }
    private PaintImage CheckDocument(Guid? id = null)
    {
        if (FileBusy) throw new PaintError("FILE_BUSY", "Wait for the file operation and call get_canvas_state again.");
        if (Image is null) throw new PaintError("NO_DOCUMENT", "Ask the user to create or open a project.");
        if (id is not null && id != _document) throw new PaintError("DOCUMENT_CHANGED", "Call get_canvas_state and use the current documentId.");
        return Image;
    }
    private HeldTool CheckTool(Guid token, ToolKind? kind = null)
    {
        CheckDocument();
        var held = Held;
        if (held is null || held.Token != token) throw new PaintError("INVALID_LEASE", "Check canvas state and call pick_up_tool when the tool slot is free.");
        if (Drawing) throw new PaintError("DRAWING_BUSY", "Wait for the current drawing call to finish before calling again.");
        if (kind != null && held.Spec.Kind != kind) throw new PaintError("WRONG_TOOL", "Use list_paint_tools; put down this tool and pick up one matching the command.");
        return held;
    }
    private static void CheckPoint(PaintImage img, PaintPoint? p)
    {
        if (p is null || p.X < 0 || p.Y < 0 || p.X >= img.Width || p.Y >= img.Height)
            throw new PaintError("OUT_OF_BOUNDS", $"Use x=0..{img.Width - 1} and y=0..{img.Height - 1}.");
    }

    private CanvasState State() => new(_document, Image?.Width, Image?.Height, Image is null ? null : _revision, Dirty, AiStatus,
        Activity, ServerRunning, FileBusy, Held?.Spec.Id, Held?.Point, Held?.Settings, TaskStatus, _whole == _revision, _detail == _revision);

    public Task<T> OnUi<T>(long generation, Func<T> action, CancellationToken ct) => ui.InvokeAsync(() =>
    {
        ct.ThrowIfCancellationRequested();
        CheckServer(generation);
        return action();
    }, DispatcherPriority.Background, ct).Task;

    public CanvasState GetState() => State();
    public CanvasState SetStatus(Guid documentId, string text)
    {
        CheckDocument(documentId);
        if (text is null || text.Length > 120 || text.Any(c => char.IsControl(c) || c is '|' or '\u2028' or '\u2029'))
            throw new PaintError("INVALID_STATUS", "Use up to 120 UTF-16 characters on one line; do not include '|'.");
        AiStatus = text; Changed?.Invoke(); return State();
    }
    public (Guid Lease, CanvasState State) Pick(Guid documentId, string tool, PaintPoint point)
    {
        var img = CheckDocument(documentId);
        if (Held is not null) throw new PaintError("TOOL_HELD", "Wait for the holder to put_down_tool; the user can stop MCP to release an abandoned tool.");
        CheckPoint(img, point);
        var spec = Palette.Find(tool);
        Held = new(spec, Guid.NewGuid(), point, Palette.Defaults(spec));
        Changed?.Invoke(); return (Held.Token, State());
    }
    public CanvasState Configure(Guid lease, string? color, int? width, double? opacity, int? cursorDiameter, bool? filled, int? tolerance)
    {
        var held = CheckTool(lease);
        var allowed = Palette.Parameters(held.Spec);
        if (color is not null && (!allowed.Contains("color") || !Raster.ValidColor(color)) ||
            width is not null && (!allowed.Contains("width") || width is < 1 or > Palette.MaxToolDiameter) ||
            opacity is not null && (!double.IsFinite(opacity.Value) || opacity is < 0 or > 1) ||
            filled is not null && !allowed.Contains("filled") ||
            tolerance is not null && (!allowed.Contains("tolerance") || tolerance is < 0 or > 255))
            throw new PaintError("INVALID_SETTINGS", "Use the selected tool's supported settings and ranges from list_paint_tools.");
        var s = held.Settings;
        // Keep the legacy cursorDiameter input decodable, but the cursor now always tracks the actual tool width.
        int diameter = width ?? s.Width;
        Held = held with { Settings = new(color ?? s.Color, diameter, opacity ?? s.Opacity, diameter, filled ?? s.Filled, tolerance ?? s.Tolerance) };
        Changed?.Invoke(); return State();
    }
    public CanvasState Move(Guid lease, PaintPoint point)
    {
        var held = CheckTool(lease); CheckPoint(Image!, point);
        Held = held with { Point = point }; Changed?.Invoke(); return State();
    }
    public CanvasState PutDown(Guid lease)
    {
        CheckTool(lease); Held = null; Changed?.Invoke(); return State();
    }
    public SnapshotInfo Capture(Guid documentId, Crop? region, int maxEdge)
    {
        var img = CheckDocument(documentId);
        var r = region ?? new(0, 0, img.Width, img.Height);
        if (maxEdge is < 1 or > 4096 || r.X < 0 || r.Y < 0 || r.Width < 1 || r.Height < 1 || (long)r.X + r.Width > img.Width || (long)r.Y + r.Height > img.Height)
            throw new PaintError("INVALID_CROP", "Use a positive crop entirely within the image and maxEdge=1..4096.");
        return new(img, _document!.Value, _revision, r, maxEdge);
    }

    public void SnapshotDelivered(SnapshotInfo s)
    {
        if (s.DocumentId != _document || s.Revision != _revision) return;
        if (s.Region == new Crop(0, 0, s.Image.Width, s.Image.Height)) _whole = s.Revision;
        else _detail = s.Revision;
    }
    public CanvasState Finish(Guid id, long revision, string review)
    {
        CheckDocument(id);
        if (revision != _revision) throw new PaintError("REVISION_CHANGED", "Review the current revision again.");
        if (Held is not null || Drawing) throw new PaintError("TOOL_HELD", "Finish painting and put down the tool first.");
        if (_revision == 0 || _whole != revision || (Image!.Width > 1 || Image.Height > 1) && _detail != revision)
            throw new PaintError("REVIEW_REQUIRED", "Inspect a full PNG and a smaller detail crop of the current painted revision. Correct defects and review again before finishing.");
        if (string.IsNullOrWhiteSpace(review) || review.Length > 1500)
            throw new PaintError("INVALID_REVIEW", "Provide a short review (1–1500 characters) of the artwork and why it is ready.");
        _finished = revision; Changed?.Invoke(); return State();
    }

    public object NewProject(int width, int height, CancellationToken ct, IProgress<ProgressNotificationValue>? client)
    {
        if (FileBusy || Drawing) throw new PaintError("OPERATION_BUSY", "Wait for the active operation before creating a project.");
        if (Dirty) throw new PaintError("UNSAVED_CHANGES", "Save the current project or ask the user to discard it; never silently discard changes.");
        if (!Raster.ValidSize(width, height)) throw new PaintError("INVALID_SIZE", "Provide positive integer width and height.");
        var op = Begin("new_project", ct, client);
        try
        {
            op.Update("prepare", 0, 1, force: true); op.Token.ThrowIfCancellationRequested();
            Replace(PaintImage.Blank(width, height), null);
            op.Update("commit", 1, 1, force: true); op.End("completed");
            return new { operation = op.State, state = State() };
        }
        catch (OperationCanceledException) { op.End("cancelled"); throw; }
    }

    public async Task<object> FileOperation(long generation, string kind, Guid documentId, string? relativePath,
        bool overwrite, long? revision, ExportOptions? options, CancellationToken request, IProgress<ProgressNotificationValue>? client)
    {
        var work = await OnUi(generation, () =>
        {
            var image = CheckDocument(documentId);
            if (!Workspace.Enabled) throw new PaintError("WORKSPACE_DISABLED", "Ask the user to authorize a workspace in MCP settings.");
            if (Drawing) throw new PaintError("DRAWING_BUSY", "Wait for the current drawing call, or retry with the latest committed revision.");
            if (revision != null && revision != _revision) throw new PaintError("REVISION_CHANGED", "Read get_canvas_state and use the committed revision you intend to export.");
            bool boundSave = kind == "save_project" && Path is not null;
            if (boundSave && relativePath is not null) throw new PaintError("USE_SAVE_AS", "Omit relativePath for a bound project or call save_project_as.");
            var relative = boundSave ? Workspace.Relative(Path!) : relativePath;
            if (string.IsNullOrWhiteSpace(relative)) throw new PaintError("PATH_REQUIRED", "Provide a filename relative to the user-authorized workspace.");
            if (options is null && !string.Equals(System.IO.Path.GetExtension(relative), ".tpp", StringComparison.OrdinalIgnoreCase))
                throw new PaintError("INVALID_FORMAT", "Use the .tpp extension for project files.");
            if (!boundSave && overwrite && !Workspace.AllowOverwrite) throw new PaintError("OVERWRITE_DISABLED", "Use another filename or ask the user to authorize overwrites.");
            var op = _file = Begin(kind, request, client);
            var access = Workspace; SetFileBusy(true);
            return (image, relative, mayReplace: boundSave || overwrite, op, access, savedRevision: _revision);
        }, request).ConfigureAwait(false);
        var (image, relative, mayReplace, job, workspace, savedRevision) = work;
        try
        {
            var path = await Task.Run(() =>
            {
                using var target = workspace.Resolve(relative);
                if (!mayReplace && System.IO.File.Exists(target.Path)) throw new PaintError("FILE_EXISTS", "Choose another filename or request an authorized overwrite.");
                void Commit(Action publish) => job.Commit(() => { job.Phase("commit"); target.CheckTarget(); publish(); });
                if (options is null) ProjectFile.Save(target.Path, image, job.Token, (n, t) => job.Update("write", n, t), mayReplace, Commit);
                else ImageExport.Save(target.Path, image, options, job.Token, (n, t) => job.Update("encode", n, t), mayReplace, Commit);
                return target.Path;
            }, job.Token).ConfigureAwait(false);
            // Rename is the commit point; reconcile even if the client disappeared or the server stopped.
            return await ui.InvokeAsync(() =>
            {
                if (options is null && _document == documentId && _revision == savedRevision) Saved(path);
                if (_file == job) { _file = null; SetFileBusy(false); }
                job.End("completed"); return (object)new { relativePath = relative, revision = savedRevision, operation = job.State, state = State() };
            }).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { job.End("cancelled"); throw new PaintError("OPERATION_CANCELLED", "The file operation was cancelled before replacement."); }
        catch (PaintError ex) { job.End("failed", ex.Code); throw; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OutOfMemoryException or OverflowException)
        {
            job.End("failed", "FILE_OPERATION_FAILED");
            throw new PaintError("FILE_OPERATION_FAILED", options is null ? "Cannot write the project; verify the destination exists, is writable and has free space." :
                "Cannot encode or write this image. Check the format's size limits, destination access and available space.");
        }
        finally
        {
            if (!ui.HasShutdownStarted) await ui.InvokeAsync(() => { if (_file == job) { _file = null; SetFileBusy(false); } }).Task.ConfigureAwait(false);
        }
    }

    public async Task<CanvasState> Draw(long generation, Guid lease, ToolKind kind, PaintPoint[]? points, CancellationToken request,
        IProgress<ProgressNotificationValue>? client = null)
    {
        var work = await OnUi(generation, () =>
        {
            var tool = CheckTool(lease, kind); var img = Image!;
            if (points is null || points.Length < 1 || points.Length > 2048)
                throw new PaintError("INVALID_POINTS", "Provide 1..2048 points; split long paths across sequential calls.");
            foreach (var p in points) CheckPoint(img, p);
            _edit = Begin("draw", request, client); Changed?.Invoke();
            return (tool, img, edit: _edit);
        }, request).ConfigureAwait(false);
        try
        {
            var ready = await Task.Run(() => Raster.Draw(work.img, work.tool.Spec, work.tool.Settings, points!, work.edit.Token,
                (n, t) => work.edit.Update(t is null ? "pixels" : "tiles", n, t)), work.edit.Token).ConfigureAwait(false);
            return await OnUi(generation, () =>
            {
                if (_edit != work.edit || Held?.Token != lease || work.edit.Token.IsCancellationRequested)
                    throw new PaintError("DRAW_CANCELLED", "The drawing was not committed. Read the current canvas state before retrying.");
                if (!ReferenceEquals(ready, work.img)) { Image = ready; _revision++; Dirty = true; }
                Held = work.tool with { Point = points![^1] };
                _edit = null; work.edit.End("completed"); Changed?.Invoke(); return State();
            }, request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { work.edit.End("cancelled"); throw new PaintError("DRAW_CANCELLED", "The project or server interrupted this operation. Refresh the canvas state."); }
        catch (PaintError ex) { work.edit.End(ex.Code == "SERVER_STOPPED" ? "cancelled" : "failed", ex.Code); throw; }
        catch (Exception ex) when (ex is System.IO.IOException or OutOfMemoryException or UnauthorizedAccessException)
        { work.edit.End("failed", "CANVAS_RESOURCE_LIMIT"); throw new PaintError("CANVAS_RESOURCE_LIMIT", "There was not enough accessible memory or disk space to commit the operation."); }
        finally
        {
            if (!ui.HasShutdownStarted)
                await ui.InvokeAsync(() => { if (_edit == work.edit) { _edit = null; Changed?.Invoke(); } }, DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
    }
}
