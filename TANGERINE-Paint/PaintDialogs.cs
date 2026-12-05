using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TANGERINE_Paint;

internal abstract class PaintDialog : Window
{
    protected StackPanel Body { get; } = new();
    protected TextBlock Feedback { get; } = new() { Foreground = new SolidColorBrush(Color.FromRgb(154, 47, 55)), TextWrapping = TextWrapping.Wrap };
    protected PaintDialog(string title, string subtitle)
    {
        Title = title; Icon = AppIdentity.Logo; Width = 456; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false; Background = new SolidColorBrush(Color.FromRgb(255, 250, 246));
        FontFamily = new("Segoe UI, Microsoft YaHei UI"); FontSize = 14;
        Body.Margin = new Thickness(24, 19, 24, 20); Content = Body;
        Body.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.SemiBold });
        Body.Children.Add(new TextBlock { Text = subtitle, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 14) });
    }

    protected static Button Button(string text, bool primary = false) => new()
    {
        Content = text, MinWidth = 82, MinHeight = 30, Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(8, 0, 0, 0),
        IsDefault = primary, Background = primary ? new SolidColorBrush(Color.FromRgb(255, 202, 166)) : SystemColors.ControlLightLightBrush
    };
    protected void Label(string text, Control control)
    {
        Body.Children.Add(new Label { Content = text, Target = control, Padding = new Thickness(0, 0, 0, 4) });
        control.Margin = new Thickness(0, 0, 0, 9); Body.Children.Add(control);
        AutomationProperties.SetName(control, text.Replace("_", ""));
    }
    protected void Footer(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var b in buttons) panel.Children.Add(b);
        Body.Children.Add(panel);
    }
    protected static bool Number(string text, out int value) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}

internal sealed class CanvasSizeWindow : PaintDialog
{
    public int CanvasWidth { get; private set; }
    public int CanvasHeight { get; private set; }
    public CanvasSizeWindow() : base(LanguageManager.Get("NewProject"), LanguageManager.Get("NewProjectDescription"))
    {
        var width = new TextBox { Text = "1280", MaxLength = 10, Padding = new Thickness(5) };
        var height = new TextBox { Text = "720", MaxLength = 10, Padding = new Thickness(5) };
        var presets = new ComboBox { ItemsSource = CanvasPreset.All, ToolTip = LanguageManager.Get("PresetHint") };
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedItem is not CanvasPreset preset) return;
            width.Text = preset.Width.ToString(CultureInfo.InvariantCulture); height.Text = preset.Height.ToString(CultureInfo.InvariantCulture);
        };
        void MatchPreset()
        {
            if (presets.SelectedItem is CanvasPreset p && (width.Text != p.Width.ToString(CultureInfo.InvariantCulture) ||
                height.Text != p.Height.ToString(CultureInfo.InvariantCulture))) presets.SelectedIndex = -1;
        }
        // Editing the fields is always allowed; the selector is just a quick fill.
        width.LostKeyboardFocus += (_, _) => MatchPreset();
        height.LostKeyboardFocus += (_, _) => MatchPreset();
        Label(LanguageManager.Get("SizePresetLabel"), presets);
        Label(LanguageManager.Get("WidthLabel"), width); Label(LanguageManager.Get("HeightLabel"), height);
        Body.Children.Add(Feedback);
        var cancel = Button(LanguageManager.Get("Cancel")); cancel.IsCancel = true;
        var create = Button(LanguageManager.Get("Create"), true);
        create.Click += (_, _) =>
        {
            if (!Number(width.Text, out int w) || !Number(height.Text, out int h) || !Raster.ValidSize(w, h))
            {
                Feedback.Text = LanguageManager.Get("InvalidCanvasSize"); return;
            }
            CanvasWidth = w; CanvasHeight = h; DialogResult = true;
        };
        Footer(cancel, create); Loaded += (_, _) => { width.Focus(); width.SelectAll(); };
    }
}

internal enum UnsavedChoice { Cancel, Discard, Save }
internal sealed class UnsavedWindow : PaintDialog
{
    public UnsavedChoice Choice { get; private set; }
    public UnsavedWindow() : base(LanguageManager.Get("SaveChanges"), LanguageManager.Get("UnsavedDescription"))
    {
        var cancel = Button(LanguageManager.Get("Cancel")); cancel.IsCancel = true;
        var discard = Button(LanguageManager.Get("Discard")); discard.Click += (_, _) => { Choice = UnsavedChoice.Discard; DialogResult = true; };
        var save = Button(LanguageManager.Get("Save"), true); save.Click += (_, _) => { Choice = UnsavedChoice.Save; DialogResult = true; };
        Footer(cancel, discard, save);
    }
}

internal sealed class McpSettingsWindow : PaintDialog
{
    private readonly McpHost _server;
    private readonly TextBox _port, _endpoint = new() { IsReadOnly = true, Padding = new Thickness(5) };
    private readonly TextBlock _state = new() { FontWeight = FontWeights.SemiBold };
    private readonly Button _start = Button(LanguageManager.Get("StartMcp"), true), _copy = Button(LanguageManager.Get("CopyAddress"));
    private bool _starting;

