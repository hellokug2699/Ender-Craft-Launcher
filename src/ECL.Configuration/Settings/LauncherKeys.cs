// SPDX-License-Identifier: GPL-3.0-only

namespace Ecl.Configuration.Settings;

/// <summary>
/// 主程序设置与桌面生命周期相关的全局配置键（F-12）。
///
/// 这些键只在设置元数据中登记，具体呈现由设置中心“常规”页负责（本切片不修改页面）。
/// 键本身承载真实语义：自动启动注册、关闭/最小化行为、更新检查周期、通知开关与
/// “普通操作二次确认 / 成功结果弹窗自动关闭”策略，都不是占位开关。
///
/// <see cref="UpdateLastCheckedAt"/> 与 <see cref="UpdateLastCheckedChannel"/> 是调度器写入的
/// 内部状态（<c>IsHidden</c>），只用于判断“是否到期”和“通道是否变化”，不是用户偏好。
/// </summary>
public static class LauncherKeys
{
    /// <summary>是否在 Windows 登录时启动 ECL（真实写入 HKCU Run 项）。</summary>
    public const string StartWithWindows = "launcher.startWithWindows";

    /// <summary>登录启动时直接最小化到托盘，而不是显示主窗口。</summary>
    public const string StartMinimizedToTray = "launcher.startMinimizedToTray";

    /// <summary>启动后是否回到主页工作区。</summary>
    public const string ShowHomeOnStartup = "launcher.showHomeOnStartup";

    /// <summary>点击主窗口关闭按钮时的行为。</summary>
    public const string CloseButtonAction = "launcher.closeButtonAction";

    /// <summary>点击最小化按钮时的行为。</summary>
    public const string MinimizeAction = "launcher.minimizeAction";

    /// <summary>关闭主窗口前是否确认（普通确认，默认开启）。</summary>
    public const string ConfirmOnClose = "launcher.confirmOnClose";

    /// <summary>启动后自动检查更新的周期。</summary>
    public const string UpdateCheckInterval = "launcher.updateCheckInterval";

    public const string NotifyTaskCompleted = "launcher.notifyTaskCompleted";

    public const string NotifyTaskFailed = "launcher.notifyTaskFailed";

    /// <summary>后台任务状态变化（暂停、停滞、重试）是否提示；不是任务完成的替代。</summary>
    public const string NotifyBackgroundTasks = "launcher.notifyBackgroundTasks";

    /// <summary>操作提示（Hint 类通知）是否显示。</summary>
    public const string ShowOperationHints = "launcher.showOperationHints";

    /// <summary>
    /// 普通操作（可逆、非破坏性）是否需要二次确认。
    /// 强制确认（删除托管数据、吊销信任等）不受该开关影响。
    /// </summary>
    public const string ConfirmOrdinaryActions = "launcher.confirmOrdinaryActions";

    /// <summary>成功结果弹窗是否在短时间后自动关闭；关键结果永远等待用户。</summary>
    public const string AutoCloseSuccessDialogs = "launcher.autoCloseSuccessDialogs";

    /// <summary>最近一次成功更新检查的时间（UTC，往返格式）。内部调度状态。</summary>
    public const string UpdateLastCheckedAt = "launcher.update.lastCheckedAt";

    /// <summary>最近一次成功更新检查使用的通道值（原始设置值）。内部调度状态。</summary>
    public const string UpdateLastCheckedChannel = "launcher.update.lastCheckedChannel";

    /// <summary>是否启用自动检查更新（既有键，调度器与关于页共用）。</summary>
    public const string CheckUpdates = "launcher.checkUpdates";

    /// <summary>发现新版本时是否自动下载并准备更新（重启后生效）。</summary>
    public const string AutoUpdate = "launcher.autoUpdate";

    /// <summary>更新通道（既有键）。</summary>
    public const string UpdateChannel = "launcher.updateChannel";

    /// <summary>Right Auxiliary Rail 是否展开（ADR 0056 §4；Shell 布局偏好）。</summary>
    public const string AuxiliaryRailExpanded = "shell.auxiliaryRail.expanded";

    /// <summary>Right Auxiliary Rail 的活动模式（ADR 0056 §4；Shell 布局偏好）。</summary>
    public const string AuxiliaryRailMode = "shell.auxiliaryRail.mode";

    /// <summary>主题模式（ADR 0073 §2）；持久化 System/Light/Dark，不保存解析结果。</summary>
    public const string ThemeMode = "launcher.themeMode";

    /// <summary>3D 预览与光影预览首选图形后端（auto / vulkan / opengl / wpf）；按显卡探测能力决定可用项。</summary>
    public const string GraphicsBackend = "launcher.graphicsBackend";

    /// <summary>跨境数据传输告知与同意状态（unset / accepted / declined）。</summary>
    public const string CrossBorderConsentStatus = "privacy.crossBorderConsent.status";

    /// <summary>用户确认过的跨境数据传输告知书版本号。</summary>
    public const string CrossBorderConsentNoticeVersion = "privacy.crossBorderConsent.noticeVersion";

    /// <summary>用户做出跨境决定时绑定的安装实例 ID（OTA 保留、覆盖重装更新）。</summary>
    public const string CrossBorderConsentInstallId = "privacy.crossBorderConsent.installInstanceId";

    /// <summary>关闭按钮行为的规范值。</summary>
    public static class CloseButtonActions
    {
        public const string Ask = "ask";
        public const string MinimizeToTray = "minimizeToTray";
        public const string Exit = "exit";
    }

    /// <summary>最小化行为的规范值。</summary>
    public static class MinimizeActions
    {
        public const string Taskbar = "taskbar";
        public const string Tray = "tray";
    }

    /// <summary>更新检查周期的规范值；解析失败按 <see cref="Startup"/> 处理。</summary>
    public static class UpdateCheckIntervals
    {
        public const string Startup = "startup";
        public const string Daily = "daily";
        public const string Weekly = "weekly";
    }

    /// <summary>Right Auxiliary Rail 模式的规范值；解析失败按 Inspector 处理。</summary>
    public static class AuxiliaryRailModes
    {
        public const string Inspector = "inspector";
        public const string Tools = "tools";
    }

    /// <summary>主题模式的规范值（ADR 0073）；解析失败按 System 处理。</summary>
    public static class ThemeModes
    {
        public const string System = "system";
        public const string Light = "light";
        public const string Dark = "dark";
    }

    /// <summary>跨境数据传输同意状态的规范值。</summary>
    public static class CrossBorderConsentStatuses
    {
        public const string Unset = "unset";
        public const string Accepted = "accepted";
        public const string Declined = "declined";
    }

    /// <summary>图形渲染后端偏好的规范值；解析失败按 Auto 处理。</summary>
    public static class GraphicsBackends
    {
        public const string Auto = "auto";
        public const string Vulkan = "vulkan";
        public const string OpenGL = "opengl";
        public const string Wpf = "wpf";
    }
}
