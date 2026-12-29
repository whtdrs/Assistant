using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class GithubProgramsPanel : UserControl
{
    public GithubProgramsPanel()
    {
        InitializeComponent();
    }

    private static void OpenOfficialPage(string url)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    private void SpicetifyRepository_Click(object sender, RoutedEventArgs e) =>
        OpenOfficialPage("https://github.com/spicetify");

    private void FaceitDownload_Click(object sender, RoutedEventArgs e) =>
        OpenOfficialPage("https://www.faceit.com/en/client");

    private void FaceitAcDownload_Click(object sender, RoutedEventArgs e) =>
        OpenOfficialPage("https://www.faceit.com/en/anti-cheat");
}