    public McpSettingsWindow(McpHost server, int preferredPort, Action<int> remember, PaintSession paint) : base(LanguageManager.Get("McpSettings"), LanguageManager.Get("McpSettingsDescription"))
    {
        _server = server;
        _port = new() { Text = preferredPort.ToString(CultureInfo.InvariantCulture), MaxLength = 5, Padding = new Thickness(5) };
        Label(LanguageManager.Get("PortLabel"), _port); Label(LanguageManager.Get("AddressLabel"), _endpoint);
        Body.Children.Add(_state);
        var workspace = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 7, 0, 0) };
        var overwrite = new CheckBox { Content = LanguageManager.Get("AllowOverwrite"), Margin = new(0, 5, 0, 5) };
        var choose = Button(LanguageManager.Get("ChooseWorkspace")); var revoke = Button(LanguageManager.Get("RevokeWorkspace"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal }; actions.Children.Add(choose); actions.Children.Add(revoke);
        Body.Children.Add(workspace); Body.Children.Add(overwrite); Body.Children.Add(actions); Body.Children.Add(Feedback);
        bool syncing = false;
        void RefreshWorkspace()
        {
            syncing = true;
            try
            {
                workspace.Text = LanguageManager.Format("WorkspaceDisplay", paint.Workspace.Root ?? LanguageManager.Get("NotAuthorized"));
                overwrite.IsEnabled = revoke.IsEnabled = paint.Workspace.Enabled; overwrite.IsChecked = paint.Workspace.AllowOverwrite;
            }
            finally { syncing = false; }
        }
        void UpdateWorkspace(WorkspaceAccess next)
        {
            if (paint.FileBusy) { Feedback.Text = LanguageManager.Get("WaitForFileOperation"); RefreshWorkspace(); return; }
            try
            {
                if (next.Enabled) using (next.Resolve(".tangerine-workspace-probe-" + Guid.NewGuid().ToString("N"))) { }
                WorkspaceAccess.Save(next); paint.Workspace = next; Feedback.Text = LanguageManager.Get("WorkspaceUpdated");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PaintError) { Feedback.Text = ex.Message; }
            RefreshWorkspace();
        }
        choose.Click += (_, _) =>
        {
            var folder = new Microsoft.Win32.OpenFolderDialog { Title = LanguageManager.Get("WorkspacePickerTitle"), InitialDirectory = paint.Workspace.Root ?? "" };
            if (folder.ShowDialog(this) == true) UpdateWorkspace(new(folder.FolderName));
        };
        revoke.Click += (_, _) => UpdateWorkspace(new());
        overwrite.Checked += (_, _) => { if (!syncing) UpdateWorkspace(paint.Workspace with { AllowOverwrite = true }); };
        overwrite.Unchecked += (_, _) => { if (!syncing) UpdateWorkspace(paint.Workspace with { AllowOverwrite = false }); };
        RefreshWorkspace();
        var close = Button(LanguageManager.Get("Close")); close.Click += (_, _) => Close();
        _copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(_endpoint.Text); Feedback.Text = LanguageManager.Get("AddressCopied"); }
            catch (System.Runtime.InteropServices.ExternalException) { Feedback.Text = LanguageManager.Get("ClipboardUnavailable"); }
        };
        _port.TextChanged += (_, _) => { Feedback.Text = ""; Refresh(); };
        _start.Click += async (_, _) =>
        {
            if (!Number(_port.Text, out int port) || port is < 1 or > 65535)
            {
                Feedback.Text = LanguageManager.Get("PortRange"); return;
            }
            _starting = true; Feedback.Text = "";
            try
            {
                await server.Start(port); remember(port);
                try { PortPreference.Save(port); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Feedback.Text = LanguageManager.Get("CannotRememberPort") + ex.Message; }
            }
            catch (Exception ex) { Feedback.Text = LanguageManager.Get("McpStartFailed") + ex.Message; }
            finally { _starting = false; Refresh(); }
        };
        Footer(close, _copy, _start);
        _server.Changed += Refresh;
        Closed += (_, _) => _server.Changed -= Refresh;
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape && !_starting) Close(); };
        Refresh();
    }
    protected override void OnClosing(CancelEventArgs e) { base.OnClosing(e); if (_starting) e.Cancel = true; }
    private void Refresh()
    {
        bool valid = Number(_port.Text, out int p) && p is >= 1 and <= 65535;
        _endpoint.Text = _server.Port is { } active ? McpHost.Address(active) : valid ? McpHost.Address(p) : "";
        _state.Text = _server.Busy ? _server.Port is null ? LanguageManager.Get("McpChangingState") : LanguageManager.Get("McpStarting") : _server.Port is null ? LanguageManager.Get("McpNotRunning") : LanguageManager.Get("McpRunning");
        _start.IsEnabled = _port.IsEnabled = !_server.Busy && _server.Port is null;
        _copy.IsEnabled = _server.Port is not null && !_server.Busy;
    }
}
