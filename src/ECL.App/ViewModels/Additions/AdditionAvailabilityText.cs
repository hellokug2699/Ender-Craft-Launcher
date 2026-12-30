// SPDX-License-Identifier: GPL-3.0-only

using Ecl.App.Services;
using Ecl.Core.Localization;

namespace Ecl.App.ViewModels;

/// <summary>扩展功能页共用的真实状态文案；只描述安装记录与授权事实。</summary>
internal static class AdditionAvailabilityText
{
    public static string Describe(AdditionFeatureState state, ILocalizer localizer)
    {
        if (!state.Installed)
        {
            return localizer.Get("additions.page.state.notInstalled");
        }

        if (!state.Enabled)
        {
            return localizer.Get("additions.page.state.disabled");
        }

        if (!state.RequiredCapabilitiesGranted)
        {
            return localizer.Get("additions.page.state.missingCapabilities");
        }

        return localizer.Get("additions.page.state.ready");
    }
}
