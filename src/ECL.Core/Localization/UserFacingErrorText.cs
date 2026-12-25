// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Core.Localization;

/// <summary>
/// 为跨入口共享的领域错误选择当前语言文案。调用者只按稳定错误码选择文案，
/// 不解析 HTTP 原始响应或异常文本。
/// </summary>
public static class UserFacingErrorText
{
    public static string Format(ILocalizer localizer, EclError? error, string fallback = "")
    {
        if (error?.Code == "curseforge.quota_exhausted")
        {
            return localizer.Get("errors.curseforge.quota_exhausted");
        }

        return string.IsNullOrWhiteSpace(error?.Message) ? fallback : error.Message;
    }

    public static string Format(ILocalizer localizer, string? code, string? message, string fallback = "") =>
        Format(localizer, string.IsNullOrWhiteSpace(code) ? null : new EclError(code, message ?? string.Empty), fallback);
}
