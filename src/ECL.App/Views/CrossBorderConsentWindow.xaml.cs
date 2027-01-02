// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using Ecl.App.ViewModels;

namespace Ecl.App.Views;

/// <summary>
/// 跨境数据传输告知与同意窗口：所有状态与持久化逻辑都在 <see cref="CrossBorderConsentViewModel"/> 中。
/// </summary>
public partial class CrossBorderConsentWindow : Window
{
    private readonly CrossBorderConsentViewModel _viewModel;

    public CrossBorderConsentWindow(CrossBorderConsentViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.Completed += OnCompleted;
        Closed += OnClosed;
    }

    private void OnClosed(object? sender, EventArgs e) => _viewModel.Completed -= OnCompleted;

    private void OnCompleted(object? sender, bool completed)
    {
        DialogResult = completed;
        Close();
    }
}
