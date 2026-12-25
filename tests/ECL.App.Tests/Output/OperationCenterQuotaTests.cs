// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ecl.App.Shell.Output;
using Ecl.App.Tests.Support;
using Ecl.App.ViewModels;
using Ecl.Core.Localization;
using Ecl.Operations;
using Xunit;

namespace Ecl.App.Tests.Output;

public sealed class OperationCenterQuotaTests
{
    [Fact]
    public void QuotaFailureIsLocalizedAndOffersNoRetry()
    {
        var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
        var item = new OperationCenterViewModel.OperationItemViewModel(
            Guid.NewGuid(),
            _ => false,
            _ => Task.FromResult(false),
            localizer);
        var now = DateTimeOffset.UtcNow;
        var snapshot = new OperationSnapshot
        {
            Id = item.Id,
            Kind = OperationKind.Install,
            Title = "demo",
            State = OperationState.Failed,
            Error = OperationErrors.FromCode(
                "curseforge.quota_exhausted",
                "raw upstream response"),
            CanRetry = false,
            StartedAt = now,
            UpdatedAt = now,
        };

        item.Apply(snapshot, localizer);

        Assert.False(item.CanRetry);
        Assert.Contains("今日请求额度已经用完", item.DiagnosticText);
        Assert.Contains("已安装内容", item.DiagnosticText);
        Assert.DoesNotContain("raw upstream response", item.DiagnosticText);
    }

    [Fact]
    public void QuotaFailureIsRenderedByTheRealTaskPanel()
    {
        using var ui = new UiThread();
        ui.Invoke(() => TestApplication.Run(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            var snapshot = new OperationSnapshot
            {
                Id = id,
                Kind = OperationKind.Install,
                Title = "CurseForge demo",
                State = OperationState.Failed,
                Error = OperationErrors.FromCode(
                    "curseforge.quota_exhausted",
                    "raw upstream response"),
                CanRetry = false,
                StartedAt = now,
                UpdatedAt = now,
            };
            var localizer = new JsonLocalizer(CultureInfo.GetCultureInfo("zh-CN"));
            var operations = new OperationCenterViewModel(
                new StubOperationService([snapshot]),
                localizer);
            using var buffer = new AppLogBuffer();
            using var panel = new OutputPanelViewModel(
                operations,
                buffer,
                System.Windows.Threading.Dispatcher.CurrentDispatcher,
                localizer);
            var view = new OutputPanelView { DataContext = panel };

            view.Measure(new Size(1000, 400));
            view.Arrange(new Rect(0, 0, 1000, 400));
            view.UpdateLayout();

            var renderedText = string.Join(
                Environment.NewLine,
                Descendants<TextBlock>(view).Select(textBlock => textBlock.Text));
            var operation = Assert.Single(operations.RecentOperations);
            Assert.False(operation.CanRetry);
            Assert.Contains("CurseForge 今日请求额度已经用完", renderedText);
            Assert.Contains("已安装内容", renderedText);
            Assert.DoesNotContain("raw upstream response", renderedText);
        }));
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in Descendants<T>(child))
            {
                yield return descendant;
            }
        }
    }
}
