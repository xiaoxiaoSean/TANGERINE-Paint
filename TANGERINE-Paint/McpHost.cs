using System.IO;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace TANGERINE_Paint;

// Lifecycle methods are called on the UI dispatcher. The session's generation is the commit barrier.
internal sealed class McpHost(PaintSession paint)
{
    private WebApplication? _application;
    private long _generation;
    public bool Busy { get; private set; }
    public int? Port { get; private set; }
    public event Action? Changed;
    public static string Address(int port) => $"http://127.0.0.1:{port}/mcp";

    public async Task Start(int port)
    {
        if (Busy || _application is not null) throw new InvalidOperationException(LanguageManager.Get("StopCurrentServer"));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Busy = true; Changed?.Invoke();
        WebApplication? app = null;
        try
        {
            var generation = ++_generation;
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [], ContentRootPath = AppContext.BaseDirectory, ApplicationName = typeof(McpHost).Assembly.GetName().Name
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, port);
                k.Limits.MaxRequestBodySize = 512 * 1024;
                k.Limits.MaxConcurrentConnections = 16;
                k.AddServerHeader = false;
            });
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));
            builder.Services.AddSingleton(new McpCanvas(paint, generation));
            builder.Services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "tangerine-paint", Version = AppIdentity.Version };
                options.ServerInstructions = PaintMcpTools.Instructions;
            }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless).WithTools<PaintMcpTools>();
            app = builder.Build();
            app.Use(async (context, next) =>
            {
                string host = context.Request.Host.Value ?? "";
                bool allowedHost = host.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase) || host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase);
                var origins = context.Request.Headers.Origin;
                bool allowedOrigin = origins.Count == 0 || (allowedHost && origins.Count == 1 &&
                    string.Equals(origins[0], $"http://{host}", StringComparison.OrdinalIgnoreCase));
                if (!allowedHost || !allowedOrigin || !IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress))
                {
                    context.Response.StatusCode = 403;
                    return;
                }
                await next(context);
            });
            app.MapMcp("/mcp");
            await app.StartAsync();
            _application = app; Port = port; paint.ServerStarted(generation);
        }
        catch
        {
            if (app is not null) await app.DisposeAsync();
            throw;
        }
        finally { Busy = false; Changed?.Invoke(); }
    }

    public async Task Stop()
    {
        if (Busy || _application is not { } app) return;
        Busy = true; _application = null; Port = null;
        paint.ServerStopped(); Changed?.Invoke();
        try { await app.StopAsync(); }
        finally
        {
            try { await app.DisposeAsync(); }
            finally { Busy = false; Changed?.Invoke(); }
        }
    }
}

internal static class PortPreference
{
    public const int DefaultPort = 8765;
    private static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TANGERINE-Paint");
    private static string FilePath => Path.Combine(DirectoryPath, "mcp-port.txt");
    public static int Load()
    {
        try { return int.TryParse(File.ReadAllText(FilePath), out int port) && port is >= 1 and <= 65535 ? port : DefaultPort; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DefaultPort; }
    }
    public static void Save(int port)
    {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(FilePath, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
