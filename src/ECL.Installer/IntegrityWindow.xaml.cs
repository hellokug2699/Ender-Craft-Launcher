// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using Ecl.Deployment;

namespace Ecl.Installer;

public enum IntegrityDecision
{
    Cancel,
    Confirmed,
    Skipped,
}

public partial class IntegrityWindow : Window
{
    private readonly InstallerIntegrityResult _integrity;

    public IntegrityWindow(InstallerIntegrityResult integrity)
    {
        InitializeComponent();
        _integrity = integrity;
        FileText.Text = $"{integrity.FileName}（{integrity.Version ?? "版本未知"}）";
        // 不自动填入与 EXE 同目录的摘要；用户必须从官方 Release 独立取得并粘贴。
        OfficialHashText.Text = string.Empty;
        OfficialHashText.ToolTip = "粘贴对应版本 GitHub Release Notes 中列出的 64 位 SHA-256 摘要。";
        OfficialHashText.TextChanged += (_, _) => UpdateIntegrityState();
        LocalHashText.Text = integrity.LocalSha256;
        CommandText.Text = integrity.PowerShellCommand;
        StatusText.Text = integrity.Message;
        ConfirmButton.IsEnabled = false;
        UpdateIntegrityState();
        if (integrity.State == InstallerIntegrityState.Mismatch)
        {
            StatusBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "MdErrorContainerBrush");
            StatusBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "MdOutlineErrorBrush");
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MdErrorBrush");
        }
    }

    public IntegrityDecision Decision { get; private set; } = IntegrityDecision.Cancel;

    private void UpdateIntegrityState()
    {
        var officialHash = OfficialHashText.Text.Trim();
        var validFormat = officialHash.Length == 64 && officialHash.All(Uri.IsHexDigit);
        var matches = validFormat &&
                      string.Equals(officialHash, _integrity.LocalSha256, StringComparison.OrdinalIgnoreCase);
        ConfirmButton.IsEnabled = matches;

        if (matches)
        {
            StatusText.Text = "官方摘要与本机文件 SHA-256 一致，可以继续安装。";
            StatusBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "MdSuccessContainerBrush");
            StatusBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "MdOutlineSuccessBrush");
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MdSuccessBrush");
        }
        else if (officialHash.Length > 0)
        {
            StatusText.Text = validFormat
                ? "摘要不匹配。请取消安装并重新从官方 Release 下载。"
                : "摘要格式无效：需要 64 位十六进制 SHA-256。";
            StatusBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "MdErrorContainerBrush");
            StatusBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "MdOutlineErrorBrush");
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MdErrorBrush");
        }
        else
        {
            StatusText.Text = _integrity.Message;
            if (_integrity.State == InstallerIntegrityState.Mismatch)
            {
                StatusBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "MdErrorContainerBrush");
                StatusBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "MdOutlineErrorBrush");
                StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MdErrorBrush");
            }
            else
            {
                StatusBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "MdPrimaryContainerBrush");
                StatusBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "MdOutlinePrimaryBrush");
                StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MdOnSurfaceBrush");
            }
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmButton.IsEnabled)
        {
            return;
        }

        Decision = IntegrityDecision.Confirmed;
        DialogResult = true;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        var accepted = MessageBox.Show(
            this,
            "你尚未核对官方 SHA-256 摘要，确定跳过核对并继续安装吗？",
            "跳过完整性核对",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;
        if (!accepted)
        {
            return;
        }

        Decision = IntegrityDecision.Skipped;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Decision = IntegrityDecision.Cancel;
        DialogResult = false;
    }
}
