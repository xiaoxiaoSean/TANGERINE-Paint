using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TANGERINE_Paint;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int result = 1;
        dispatcher.InvokeAsync(async () =>
        {
            try { await Run(); result = 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        });
        Dispatcher.Run();
        return result;
    }

    private static void TestLocalization()
    {
        var resources = new System.Resources.ResourceManager("TANGERINE_Paint.Localization.UiStrings", typeof(LanguageManager).Assembly);
        static HashSet<string> Keys(System.Resources.ResourceSet set) => set.Cast<System.Collections.DictionaryEntry>()
            .Select(e => (string)e.Key).ToHashSet(StringComparer.Ordinal);
        var expected = Keys(resources.GetResourceSet(CultureInfo.InvariantCulture, true, false)!);
        Check(LanguageManager.Supported.Count == 5 && expected.Count >= 140, "five supported locales have a complete UI baseline");
        foreach (var language in LanguageManager.Supported)
        {
            var culture = CultureInfo.GetCultureInfo(language.Code);
            var set = resources.GetResourceSet(culture, true, false) ?? throw new InvalidOperationException("Missing satellite: " + language.Code);
            Check(Keys(set).SetEquals(expected), "exact satellite resource coverage: " + language.Code);
            foreach (var key in expected)
            {
                var english = resources.GetString(key, CultureInfo.InvariantCulture)!;
                var translation = set.GetString(key)!;
                Check(!string.IsNullOrWhiteSpace(translation) &&
                    CompositeFormatArity(english) == CompositeFormatArity(translation), "nonempty matching format placeholders: " + language.Code + "/" + key);
            }
            LanguageManager.Initialize(language.Code, CultureInfo.GetCultureInfo("ja-JP"));
            var window = new MainWindow();
            var menu = (System.Windows.Controls.MenuItem)window.FindName("LanguageMenu");
            var button = (System.Windows.Controls.Button)window.FindName("StopButton");
            var aboutMenu = (System.Windows.Controls.MenuItem)window.FindName("AboutItem");
            var about = new AboutWindow();
            Check(Equals(aboutMenu.Header, about.Title) && about.Title == set.GetString("About") && ReferenceEquals(window.Icon, about.Icon),
                "localized About menu and shared logo: " + language.Code);
            var version = (System.Windows.Controls.TextBlock)about.FindName("VersionText");
            var projectLink = (System.Windows.Documents.Hyperlink)about.FindName("ProjectLink");
            Check(version.Text.Contains(AppIdentity.DisplayVersion, StringComparison.Ordinal) && projectLink.NavigateUri.AbsoluteUri == AppIdentity.ProjectUrl,
                "about displays the build version and correct project link");
            static System.Windows.Media.Color ColorOf(System.Windows.Media.Brush brush) => ((System.Windows.Media.SolidColorBrush)brush).Color;
            button.ApplyTemplate();
            Check(ColorOf(window.Background) == System.Windows.Media.Colors.Black && ColorOf(button.Foreground) == System.Windows.Media.Colors.Gray,
                "black main-window background and grey disabled menu action");
            button.IsEnabled = true;
            Check(ColorOf(button.Foreground) == System.Windows.Media.Colors.White, "enabled menu action uses white text");
            Check(menu.Items.Count == 7 && Equals(menu.Header, set.GetString("Language")) && Equals(button.Content, set.GetString("StopMcp")), "localized main-window markup: " + language.Code);
            Check(new CanvasSizeWindow().Title == set.GetString("NewProject") &&
                new ImageExportWindow(PaintImage.Blank(20, 20)).Title == set.GetString("ExportImage"), "localized dialog titles: " + language.Code);
            Check(Palette.Find("pencil").Name == set.GetString("ToolPencil") && CanvasPreset.All[0].Label == set.GetString("Preset1080Landscape"), "localized labels; unchanged tool and preset IDs");
        }
        Check(LanguageManager.Resolve(null, CultureInfo.GetCultureInfo("zh-SG")).Name == "zh-CN" &&
            LanguageManager.Resolve("invalid", CultureInfo.GetCultureInfo("zh-MO")).Name == "zh-MO" &&
            LanguageManager.Resolve(null, CultureInfo.GetCultureInfo("fr-FR")).Name == "en-US", "system Chinese variants and English fallback");
        LanguageManager.Initialize("zh-CN", CultureInfo.GetCultureInfo("en-US"));
        Console.WriteLine("PASS all five locale resources, matching format arguments, localized WPF and culture fallbacks");
        static int CompositeFormatArity(string s) => System.Text.CompositeFormat.Parse(s).MinimumArgumentCount;
    }

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException("FAILED: " + label);
    }
    private static Dictionary<string, object?> Args(params (string name, object? value)[] entries) => entries.ToDictionary(e => e.name, e => e.value);
    private static JsonElement Data(CallToolResult result) => result.StructuredContent ?? throw new InvalidOperationException("Missing structured content: " + result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
    private static async Task<CallToolResult> Call(McpClient client, string name, params (string name, object? value)[] entries)
    {
        var result = await client.CallToolAsync(name, Args(entries));
        Check(result.IsError != true, name + " " + result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        return result;
    }
    private static async Task Err(McpClient client, string name, string code, params (string name, object? value)[] entries)
    {
        var result = await client.CallToolAsync(name, Args(entries));
        Check(result.IsError == true && Data(result).GetProperty("code").GetString() == code, name + " error " + code);
    }
    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    private static Task<McpClient> Connect(int port, string version) => McpClient.CreateAsync(new HttpClientTransport(new()
    {
        Endpoint = new Uri(McpHost.Address(port)), TransportMode = HttpTransportMode.StreamableHttp
    }), new() { ProtocolVersion = version });

    private static void TestRasterAndFile()
    {
        const int w = 160, h = 122;
        var stroke = new[] { new PaintPoint(25, 45), new PaintPoint(130, 53), new PaintPoint(106, 74) };
        int[] empty = Raster.Blank(w, h);
        var hashes = new HashSet<string>();
        foreach (var spec in Palette.All.Where(t => t.Kind == ToolKind.Brush && t.Id != "eraser"))
        {
            var settings = Palette.Defaults(spec) with { Width = 30, Color = "#3456AE", Opacity = 1 };
            var first = Raster.Draw(empty, w, h, spec, settings, stroke, default);
            var second = Raster.Draw(empty, w, h, spec, settings, stroke, default);
            Check(first.SequenceEqual(second) && !first.SequenceEqual(empty), spec.Id + " draws deterministically");
            Check(hashes.Add(Convert.ToHexString(SHA256.HashData(ProjectFile.Png(PaintImage.Create(w, h, first).Preview)))), spec.Id + " unique PNG");
        }
        var water = Palette.Find("watercolor");
        var wash = Palette.Defaults(water) with { Width = 30 };
        var single = Raster.Draw(empty, w, h, water, wash, stroke, default);
        var doubleWash = Raster.Draw(single, w, h, water, wash, stroke, default);
        Check(doubleWash[45 * w + 25] < single[45 * w + 25], "watercolor glazing darkens previous pixels");
        var eraser = Palette.Find("eraser");
        var erased = Raster.Draw(doubleWash, w, h, eraser, Palette.Defaults(eraser) with { Width = 60 }, stroke, default);
        Check(erased.SequenceEqual(empty), "eraser clears to white");
        var box = Palette.Find("rectangle"); var bucket = Palette.Find("bucket");
        var border = Raster.Draw(empty, w, h, box, Palette.Defaults(box), [new(20, 20), new(100, 90)], default);
        var fill = Raster.Draw(border, w, h, bucket, Palette.Defaults(bucket) with { Color = "#DF7741" }, [new(50, 50)], default);
        Check(fill[50 * w + 50] == 0xDF7741 && fill[8 * w + 8] == 0xFFFFFF && fill[20 * w + 50] == border[20 * w + 50], "bucket bounded by rectangular outline");
        var ellipse = Palette.Find("ellipse");
        var shape = Raster.Draw(fill, w, h, ellipse, Palette.Defaults(ellipse) with { Filled = true }, [new(105, 30), new(150, 70)], default);
        Check(shape[50 * w + 126] != empty[50 * w + 126] && shape[31 * w + 106] == empty[31 * w + 106], "filled ellipse is not its bounding box");
        var tiled = PaintImage.Blank(1035, 525);
        var rectangle = Palette.Find("rectangle");
        tiled = Raster.Draw(tiled, rectangle, Palette.Defaults(rectangle), [new(470, 480), new(570, 520)], default);
        var filled = Raster.Draw(tiled, bucket, Palette.Defaults(bucket) with { Color = "#314159" }, [new(500, 500)], default);
        Check(filled.Read(550, 514) == 0x314159 && filled.Read(440, 510) == PaintImage.White && tiled.Read(550, 514) == PaintImage.White,
            "bucket crosses tile edges but not a closed border; old revision is immutable");
        Check(Raster.ValidSize(15360, 8640) && Raster.ValidSize(int.MaxValue, 1024) && !Raster.ValidSize(0, 100), "size limits");
        var dir = Directory.CreateTempSubdirectory("tangerine-smoke-");
        string a = Path.Combine(dir.FullName, "a.tpp"), b = Path.Combine(dir.FullName, "b.tpp");
        try
        {
            ProjectFile.Save(a, PaintImage.Create(w, h, fill));
            ProjectFile.Save(b, PaintImage.Create(w, h, shape));
            var reopened = ProjectFile.Open(a);
            Check(reopened.Width == w && reopened.Height == h && reopened.Pixels.SequenceEqual(fill), "TPP round trip");
            ProjectFile.Save(a, PaintImage.Create(w, h, shape));
            Check(ProjectFile.Open(a).Pixels.SequenceEqual(ProjectFile.Open(b).Pixels), "overwrite and save-as produce expected pixels");
            using (File.Open(a, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool failed = false;
                try { ProjectFile.Save(a, PaintImage.Create(w, h, fill)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                Check(failed && ProjectFile.Open(a).Pixels.SequenceEqual(shape), "failed replace preserves existing project");
                Check(Directory.EnumerateFiles(dir.FullName, "*.tmp").Count() == 0, "no temp file leaked on save failure");
            }
            using (var file = File.Create(b))
            using (var archive = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var manifest = archive.CreateEntry("manifest.json").Open()) JsonSerializer.Serialize(manifest, new { version = 1, width = w, height = h });
                using var png = archive.CreateEntry("canvas.png").Open(); png.Write(ProjectFile.Png(PaintImage.Create(w, h, shape).Preview));
            }
            Check(ProjectFile.Open(b).Pixels.SequenceEqual(shape), "old PNG-backed TPP v1 still opens");
            File.WriteAllText(b, "broken");
            try { ProjectFile.Open(b); throw new InvalidOperationException("Corrupt TPP accepted"); }
            catch (InvalidDataException) { }
        }
        finally { File.Delete(a); File.Delete(b); dir.Delete(); }
        Console.WriteLine("PASS raster media, deterministic output, shapes/fill, eraser and TPP round trips/failure handling");
    }

    private static async Task TestImageExport()
    {
        const int w = 81, h = 53;
        var pixels = Enumerable.Range(0, w * h).Select(i => (i * 108167) & 0xFFFFFF).ToArray();
        var image = PaintImage.Create(w, h, pixels);
        var defaults = ImageExport.Defaults(image);
        Check(defaults == new ExportOptions(ExportFormat.Png, w, h, 96, 92, TiffCompression.Lzw), "export defaults use canvas dimensions and PNG");
        Check(ImageExport.Validate(defaults with { Width = 0 }) is not null && ImageExport.Validate(defaults with { Dpi = 1201 }) is not null &&
              ImageExport.Validate(defaults with { Format = ExportFormat.Jpeg, Quality = 0 }) is not null &&
              ImageExport.Validate(defaults with { Format = ExportFormat.Tiff, Compression = (TiffCompression)4 }) is not null,
              "out-of-range export settings rejected");
        var dir = Directory.CreateTempSubdirectory("tangerine-export-");
        try
        {
            var images = new (string Ext, ExportOptions Options, byte[] Signature, Type Decoder)[]
            {
                (".png", defaults, [137, 80, 78, 71], typeof(PngBitmapDecoder)),
                (".jpg", defaults with { Format = ExportFormat.Jpeg, Width = 37, Height = 31, Dpi = 300, Quality = 85 }, [255, 216, 255], typeof(JpegBitmapDecoder)),
                (".jpeg", defaults with { Format = ExportFormat.Jpeg, Width = 111, Height = 1, Dpi = 144, Quality = 28 }, [255, 216, 255], typeof(JpegBitmapDecoder)),
                (".tif", defaults with { Format = ExportFormat.Tiff, Dpi = 240 }, [73, 73, 42, 0], typeof(TiffBitmapDecoder)),
                (".TIFF", defaults with { Format = ExportFormat.Tiff, Dpi = 240, Compression = TiffCompression.None }, [73, 73, 42, 0], typeof(TiffBitmapDecoder)),
                (".bmp", defaults with { Format = ExportFormat.Bmp, Dpi = 180 }, [66, 77], typeof(BmpBitmapDecoder))
            };
            foreach (var (ext, options, signature, decoderType) in images)
            {
                string path = Path.Combine(dir.FullName, "picture" + ext);
                await Task.Run(() => ImageExport.Save(path, image, options));
                var bytes = File.ReadAllBytes(path);
                Check(bytes.AsSpan().StartsWith(signature), "real encoded header " + ext);
                using var stream = new MemoryStream(bytes);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames.Single();
                Check(decoder.GetType() == decoderType && frame.PixelWidth == options.Width && frame.PixelHeight == options.Height, "decoder and dimensions " + ext);
                Check(Math.Abs(frame.DpiX - options.Dpi) < .1 && Math.Abs(frame.DpiY - options.Dpi) < .1, $"DPI metadata {ext}: {frame.DpiX}/{frame.DpiY}");
                if (options.Format == ExportFormat.Jpeg) continue;
                var rgb = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgr32, null, 0);
                var decoded = new int[w * h]; rgb.CopyPixels(decoded, w * 4, 0);
                Check(decoded.Select(p => p & 0xFFFFFF).SequenceEqual(pixels), "lossless pixel round trip " + ext);
            }
            string protectedFile = Path.Combine(dir.FullName, "picture.png");
            byte[] before = File.ReadAllBytes(protectedFile);
            try { ImageExport.Save(protectedFile, image, defaults with { Format = ExportFormat.Jpeg }); throw new InvalidOperationException("Mismatched filename accepted"); }
            catch (ArgumentException) { }
            Check(File.ReadAllBytes(protectedFile).SequenceEqual(before), "wrong extension preserves destination");
            using (File.Open(protectedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool failed = false;
                try { ImageExport.Save(protectedFile, image, defaults with { Width = 70 }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                Check(failed && File.ReadAllBytes(protectedFile).SequenceEqual(before), "blocked export preserves original image");
            }
            Check(!dir.EnumerateFiles("*.tmp").Any(), "no staging files left behind");

            var low = Path.Combine(dir.FullName, "low.jpg"); var high = Path.Combine(dir.FullName, "high.jpg");
            var jpeg = defaults with { Format = ExportFormat.Jpeg };
            ImageExport.Save(low, image, jpeg with { Quality = 10 });
            ImageExport.Save(high, image, jpeg with { Quality = 98 });
            Check(new FileInfo(high).Length > new FileInfo(low).Length, "JPEG quality changes the encoded result");
            Check(!File.ReadAllBytes(Path.Combine(dir.FullName, "picture.tif")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(dir.FullName, "picture.TIFF"))),
                "TIFF compression changes the encoded result");
        }
        finally { foreach (var file in dir.EnumerateFiles()) file.Delete(); dir.Delete(); }
        Console.WriteLine("PASS image export aliases, defaults, resizing, DPI, lossless pixels, encoder settings and failure handling");
    }

    private static async Task Run()
    {
        TestLocalization();
        await TestFitAcrossWindowStates();
        TestRasterAndFile();
        await TestImageExport();
        var paint = new PaintSession(Dispatcher.CurrentDispatcher);
        paint.Replace(PaintImage.Create(220, 180, Raster.Blank(220, 180)), null);
        var host = new McpHost(paint);
        using var blocked = new TcpListener(IPAddress.Loopback, 0); blocked.Start();
        int port = Port(blocked);
        try { await host.Start(port); throw new InvalidOperationException("Busy port accepted"); }
        catch (IOException) { }
        Check(!paint.ServerRunning, "failed start remains off");
        blocked.Stop(); await host.Start(port);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            using (var origin = new HttpRequestMessage(HttpMethod.Get, McpHost.Address(port)))
            {
                origin.Headers.TryAddWithoutValidation("Origin", "https://example.invalid");
                using var blockedResponse = await http.SendAsync(origin);
                Check(blockedResponse.StatusCode == HttpStatusCode.Forbidden, "cross-origin denied");
            }
            using (var request = new HttpRequestMessage(HttpMethod.Get, McpHost.Address(port)))
            {
                request.Headers.Host = "example.invalid:" + port;
                using var denied = await http.SendAsync(request);
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "unexpected Host denied");
            }
            await using var modern = await Connect(port, "2026-07-28");
            await using var legacy = await Connect(port, "2025-11-25");
            var tools = await modern.ListToolsAsync();
            Check(tools.Count == 18 && (await legacy.ListToolsAsync()).Count == 18, "MCP discovery for both client revisions");
            Check(legacy.ServerInstructions?.Contains("get_paint_guide") == true, "legacy initialization supplies usage instructions");
            Check(modern.ServerInstructions?.Contains("get_paint_guide") == true, "modern discovery supplies usage instructions");
            var guide = Data(await Call(modern, "get_paint_guide"));
            Check(guide.GetProperty("examples").GetArrayLength() == 2 && guide.GetProperty("media").GetProperty("tools").GetArrayLength() == 11, "guide includes examples and tools");
            var doc = Data(await Call(modern, "get_canvas_state")).GetProperty("documentId").GetGuid();
            var artArgs = ("documentId", (object?)doc);
            var status = Data(await Call(modern, "set_ai_status", artArgs, ("text", "我正在画房子")));
            Check(status.GetProperty("aiStatus").GetString() == "我正在画房子", "AI status first field");
            await Err(modern, "set_ai_status", "INVALID_STATUS", artArgs, ("text", "override|bad"));
            var pt = new { x = 30, y = 35 };
            var tool = Data(await Call(modern, "pick_up_tool", artArgs, ("tool", "ink_pen"), ("point", pt)));
            Guid lease = tool.GetProperty("lease").GetGuid();
            var leaseArg = ("lease", (object?)lease);
            await Err(legacy, "pick_up_tool", "TOOL_HELD", artArgs, ("tool", "pencil"), ("point", pt));
            await Err(modern, "move_tool", "INVALID_LEASE", ("lease", Guid.NewGuid()), ("point", pt));
            await Err(modern, "draw_stroke", "OUT_OF_BOUNDS", leaseArg, ("points", new[] { new { x = 220, y = 0 } }));
            await Err(modern, "fill_region", "WRONG_TOOL", leaseArg, ("point", pt));
            await Call(modern, "configure_tool", leaseArg, ("color", "#312745"), ("width", 7), ("cursorDiameter", 25));
            await Call(modern, "move_tool", leaseArg, ("point", new { x = 27, y = 36 }));
            var s0 = Data(await Call(modern, "get_canvas_state"));
            Check(s0.GetProperty("revision").GetInt64() == 0 && s0.GetProperty("activity").GetString() == "正在使用水笔", "moving does not paint; activity is generated");
            var painted = Data(await Call(modern, "draw_stroke", leaseArg, ("points", new[] { pt, new { x = 160, y = 80 } })));
            Check(painted.GetProperty("revision").GetInt64() == 1 && painted.GetProperty("position").GetProperty("x").GetInt32() == 160 && paint.Dirty, "draw commits, advances cursor and marks dirty");
            var snap = await Call(modern, "get_canvas_snapshot", artArgs, ("region", new { x = 80, y = 40, width = 100, height = 60 }), ("maxEdge", 50));
            var meta = Data(snap);
            Check(meta.GetProperty("outputWidth").GetInt32() == 50 && meta.GetProperty("outputHeight").GetInt32() == 30, "snapshot crop and scale");
            var png = snap.Content.OfType<ImageContentBlock>().Single();
            using (var stream = new MemoryStream(png.DecodedData.ToArray()))
            {
                var bmp = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Check(png.MimeType == "image/png" && bmp.PixelWidth == 50 && bmp.PixelHeight == 30, "valid MCP image block PNG");
            }
            var heldSnapshot = (await Call(modern, "get_canvas_snapshot", artArgs)).Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray();
            await Call(modern, "put_down_tool", leaseArg);
            var freeSnapshot = (await Call(modern, "get_canvas_snapshot", artArgs)).Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray();
            Check(heldSnapshot.SequenceEqual(freeSnapshot), "PNG excludes cursor");
            paint.SetFileBusy(true);
            await Err(modern, "set_ai_status", "FILE_BUSY", artArgs, ("text", "paused"));
            paint.SetFileBusy(false);
            paint.Replace(null, null);
            await Err(modern, "pick_up_tool", "NO_DOCUMENT", artArgs, ("tool", "pencil"), ("point", pt));
            paint.Replace(PaintImage.Create(220, 180, Raster.Blank(220, 180)), null);
            await Err(modern, "pick_up_tool", "DOCUMENT_CHANGED", artArgs, ("tool", "pencil"), ("point", pt));
            doc = Data(await Call(modern, "get_canvas_state")).GetProperty("documentId").GetGuid();
            tool = Data(await Call(modern, "pick_up_tool", ("documentId", doc), ("tool", "watercolor"), ("point", pt)));
            lease = tool.GetProperty("lease").GetGuid();
            Task? stop = null;
            var dispatcher = Dispatcher.CurrentDispatcher;
            void StopWhenDrawing()
            {
                if (!paint.Drawing) return;
                paint.Changed -= StopWhenDrawing;
                dispatcher.BeginInvoke(DispatcherPriority.Send, () => { stop = host.Stop(); });
            }
            paint.Changed += StopWhenDrawing;
            try
            {
                var cancelled = await modern.CallToolAsync("draw_stroke", Args(("lease", lease), ("points", new[] { pt, new { x = 170, y = 130 } })));
                Check(cancelled.IsError == true, "stopped in-flight stroke returned failure");
            }
            catch (Exception ex) when (ex is ModelContextProtocol.McpException or HttpRequestException or OperationCanceledException) { }
            Check(stop is not null, "stop triggered during active draw");
            await stop!;
            Check(paint.Held is null && !paint.ServerRunning && !paint.Dirty && paint.Image!.Pixels.All(p => p == 0xFFFFFF), "stop hides cursor and blocks stale draw commit");
            try { using var response = await http.GetAsync(McpHost.Address(port)); throw new InvalidOperationException("Listener still reachable"); }
            catch (HttpRequestException) { }
            await host.Start(port);
            await using var restarted = await Connect(port, "2026-07-28");
            await Err(restarted, "move_tool", "INVALID_LEASE", ("lease", lease), ("point", pt));
            await TestProjectWorkflow(restarted, paint);
            await TestViewportWhileDrawing(restarted, paint);
            Console.WriteLine("PASS MCP modern+legacy discovery, built-in guide, painting, snapshots, invalid inputs, local guards, stop/restart");
        }
        finally { await host.Stop(); }
    }
    private sealed class ProgressProbe : IProgress<ModelContextProtocol.ProgressNotificationValue>
    {
        public System.Collections.Concurrent.ConcurrentQueue<double> Values { get; } = new();
        public void Report(ModelContextProtocol.ProgressNotificationValue value) => Values.Enqueue(value.Progress);
    }

    private static async Task TestProjectWorkflow(McpClient client, PaintSession paint)
    {
        var root = Directory.CreateTempSubdirectory("tangerine-mcp-workspace-");
        using var temp = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\TangerinePaint.Smoke\{Guid.NewGuid():N}");
        try
        {
            string scratchKey = temp.Name[("HKEY_CURRENT_USER".Length + 1)..];
            try
            {
                var exe = @"C:\Example Space\TANGERINE-Paint.exe";
                using (var other = temp.CreateSubKey(TppAssociation.OpenWith)) other.SetValue("OtherApp.Tpp", "keep");
                using (var other = temp.CreateSubKey(@"Software\Classes\.tpp")) other.SetValue("", "OtherApp.Tpp");
                TppAssociation.Register(temp, exe);
                using (var key = temp.OpenSubKey(TppAssociation.Handler + @"\shell\open\command")) Check((string?)key!.GetValue("") == $"\"{exe}\" \"%1\"", "Shell command correctly quoted");
                TppAssociation.Remove(temp);
                using (var key = temp.OpenSubKey(TppAssociation.OpenWith)) Check((string?)key!.GetValue("OtherApp.Tpp") == "keep" && key.GetValue(TppAssociation.ProgId) is null, "unregister preserves other handlers");
                using (var key = temp.OpenSubKey(@"Software\Classes\.tpp")) Check((string?)key!.GetValue("") == "OtherApp.Tpp", "extension default untouched");
            }
            finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratchKey, false); }

            var newResult = Data(await Call(client, "new_project", ("preset", "8k_landscape")));
            Check(paint.Image is { Width: 7680, Height: 4320 } && paint.Image.Tiles.Count == 0 && newResult.GetProperty("state").GetProperty("taskStatus").GetString() == "not_started", "8K uses sparse blank canvas");
            Guid id8 = newResult.GetProperty("state").GetProperty("documentId").GetGuid();
            await Err(client, "save_project", "WORKSPACE_DISABLED", ("documentId", id8), ("relativePath", "unauthorized.tpp"));
            paint.Workspace = new(root.FullName);
            var lease8 = Data(await Call(client, "pick_up_tool", ("documentId", id8), ("tool", "pencil"), ("point", new { x = 7600, y = 4200 }))).GetProperty("lease").GetGuid();
            await Call(client, "draw_stroke", ("lease", lease8), ("points", new[] { new { x = 7600, y = 4200 }, new { x = 7650, y = 4240 } }));
            await Call(client, "put_down_tool", ("lease", lease8));
            await Call(client, "save_project", ("documentId", id8), ("relativePath", "8k.tpp"));
            var image8 = ProjectFile.Open(Path.Combine(root.FullName, "8k.tpp"));
            Check(image8.Width == 7680 && image8.Read(7610, 4208) != PaintImage.White, "8K tile persistence");
            await Call(client, "export_image", ("documentId", id8), ("revision", 1), ("relativePath", "8k.jpg"), ("format", "jpeg"));
            CheckDimensions(Path.Combine(root.FullName, "8k.jpg"), 7680, 4320);

            var create = Data(await Call(client, "new_project", ("preset", "16k_landscape")));
            var state = create.GetProperty("state"); var id = state.GetProperty("documentId").GetGuid();
            var art = ("documentId", (object?)id);
            Check(paint.Image is { Width: 15360, Height: 8640 } && paint.Image.Tiles.Count == 0, "16K starts without full bitmap allocation");
            await Err(client, "save_project", "INVALID_WORKSPACE_PATH", art, ("relativePath", "../escape.tpp"));
            await Err(client, "save_project", "INVALID_WORKSPACE_PATH", art, ("relativePath", @"C:\escape.tpp"));
            await Err(client, "save_project", "INVALID_WORKSPACE_PATH", art, ("relativePath", "NUL.tpp"));
            string linked = Path.Combine(root.FullName, "linked");
            if (Environment.GetEnvironmentVariable("TANGERINE_SMOKE_JUNCTION") is { } junction)
            {
                paint.Workspace = new(junction);
                await Err(client, "save_project", "INVALID_WORKSPACE_PATH", art, ("relativePath", "no-write.tpp"));
                paint.Workspace = new(root.FullName);
            }
            else
            {
                try
                {
                    Directory.CreateSymbolicLink(linked, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                    await Err(client, "save_project", "INVALID_WORKSPACE_PATH", art, ("relativePath", "linked/no-write.tpp"));
                }
                catch (UnauthorizedAccessException) { Console.WriteLine("SKIP symbolic-link probe: account cannot create a link"); }
                catch (IOException) { Console.WriteLine("SKIP symbolic-link probe: link creation unavailable"); }
            }
            var held = Data(await Call(client, "pick_up_tool", art, ("tool", "ink_pen"), ("point", new { x = 510, y = 509 }))).GetProperty("lease").GetGuid();
            var token = ("lease", (object?)held);
            await Call(client, "configure_tool", token, ("color", "#C35E22"), ("width", 9));
            await Call(client, "draw_stroke", token, ("points", new[] { new { x = 509, y = 511 }, new { x = 527, y = 511 } }));
            Check(paint.Image!.Read(510, 511) == 0xC35E22 && paint.Image.Read(520, 512) == 0xC35E22, "stroke crossing two tile axes maintains color");
            await Err(client, "new_project", "UNSAVED_CHANGES", ("preset", "1080p_landscape"));
            await Err(client, "finish_paint_task", "TOOL_HELD", art, ("revision", 1), ("reviewSummary", "Color verified"));
            await Call(client, "put_down_tool", token);
            await Err(client, "finish_paint_task", "REVIEW_REQUIRED", art, ("revision", 1), ("reviewSummary", "Color verified"));
            await Call(client, "get_canvas_snapshot", art, ("maxEdge", 240));
            var detail = ("region", (object?)new { x = 499, y = 498, width = 40, height = 30 });
            await Call(client, "get_canvas_snapshot", art, detail);
            held = Data(await Call(client, "pick_up_tool", art, ("tool", "ink_pen"), ("point", new { x = 15350, y = 8630 }))).GetProperty("lease").GetGuid();
            token = ("lease", (object?)held);
            await Call(client, "draw_stroke", token, ("points", new[] { new { x = 15350, y = 8630 }, new { x = 15359, y = 8639 } }));
            await Call(client, "put_down_tool", token);
            await Err(client, "finish_paint_task", "REVISION_CHANGED", art, ("revision", 1), ("reviewSummary", "Old revision"));
            await Err(client, "finish_paint_task", "REVIEW_REQUIRED", art, ("revision", 2), ("reviewSummary", "Needs new snapshots"));
            await Call(client, "get_canvas_snapshot", art, ("maxEdge", 240)); await Call(client, "get_canvas_snapshot", art, detail);
            var finished = Data(await Call(client, "finish_paint_task", art, ("revision", 2), ("reviewSummary", "The full image shows the two brush marks; the crop confirms there is no seam.")));
            Check(finished.GetProperty("taskStatus").GetString() == "finished", "latest reviewed revision can finish");
            var progress = new ProgressProbe();
            var save = await client.CallToolAsync("save_project", Args(art, ("relativePath", "原画 16k.tpp")), progress);
            Check(save.IsError != true && !paint.Dirty, "first TPP save via MCP");
            var job = Data(save).GetProperty("operation").GetProperty("operationId").GetString();
            var op = Data(await Call(client, "get_operation_progress", ("operationId", job))).GetProperty("operations")[0];
            Check(op.GetProperty("status").GetString() == "completed", "completed operation can be polled");
            Check(!progress.Values.IsEmpty, "real SDK client got notification progress");
            await Call(client, "save_project", art);
            await Err(client, "save_project_as", "FILE_EXISTS", art, ("relativePath", "原画 16k.tpp"));
            await Err(client, "save_project_as", "OVERWRITE_DISABLED", art, ("relativePath", "原画 16k.tpp"), ("overwrite", true));
            await Call(client, "save_project_as", art, ("relativePath", "copy.tpp"));
            var reopened = ProjectFile.Open(Path.Combine(root.FullName, "copy.tpp"));
            Check(reopened.Width == 15360 && reopened.Height == 8640 && reopened.Tiles.Count >= 3 && reopened.Read(520, 512) == 0xC35E22 && reopened.Read(15359, 8639) != PaintImage.White, "16K TPP sparse roundtrip");
            var badRev = await client.CallToolAsync("export_image", Args(art, ("revision", 1), ("relativePath", "stale.png"), ("format", "png")));
            Check(badRev.IsError == true && Data(badRev).GetProperty("code").GetString() == "REVISION_CHANGED", "export cannot silently change revisions");
            Task<CallToolResult> rendering = client.CallToolAsync("export_image", Args(art, ("revision", 2), ("relativePath", "full.png"), ("format", "png"))).AsTask();
            bool seenRunning = false;
            for (int i = 0; i < 30 && !rendering.IsCompleted; i++)
            {
                var entries = Data(await Call(client, "get_operation_progress")).GetProperty("operations");
                seenRunning |= entries.EnumerateArray().Any(x => x.GetProperty("kind").GetString() == "export_image" && x.GetProperty("status").GetString() == "running");
                await Task.Delay(30);
            }
            Check((await rendering).IsError != true && seenRunning, "export progress is observable while streaming rows");
            CheckDimensions(Path.Combine(root.FullName, "full.png"), 15360, 8640);
            Check(Path.GetFileName(paint.Path) == "copy.tpp" && !paint.Dirty, "export does not alter project path or dirty state");
            Console.WriteLine("PASS authorized file tools, progress notifications and polling, reviewed-only finish, registry plan isolation, 8K/16K drawing/save/export");
        }
        finally
        {
            foreach (var entry in root.EnumerateFileSystemInfos()) entry.Delete();
            root.Delete();
        }
        static void CheckDimensions(string path, int width, int height)
        {
            using var stream = File.OpenRead(path);
            var bmp = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames[0];
            Check(bmp.PixelWidth == width && bmp.PixelHeight == height, "verified exported width and height");
        }
    }

    private static async Task TestFitAcrossWindowStates()
    {
        var viewport = new CanvasViewport();
        var window = new Window { Width = 420, Height = 310, Left = 40, Top = 40, ShowActivated = false, ShowInTaskbar = false, Content = viewport };
        window.Show();
        try
        {
            var image = PaintImage.Blank(320, 180);
            viewport.SetImage(image, null, true);
            async Task Settle()
            {
                await Task.Delay(180);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            await Settle();
            double normal = viewport.ZoomScale;
            Check(normal > 1 && !viewport.NavigatorVisible, "fit enlarges a small canvas instead of capping at 100%");
            window.WindowState = WindowState.Maximized;
            await Settle();
            double maximized = viewport.ZoomScale;
            Check(maximized > normal * 1.12 && !viewport.NavigatorVisible, "maximize refits both canvas axes and keeps the thumbnail hidden");
            window.WindowState = WindowState.Normal;
            await Settle();
            Check(Math.Abs(viewport.ZoomScale - normal) < .005, "restoring window recalculates original fit scale");
            viewport.ActualPixels();
            window.WindowState = WindowState.Maximized;
            await Settle();
            Check(viewport.ZoomScale == 1, "explicit actual-pixel scale remains 100% after maximizing");
            viewport.Fit();
            Check(Math.Abs(viewport.ZoomScale - maximized) < .005, "fit can be selected again after 100% mode");
            Console.WriteLine("PASS canvas auto-fit across maximize/restore and explicit 100% zoom");
        }
        finally { window.Close(); }
    }

    private static async Task TestViewportWhileDrawing(McpClient client, PaintSession paint)
    {
        var viewport = new CanvasViewport();
        var win = new Window { Width = 820, Height = 560, Left = 30, Top = 30, ShowInTaskbar = false, ShowActivated = false, Content = viewport };
        win.Show();
        viewport.SetImage(paint.Image, paint.Held, true);
        void Sync() => viewport.SetImage(paint.Image, paint.Held, false);
        paint.Changed += Sync;
        try
        {
            for (int i = 0; !viewport.HasOverview && i < 30; ++i) await Task.Delay(35);
            Check(viewport.HasOverview, "16K rendered a bounded overview");
            Check(!viewport.NavigatorVisible, "thumbnail stays hidden at the minimum scale");
            Check(CanvasViewport.HaloSpread(2) > CanvasViewport.HaloSpread(30) && CanvasViewport.HaloSpread(0) <= 22 && CanvasViewport.HaloSpread(500) == 3, "blue tool halo grows gently as its white center shrinks");
            double initial = viewport.ZoomScale;
            var id = Data(await Call(client, "get_canvas_state")).GetProperty("documentId").GetGuid();
            var lease = Data(await Call(client, "pick_up_tool", ("documentId", id), ("tool", "ink_pen"), ("point", new { x = 505, y = 500 }))).GetProperty("lease").GetGuid();
            await Err(client, "configure_tool", "INVALID_SETTINGS", ("lease", lease), ("width", 4097));
            var large = Data(await Call(client, "configure_tool", ("lease", lease), ("width", 4096), ("cursorDiameter", 8)));
            Check(large.GetProperty("settings").GetProperty("cursorDiameter").GetInt32() == 4096, "cursor follows the actual 4096px tool, not legacy override");
            await Call(client, "configure_tool", ("lease", lease), ("width", 7));
            bool zoomedDuringDraw = false;
            void ZoomDuringDraw()
            {
                if (!paint.Drawing || zoomedDuringDraw) return;
                zoomedDuringDraw = true;
                viewport.Zoom(3);
                viewport.Navigate(new Point(150, 92));
            }
            paint.Changed += ZoomDuringDraw;
            try { await Call(client, "draw_stroke", ("lease", lease), ("points", new[] { new { x = 505, y = 500 }, new { x = 518, y = 518 } })); }
            finally { paint.Changed -= ZoomDuringDraw; }
            await Call(client, "put_down_tool", ("lease", lease));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(zoomedDuringDraw && viewport.ZoomScale > initial && viewport.HorizontalOffset > 0 && paint.Image!.Read(511, 508) != PaintImage.White,
                "zoom and navigator offset changed during painting without altering AI coordinates");
            Check(viewport.NavigatorVisible, "thumbnail becomes visible above the minimum scale");
            var beforeResize = viewport.NavigatorSize;
            var canvasZoom = viewport.ZoomScale;
            viewport.ResizeNavigatorByDrag(-35, -19);
            Check(viewport.NavigatorSize.Width > beforeResize.Width && viewport.NavigatorSize.Height > beforeResize.Height,
                "dragging the top-left resize handle outward grows both navigator dimensions");
            var afterDrag = viewport.NavigatorSize;
            viewport.ResizeNavigatorByWheel(120);
            Check(viewport.NavigatorSize.Width > afterDrag.Width && viewport.ZoomScale == canvasZoom,
                "Ctrl-wheel changes only navigator size, not canvas zoom");
            Check(Math.Abs(viewport.NavigatorImageBounds.Width / viewport.NavigatorImageBounds.Height - 15360d / 8640) < .00001,
                "resized navigator preserves the source aspect ratio");
            var window = new Size(800, 500);
            var upper = CanvasViewport.ClampNavigatorSize(new Size(5000, 5000), window, out int hi);
            var lower = CanvasViewport.ClampNavigatorSize(new Size(1, 1), window, out int lo);
            Check(hi == 1 && lo == -1 && upper.Width * upper.Height <= 100000.01 && lower.Width * lower.Height >= 1999.99,
                "navigator is clamped between 1/200 and 1/4 of the viewport area");
            viewport.Navigate(new Point(93, 63));
            await Dispatcher.Yield(DispatcherPriority.Background);
            var left = viewport.HorizontalOffset;
            Check(viewport.PanWithKey(System.Windows.Input.Key.Left), "arrow key handled");
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(viewport.HorizontalOffset < left, "left arrow pans viewport horizontally");
            var retained = viewport.NavigatorSize;
            viewport.Fit();
            Check(!viewport.NavigatorVisible, "fit hides the thumbnail again");
            viewport.Zoom(3);
            Check(viewport.NavigatorVisible && viewport.NavigatorSize == retained, "zooming in restores the chosen navigator dimensions");
            var bigBrush = Palette.Find("ink_pen");
            var painted = Raster.Draw(PaintImage.Blank(4300, 1800), bigBrush, Palette.Defaults(bigBrush) with { Width = 4096 }, [new(2150, 900)], default);
            Check(painted.Read(200, 900) != PaintImage.White && painted.Read(40, 900) == PaintImage.White, "4096px dab really paints the requested diameter across tiles");
            Console.WriteLine("PASS thumbnail resize/clamp and minimum-scale visibility, arrow navigation, bounded halo, 4096px brush and live 16K zoom");
        }
        finally { paint.Changed -= Sync; win.Close(); }
    }}
