// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text;
using System.Windows;
using Ecl.Deployment;
using Microsoft.Win32;

namespace Ecl.Installer;

public partial class NoticesWindow : Window
{
    public NoticesWindow()
    {
        InitializeComponent();
        NoticesBox.Text = EmbeddedNoticeCatalog.ReadAll(
            typeof(App).Assembly,
            typeof(EmbeddedNoticeCatalog).Assembly);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "保存许可证与第三方通知",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            FileName = "ECL-Licenses-and-Notices.txt",
            AddExtension = true,
            DefaultExt = ".txt",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, NoticesBox.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            MessageBox.Show(
                this,
                "许可证与第三方通知已保存。",
                "ECL Installer",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                this,
                $"无法保存通知：{exception.Message}",
                "ECL Installer",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
