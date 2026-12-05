using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace TANGERINE_Paint;

public partial class MainWindow : Window
{
    private readonly PaintSession _paint;
    private readonly McpHost _server;
    private int _preferredPort;
    private McpSettingsWindow? _settings;
    private SystemOperationsWindow? _system;
    private Guid? _shownDocument;
    private bool _exitReady, _closing, _exporting;
    public static RoutedUICommand ExportImageCommand { get; } = new(LanguageManager.Get("ExportImage"), nameof(ExportImageCommand), typeof(MainWindow));
    private static readonly Brush Online = MakeBrush(129, 214, 162), Offline = MakeBrush(165, 145, 157);
    private static string ProjectFilter => LanguageManager.Get("ProjectFilter");
    private static Brush MakeBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue)); brush.Freeze(); return brush;
    }

    public MainWindow()
    {
        InitializeComponent();
        Icon = AppIdentity.Logo;
        PopulateLanguageMenu();
        PreviewKeyDown += PanCanvasWithArrow;
        _paint = new(Dispatcher) { Workspace = WorkspaceAccess.Load() };
        _server = new(_paint);
        _preferredPort = PortPreference.Load();
        _paint.Changed += Refresh;
        _server.Changed += Refresh;
        Bind(ApplicationCommands.New, NewProject, () => true, Key.N, ModifierKeys.Control);
        Bind(ApplicationCommands.Open, OpenProject, () => true, Key.O, ModifierKeys.Control);
        Bind(ApplicationCommands.Save, () => SaveProject(false), () => _paint.Image is not null, Key.S, ModifierKeys.Control);
        Bind(ApplicationCommands.SaveAs, () => SaveProject(true), () => _paint.Image is not null, Key.S, ModifierKeys.Control | ModifierKeys.Shift);
        InputBindings.Add(new KeyBinding(ExportImageCommand, Key.E, ModifierKeys.Control));
        CommandBindings.Add(new CommandBinding(ExportImageCommand, async (_, _) => await ExportImage(), (_, e) =>
        {
            e.CanExecute = _paint.Image is not null && !_exporting && !_paint.FileBusy && !_closing;
            e.Handled = true;
        }));
        _paint.Replace(PaintImage.Blank(1280, 720), null);
    }

    private void PopulateLanguageMenu()
    {
        LanguageMenu.Items.Clear();
        Add(null, LanguageManager.Get("FollowSystem"));
        LanguageMenu.Items.Add(new Separator());
        foreach (var language in LanguageManager.Supported) Add(language.Code, language.NativeName);

        void Add(string? code, string label)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, Style = (Style)FindResource("SubMenu"),
                IsChecked = string.Equals(code, LanguageManager.Preference, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) =>
            {
                try
                {
                    if (!string.Equals(code, LanguageManager.Preference, StringComparison.OrdinalIgnoreCase))
                    {
                        LanguageManager.SavePreference(code);
                        MessageBox.Show(this, LanguageManager.Get("LanguageRestart"), LanguageManager.Get("Language"), MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Error(LanguageManager.Get("LanguageSaveFailed"), ex); }
                finally { PopulateLanguageMenu(); }
            };
            LanguageMenu.Items.Add(item);
        }
    }

    private void PanCanvasWithArrow(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        if (e.OriginalSource is TextBox or Slider or MenuItem or Menu or ComboBox or System.Windows.Controls.Primitives.ScrollBar) return;
        if (Board.PanWithKey(e.Key)) e.Handled = true;
    }

    private void Bind(RoutedCommand command, Func<Task> action, Func<bool> enabled, Key key, ModifierKeys mods)
    {
        InputBindings.Add(new KeyBinding(command, key, mods));
        CommandBindings.Add(new CommandBinding(command, async (_, _) => await FileAction(action), (_, args) =>
        {
            args.CanExecute = !_paint.FileBusy && !_closing && enabled(); args.Handled = true;
        }));
    }

    private void Refresh()
    {
        var image = _paint.Image;
        Board.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyBoard.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        var doc = _paint.GetState().DocumentId;
        Board.SetImage(image, _paint.Held, doc != _shownDocument);
        _shownDocument = doc;
        Title = image is null ? "TANGERINE Paint" : $"{(_paint.Path is null ? LanguageManager.Get("Untitled") : Path.GetFileName(_paint.Path))}{(_paint.Dirty ? " *" : "")} · {image.Width} × {image.Height} — TANGERINE Paint";
        AiStatusText.Text = _paint.AiStatus;
        ActivityText.Text = $"|{_paint.Activity}";
        StatusPanel.ToolTip = AiStatusText.Text + ActivityText.Text;
        AutomationProperties.SetHelpText(StatusPanel, (string)StatusPanel.ToolTip);
        StatusDot.Fill = _paint.ServerRunning ? Online : Offline;
        UnloadItem.IsEnabled = image is not null && !_paint.FileBusy && !_closing;
        StopButton.IsEnabled = _paint.ServerRunning && !_server.Busy;
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task FileAction(Func<Task> action)
    {
        if (_paint.FileBusy || _closing) return;
        _paint.SetFileBusy(true);
        try { await action(); }
        catch (Exception ex) { Error(LanguageManager.Get("ProjectFileFailed"), ex); }
        finally { _paint.SetFileBusy(false); }
    }

    private async Task NewProject()
    {
        var dialog = new CanvasSizeWindow { Owner = this };
        if (dialog.ShowDialog() != true || !await CanDiscard()) return;
        var image = PaintImage.Blank(dialog.CanvasWidth, dialog.CanvasHeight);
        _paint.Replace(image, null);
    }

    private async Task OpenProject()
    {
        var dialog = new OpenFileDialog { Filter = ProjectFilter, DefaultExt = ".tpp", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        // Validate before offering to replace the current document, even when it is dirty.
        bool wasDirty = _paint.Dirty;
        var candidate = await Task.Run(() => ProjectFile.Open(dialog.FileName));
        if (!await CanDiscard()) return;
        if (_paint.Image is { } saved && !_paint.Dirty && _paint.Path is { } savedPath &&
            string.Equals(savedPath, dialog.FileName, StringComparison.OrdinalIgnoreCase) && wasDirty)
            candidate = saved; // The confirmation may have just saved over the selected file.
        _paint.Replace(candidate, dialog.FileName);
    }

    private async Task<bool> SaveProject(bool saveAs)
    {
        if (_paint.Image is not { } image) return false;
        string? path = _paint.Path;
        if (path is null || saveAs)
        {
            var dialog = new SaveFileDialog { Filter = ProjectFilter, DefaultExt = ".tpp", AddExtension = true, OverwritePrompt = true,
                FileName = path is null ? (LanguageManager.Get("Untitled") + ".tpp") : Path.GetFileName(path), InitialDirectory = path is null ? "" : Path.GetDirectoryName(path) };
            if (dialog.ShowDialog(this) != true) return false;
            path = dialog.FileName;
            if (!string.Equals(Path.GetExtension(path), ".tpp", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, LanguageManager.Get("ProjectExtensionRequired"), LanguageManager.Get("SaveTpp"), MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
        }
        await Task.Run(() => ProjectFile.Save(path, image));
        _paint.Saved(path);
        return true;
    }

    private async Task ExportImage()
    {
        if (_paint.Image is not { } image || _exporting || _paint.FileBusy || _closing) return;
        // Take the committed snapshot when the command is opened; drawing can continue independently.
        _exporting = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var settings = new ImageExportWindow(image) { Owner = this };
            if (settings.ShowDialog() != true || settings.Options is not { } options) return;
            var format = ImageExport.Formats.Single(f => f.Format == options.Format);
            var projectPath = _paint.Path;
            var dialog = new SaveFileDialog
            {
                Title = LanguageManager.Get("SaveExport"),
                Filter = format.Filter,
                DefaultExt = format.Extension,
                AddExtension = true,
                OverwritePrompt = true,
                FileName = (projectPath is null ? LanguageManager.Get("Untitled") : Path.GetFileNameWithoutExtension(projectPath)) + format.Extension,
                InitialDirectory = projectPath is null ? "" : Path.GetDirectoryName(projectPath)
            };
            while (dialog.ShowDialog(this) == true)
            {
                var path = dialog.FileName;
                if (!format.Accepts(path))
                {
                    MessageBox.Show(this, LanguageManager.Format("ExportExtensionRequired", format.Label), LanguageManager.Get("ExportImage"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    continue;
                }
                if (projectPath is not null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, LanguageManager.Get("ExportCannotOverwriteProject"), LanguageManager.Get("ExportImage"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    continue;
                }
                await Task.Run(() => ImageExport.Save(path, image, options));
                break;
            }
        }
        catch (Exception ex) { Error(LanguageManager.Get("ExportFailed"), ex); }
        finally { _exporting = false; CommandManager.InvalidateRequerySuggested(); }
    }

    private async Task<bool> CanDiscard()
    {
        if (!_paint.Dirty) return true;
        var confirm = new UnsavedWindow { Owner = this };
        confirm.ShowDialog();
        return confirm.Choice switch
        {
            UnsavedChoice.Discard => true,
            UnsavedChoice.Save => await SaveProject(false),
            _ => false
        };
    }

    private async void UnloadClick(object sender, RoutedEventArgs e) => await FileAction(async () =>
    {
        if (await CanDiscard()) _paint.Replace(null, null);
    });

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_settings is not null) { _settings.Activate(); return; }
        _settings = new(_server, _preferredPort, port => _preferredPort = port, _paint) { Owner = this };
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
    }

    private void AboutClick(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void SystemClick(object sender, RoutedEventArgs e)
    {
        if (_system is not null) { _system.Activate(); return; }
        _system = new() { Owner = this };
        _system.Closed += (_, _) => _system = null;
        _system.Show();
    }

    internal Task OpenStartupProject(string path) => FileAction(async () =>
    {
        var candidate = await Task.Run(() => ProjectFile.Open(path));
        if (await CanDiscard()) _paint.Replace(candidate, System.IO.Path.GetFullPath(path));
    });

    private async void StopClick(object sender, RoutedEventArgs e)
    {
        try { await _server.Stop(); }
        catch (Exception ex) { Error(LanguageManager.Get("McpStopFailed"), ex); }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _exitReady) return;
        e.Cancel = true;
        if (_closing || _exporting || _paint.FileBusy || _server.Busy) return;
        _closing = true;
        _paint.SetFileBusy(true);
        // Defer even when all following awaits complete synchronously: the current Close event must unwind first.
        await System.Windows.Threading.Dispatcher.Yield();
        try
        {
            if (!await CanDiscard()) return;
            await _server.Stop();
            _exitReady = true;
            Close();
        }
        catch (Exception ex) { Error(LanguageManager.Get("ExitFailed"), ex); }
        finally { if (!_exitReady) { _closing = false; _paint.SetFileBusy(false); } }
    }

    private void Error(string text, Exception ex) => MessageBox.Show(this, ex.Message, text, MessageBoxButton.OK, MessageBoxImage.Error);
}
