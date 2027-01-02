// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Media;
using Ecl.App.Services;
using Ecl.App.ViewModels;
using Ecl.Minecraft.World;

namespace Ecl.App.Views;

public partial class WorldWorkbenchWindow : Window
{
    private readonly WorldWorkbenchViewModel _viewModel;

    public WorldWorkbenchWindow(
        WorldWorkbenchService service,
        IDialogService dialogs,
        string instanceId,
        string instanceName,
        Func<Ecl.Minecraft.Launch.QuickPlayTarget, Task>? launchQuickPlay = null)
    {
        InitializeComponent();
        _viewModel = new WorldWorkbenchViewModel(service, dialogs, instanceId, instanceName, launchQuickPlay);
        DataContext = _viewModel;
        Loaded += async (_, _) => await _viewModel.InitializeAsync();
    }

    private void OnMapZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MapImageElement is null)
        {
            return;
        }

        MapImageElement.LayoutTransform = new ScaleTransform(e.NewValue, e.NewValue);
    }
}
