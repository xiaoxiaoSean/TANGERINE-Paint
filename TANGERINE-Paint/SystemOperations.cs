using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TANGERINE_Paint;

internal static class TppAssociation
{
    internal const string Name = "TANGERINE Paint", ProgId = "TANGERINE.Paint.Tpp", Extension = ".tpp";
    internal const string Handler = @"Software\Classes\" + ProgId, Capabilities = @"Software\TangerinePaint\Capabilities";
    internal const string OpenWith = @"Software\Classes\.tpp\OpenWithProgids", RegisteredApps = @"Software\RegisteredApplications";
    internal sealed record RegistrationValue(string Key, string Name, string Data);
    internal static RegistrationValue[] Plan(string exe) =>
    [
        new(Handler, "", LanguageManager.Get("AssociationProjectType")), new(Handler + @"\DefaultIcon", "", $"\"{exe}\",0"),
        new(Handler + @"\shell", "", "open"), new(Handler + @"\shell\open\command", "", $"\"{exe}\" \"%1\""),
        new(OpenWith, ProgId, ""), new(Capabilities, "ApplicationName", Name),
        new(Capabilities, "ApplicationDescription", LanguageManager.Get("AssociationDescription")),
        new(Capabilities, "ApplicationIcon", $"\"{exe}\",0"), new(Capabilities + @"\FileAssociations", Extension, ProgId),
        new(RegisteredApps, Name, Capabilities)
    ];
    internal static void Register(RegistryKey root, string exe)
    {
        var undo = new Stack<(string Key, string Name, object? Value, RegistryValueKind Kind)>();
        try
        {
            foreach (var v in Plan(exe))
            {
                using var key = root.CreateSubKey(v.Key);
                var previous = key.GetValue(v.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                undo.Push((v.Key, v.Name, previous, previous is null ? RegistryValueKind.Unknown : key.GetValueKind(v.Name)));
                key.SetValue(v.Name, v.Data, RegistryValueKind.String);
            }
        }
        catch
        {
            while (undo.TryPop(out var v))
            {
                using var key = root.OpenSubKey(v.Key, writable: true);
                if (v.Value is null) key?.DeleteValue(v.Name, throwOnMissingValue: false); else key?.SetValue(v.Name, v.Value, v.Kind);
            }
            throw;
        }
    }
    internal static void Remove(RegistryKey root)
    {
        using (var key = root.OpenSubKey(OpenWith, writable: true)) key?.DeleteValue(ProgId, throwOnMissingValue: false);
        using (var key = root.OpenSubKey(RegisteredApps, writable: true)) key?.DeleteValue(Name, throwOnMissingValue: false);
        root.DeleteSubKeyTree(Handler, throwOnMissingSubKey: false);
        root.DeleteSubKeyTree(Capabilities, throwOnMissingSubKey: false);
    }
    public static string? Executable => Environment.ProcessPath is { } p && Path.GetFileName(p).Equals("TANGERINE-Paint.exe", StringComparison.OrdinalIgnoreCase) ? p : null;
    public static string? RegisteredCommand() { using var k = Registry.CurrentUser.OpenSubKey(Handler + @"\shell\open\command"); return k?.GetValue("") as string; }
    public static bool IsOurDefault => string.Equals(Query(20), ProgId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Path.GetFileName(Query(2)), "TANGERINE-Paint.exe", StringComparison.OrdinalIgnoreCase);
    public static string? DefaultName => Query(4) ?? Query(20);
    public static void RefreshShell() => SHChangeNotify(0x08000000, 0, 0, 0);
    public static void Settings(bool registered)
    {
        const string uri = "ms-settings:defaultapps";
        try { Process.Start(new ProcessStartInfo(registered && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? uri + "?registeredAppUser=" + Uri.EscapeDataString(Name) : uri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) when (registered)
        { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
    }
    private static string? Query(uint kind)
    {
        uint size = 0;
        AssocQueryString(0x1000, kind, Extension, null, null, ref size); // ASSOCF_NOTRUNCATE
        if (size == 0 || size > 32768) return null;
        var text = new StringBuilder((int)size);
        return AssocQueryString(0x1000, kind, Extension, null, text, ref size) == 0 ? text.ToString() : null;
    }
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, uint kind, string association, string? extra, StringBuilder? text, ref uint size);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(uint evt, uint flags, nint a, nint b);
}

internal sealed class SystemOperationsWindow : PaintDialog
{
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap };
    public SystemOperationsWindow() : base(LanguageManager.Get("SystemOperations"), LanguageManager.Get("SystemHelp"))
    {
        Width = 535;
        Body.Children.Add(_state); Body.Children.Add(Feedback);
        var register = Button(LanguageManager.Get("RegisterHandler"), true);
        var settings = Button(LanguageManager.Get("DefaultAppsSettings"));
        var remove = Button(LanguageManager.Get("RemoveRegistration"));
        var close = Button(LanguageManager.Get("Close")); close.Click += (_, _) => Close();
        register.IsEnabled = TppAssociation.Executable is not null;
        register.Click += (_, _) => Attempt(() =>
        {
            TppAssociation.Register(Registry.CurrentUser, TppAssociation.Executable!); TppAssociation.RefreshShell();
            Feedback.Text = LanguageManager.Get("RegisteredHint");
        });
        settings.Click += (_, _) => Attempt(() => TppAssociation.Settings(TppAssociation.RegisteredCommand() is not null));
        remove.Click += (_, _) => Attempt(() =>
        {
            if (TppAssociation.IsOurDefault) { Feedback.Text = LanguageManager.Get("SwitchDefaultBeforeRemoving"); return; }
            TppAssociation.Remove(Registry.CurrentUser); TppAssociation.RefreshShell(); Feedback.Text = LanguageManager.Get("RegistrationRemoved");
        });
        Footer(close, remove, settings, register);
        Activated += (_, _) => Refresh(); Refresh();
    }
    private void Refresh()
    {
        string? command = TppAssociation.RegisteredCommand();
        var status = command is null ? LanguageManager.Get("NotRegistered") : LanguageManager.Get("Registered");
        if (command is not null && TppAssociation.Executable is { } exe && !command.Equals($"\"{exe}\" \"%1\"", StringComparison.OrdinalIgnoreCase))
            status = LanguageManager.Get("RegisteredElsewhere");
        _state.Text = LanguageManager.Format("AssociationStatus", status, TppAssociation.IsOurDefault ? TppAssociation.Name : TppAssociation.DefaultName ?? LanguageManager.Get("DefaultNotSet"));
    }
    private void Attempt(Action action)
    {
        Feedback.Text = "";
        try { action(); Refresh(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        { Feedback.Text = LanguageManager.Get("OperationFailedPrefix") + ex.Message; }
    }
}
