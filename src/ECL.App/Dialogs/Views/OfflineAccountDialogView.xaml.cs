// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using Ecl.App.Dialogs.ViewModels;

namespace Ecl.App.Dialogs.Views;

public partial class OfflineAccountDialogView : UserControl
{
    public OfflineAccountDialogView() => InitializeComponent();

    private async void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is OfflineAccountDialogViewModel viewModel)
        {
            await viewModel.SubmitAsync();
        }
    }
}
