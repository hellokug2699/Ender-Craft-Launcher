// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using Ecl.App.Services.Downloads;

namespace Ecl.App.Views;

public partial class DownloadTasksWindow : Window
{
    public DownloadTasksWindow(IDownloadTaskManager manager)
    {
        InitializeComponent();
        DataContext = manager;
    }
}
