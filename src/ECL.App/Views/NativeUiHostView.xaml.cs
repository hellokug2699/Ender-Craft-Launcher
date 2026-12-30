// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using Ecl.App.ViewModels;

namespace Ecl.App.Views;

/// <summary>
/// Native UI SDK v1.0–v1.2 真实 WPF 渲染宿主：按受校验的结构化块渲染基础控件与富媒体/3D/地图视图，
/// 按钮点击通过 <see cref="NativeUiHostViewModel.ExecuteBlockAsync"/> 路由回同一扩展。
/// </summary>
public partial class NativeUiHostView : UserControl
{
    public NativeUiHostView()
    {
        InitializeComponent();
    }

    private async void OnBlockButtonClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is NativeUiHostViewModel viewModel &&
            sender is FrameworkElement { DataContext: NativeUiHostBlock block })
        {
            await viewModel.ExecuteBlockAsync(block).ConfigureAwait(true);
        }
    }
}
