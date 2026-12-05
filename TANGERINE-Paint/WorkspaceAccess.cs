using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TANGERINE_Paint;

internal sealed record WorkspaceAccess(string? Root = null, bool AllowOverwrite = false)
{
    private static string SettingsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TANGERINE-Paint", "mcp-workspace.json");
    public bool Enabled => !string.IsNullOrWhiteSpace(Root);
    public static WorkspaceAccess Load()
    {
        try { return JsonSerializer.Deserialize<WorkspaceAccess>(File.ReadAllText(SettingsFile)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public static void Save(WorkspaceAccess access)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        AtomicFile.Write(SettingsFile, s => JsonSerializer.Serialize(s, access));
    }
    public string Relative(string path)
    {
        if (!Enabled) throw new PaintError("WORKSPACE_DISABLED", "Ask the user to authorize a workspace in MCP settings.");
        string root = Path.GetFullPath(Root!);
        string rel = Path.GetRelativePath(root, Path.GetFullPath(path));
        ValidateRelative(rel);
        return rel;
    }
    private static void ValidateRelative(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Split('/', '\\').Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
              p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDevice(p)))
            throw new PaintError("INVALID_WORKSPACE_PATH", "Use a workspace-relative filename in an existing, ordinary folder; do not use device names, dot segments or drive paths.");
    }
    private static bool IsDevice(string component)
    {
        var name = component.Split('.')[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && (name.StartsWith("COM") || name.StartsWith("LPT")) && "0123456789¹²³".Contains(name[3]);
    }
    public AuthorizedPath Resolve(string relative)
    {
        if (!Enabled) throw new PaintError("WORKSPACE_DISABLED", "Ask the user to authorize a workspace in MCP settings.");
        ValidateRelative(relative);
        string root = Path.GetFullPath(Root!);
        if (root.Length < 3 || root[1] != ':' || new DriveInfo(Path.GetPathRoot(root)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new PaintError("INVALID_WORKSPACE_PATH", "Select a workspace on a local drive, not a network or device path.");
        string target = Path.GetFullPath(Path.Combine(root, relative));
        // Hold non-delete directory handles through the rename to protect against parent replacement.
        var result = new AuthorizedPath(target, relative);
        try
        {
            var prefixes = new Stack<string>();
            for (var current = new DirectoryInfo(Path.GetDirectoryName(target)!); current.Parent is not null; current = current.Parent) prefixes.Push(current.FullName);
            while (prefixes.TryPop(out var dir)) result.Pin(dir);
            result.CheckTarget();
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}

internal sealed class AuthorizedPath(string path, string relative) : IDisposable
{
    private readonly List<SafeFileHandle> _pins = [];
    public string Path => path;
    public string Relative => relative;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTag data, uint size);
    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { public FileAttributes Attributes; public uint Tag; }
    public void Pin(string directory)
    {
        var handle = CreateFile(directory, 0x80, 3, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var result, 8) ||
            (result.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            handle.Dispose();
            throw new PaintError("INVALID_WORKSPACE_PATH", "The workspace and destination parents must exist and cannot use symlinks, junctions or other reparse points.");
        }
        _pins.Add(handle);
    }
    public void CheckTarget()
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new PaintError("INVALID_WORKSPACE_PATH", "The destination must be a regular file, not a directory or reparse point.");
        }
        catch (FileNotFoundException) { }
    }
    public void Dispose() { foreach (var pin in _pins) pin.Dispose(); _pins.Clear(); }
}
