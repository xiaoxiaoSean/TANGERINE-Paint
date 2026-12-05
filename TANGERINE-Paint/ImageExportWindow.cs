using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TANGERINE_Paint;

internal sealed class ImageExportWindow : PaintDialog
{
    private readonly int _originalWidth, _originalHeight;
    private readonly ComboBox _format = new() { ItemsSource = ImageExport.Formats, SelectedIndex = 0 };
    private readonly ComboBox _compression = new() { SelectedIndex = 0 };
    private readonly TextBox _width = Field(), _height = Field(), _dpi = Field(), _quality = Field();
    private readonly CheckBox _lockRatio = new() { Content = LanguageManager.Get("LockAspect"), IsChecked = true, Margin = new Thickness(0, 0, 0, 9) };
    private readonly StackPanel _jpegPane, _tiffPane;
    private bool _syncing, _heightEditedLast;
    private static TextBox Field() => new() { Padding = new Thickness(6, 4, 6, 4), MaxLength = 10 };
    public ExportOptions? Options { get; private set; }

    public ImageExportWindow(PaintImage image) : base(LanguageManager.Get("ExportImage"), LanguageManager.Get("ExportDescription"))
    {
        _originalWidth = image.Width; _originalHeight = image.Height;
        var defaults = ImageExport.Defaults(image);
        Label(LanguageManager.Get("FormatLabel"), _format);
        var size = new Grid();
        size.ColumnDefinitions.Add(new()); size.ColumnDefinitions.Add(new());
        var widthPane = Parameter(LanguageManager.Get("WidthPixelsLabel"), _width);
        widthPane.Margin = new Thickness(0, 0, 8, 0);
        var heightPane = Parameter(LanguageManager.Get("HeightPixelsLabel"), _height);
        heightPane.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(heightPane, 1);
        size.Children.Add(widthPane); size.Children.Add(heightPane); Body.Children.Add(size);
        Body.Children.Add(_lockRatio);
        Label(LanguageManager.Get("DpiLabel"), _dpi);
        _jpegPane = Parameter(LanguageManager.Get("QualityLabel"), _quality);
        _compression.Items.Add(new ComboBoxItem { Content = LanguageManager.Get("Lzw"), Tag = TiffCompression.Lzw });
        _compression.Items.Add(new ComboBoxItem { Content = LanguageManager.Get("NoCompression"), Tag = TiffCompression.None });
        _tiffPane = Parameter(LanguageManager.Get("CompressionLabel"), _compression);
        Body.Children.Add(_jpegPane); Body.Children.Add(_tiffPane); Body.Children.Add(Feedback);
        _width.Text = Text(defaults.Width); _height.Text = Text(defaults.Height);
        _dpi.Text = Text(defaults.Dpi); _quality.Text = Text(defaults.Quality);
        _compression.SelectedIndex = 0;
        _format.SelectionChanged += (_, _) => ShowFormatParameters();
        _width.TextChanged += (_, _) => DimensionChanged(heightWasEdited: false);
        _height.TextChanged += (_, _) => DimensionChanged(heightWasEdited: true);
        _lockRatio.Checked += (_, _) => DimensionChanged(_heightEditedLast);
        _dpi.TextChanged += (_, _) => Feedback.Text = "";
        _quality.TextChanged += (_, _) => Feedback.Text = "";
        ShowFormatParameters();
        var cancel = Button(LanguageManager.Get("Cancel")); cancel.IsCancel = true;
        var export = Button(LanguageManager.Get("ChooseSaveLocation"), true);
        export.Click += (_, _) => Apply();
        Footer(cancel, export);
        Loaded += (_, _) => _format.Focus();
    }

    private static StackPanel Parameter(string title, Control field)
    {
        var panel = new StackPanel();
        panel.Children.Add(new Label { Content = title, Target = field, Padding = new Thickness(0, 0, 0, 4) });
        field.Margin = new Thickness(0, 0, 0, 9); panel.Children.Add(field);
        AutomationProperties.SetName(field, title.Replace("_", ""));
        return panel;
    }
    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);
    private void ShowFormatParameters()
    {
        var format = ((ExportFormatInfo)_format.SelectedItem).Format;
        _jpegPane.Visibility = format == ExportFormat.Jpeg ? Visibility.Visible : Visibility.Collapsed;
        _tiffPane.Visibility = format == ExportFormat.Tiff ? Visibility.Visible : Visibility.Collapsed;
        Feedback.Text = "";
    }
    private void DimensionChanged(bool heightWasEdited)
    {
        if (_syncing) return;
        _heightEditedLast = heightWasEdited;
        Feedback.Text = "";
        if (_lockRatio.IsChecked != true) return;
        var (from, to, fromSize, toSize) = heightWasEdited
            ? (_height, _width, _originalHeight, _originalWidth) : (_width, _height, _originalWidth, _originalHeight);
        if (!Number(from.Text, out int value) || value < 1) return;
        _syncing = true;
        try { double scaled = Math.Round((double)value * toSize / fromSize, MidpointRounding.AwayFromZero); to.Text = scaled > int.MaxValue ? "" : Text(Math.Max(1, (int)scaled)); }
        finally { _syncing = false; }
    }
    private void Apply()
    {
        var format = ((ExportFormatInfo)_format.SelectedItem).Format;
        int quality = 92;
        if (!Number(_width.Text, out int w) || !Number(_height.Text, out int h) || !Number(_dpi.Text, out int dpi) ||
            (format == ExportFormat.Jpeg && !Number(_quality.Text, out quality)))
        {
            Feedback.Text = LanguageManager.Get("EnterIntegers");
            return;
        }
        var compression = (TiffCompression)((ComboBoxItem)_compression.SelectedItem).Tag;
        var options = new ExportOptions(format, w, h, dpi, quality, compression);
        if (ImageExport.Validate(options) is { } error) { Feedback.Text = error; return; }
        Options = options; DialogResult = true;
    }
}
