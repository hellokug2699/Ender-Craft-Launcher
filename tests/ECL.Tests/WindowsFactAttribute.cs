// SPDX-License-Identifier: GPL-3.0-or-later

using Xunit;

namespace Ecl.Tests;

/// <summary>
/// Windows-only 测试。ECL 只发布 Windows 版，以下前提在 Linux 上不成立，Linux 前置
/// 验证应跳过而不是让其失败；Windows Release 作业仍完整运行这些测试。
///
/// 适用场景：盘符/卷根与保留设备名、<c>dotnet.exe</c> 进程路径解析、只读属性阻止删除、
/// 跨进程锁文件（产品在非 Windows 上明确关闭），以及依赖 Windows 绝对路径的脱敏断言。
/// 纯路径拼接逻辑应改用 <see cref="System.IO.Path.Combine"/> 保持跨平台，不要用本 trait 回避。
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows-only filesystem/path semantics; covered by the Windows release validation job.";
        }
    }
}
