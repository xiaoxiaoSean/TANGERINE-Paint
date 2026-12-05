using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace TANGERINE_Paint;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        Icon = LogoImage.Source = AppIdentity.Logo;
        ProductText.Text = AppIdentity.Product;
        FounderText.Text = LanguageManager.Format("AboutFounder", "xiaoxiaoSean");
        VersionText.Text = LanguageManager.Format("AboutVersion", AppIdentity.DisplayVersion);
        ProjectLink.NavigateUri = new Uri(AppIdentity.ProjectUrl);
        ProjectUrlText.Text = AppIdentity.ProjectUrl;
    }

    private void OpenProjectLink(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(AppIdentity.ProjectUrl) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { MessageBox.Show(this, ex.Message, LanguageManager.Get("AboutLinkFailed"), MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}
