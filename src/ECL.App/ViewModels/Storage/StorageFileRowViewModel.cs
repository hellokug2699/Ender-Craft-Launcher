// SPDX-License-Identifier: GPL-3.0-only

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ecl.App.Services;
using Ecl.Core.Localization;
using Ecl.Minecraft.Storage;

namespace Ecl.App.ViewModels.Storage;

/// <summary>
/// 存储分类表格中的一行。复选框只对白名单内的项目启用；清理建议分为绿色的推荐清理、
/// 黄色的谨慎清理与红色的不可清理。其他运行状态显示中性原因，不伪装成可清理项目。
/// </summary>
public sealed partial class StorageFileRowViewModel : ObservableObject
{
    private readonly ILocalizer _localizer;
    private readonly Action<StorageFileEntry>? _openSavesFolder;

    public StorageFileRowViewModel(
        StorageFileEntry entry,
        ILocalizer localizer,
        Action<StorageFileEntry>? openSavesFolder = null)
    {
        Entry = entry;
        _localizer = localizer;
        _openSavesFolder = openSavesFolder;
    }

    public StorageFileEntry Entry { get; }

    public string FileName => Entry.FileName;

    /// <summary>世界存档条目显示“文件夹”，普通日志/截图等条目留空。</summary>
    public string KindTag => Entry.IsDirectory ? _localizer.Get("storage.item.folder") : string.Empty;

    public bool HasKindTag => Entry.IsDirectory;

    public string OwnerText => Entry.Owner ?? string.Empty;

    public string SizeText => Entry.Size is { } size
        ? StorageSizeFormatter.FormatBytes(size)
        : _localizer.Get("storage.sizeUnknown");

    public long? Size => Entry.Size;

    public bool IsSelectable => Entry.CanClean;

    /// <summary>每个存档行使用自己的“打开存档文件夹”动作；普通文件行仍使用复选框。</summary>
    public bool IsSaveFolderAction =>
        Entry.IsDirectory && string.Equals(Entry.CategoryId, "instance.saves", StringComparison.Ordinal);

    [RelayCommand]
    private void OpenSavesFolder()
    {
        if (IsSaveFolderAction)
        {
            _openSavesFolder?.Invoke(Entry);
        }
    }

    /// <summary>供 XAML 触发器选择语义色：recommended / caution / blocked / neutral。</summary>
    public string SuggestionTone
    {
        get
        {
            if (!Entry.CanClean)
            {
                return string.Equals(Entry.CategoryId, "instance.saves", StringComparison.Ordinal)
                    ? "blocked"
                    : "neutral";
            }

            return Entry.Risk == StorageRiskLevel.Caution ? "caution" : "recommended";
        }
    }

    public string SuggestionText => SuggestionTone switch
    {
        "recommended" => _localizer.Get("storage.suggestion.recommended"),
        "caution" => _localizer.Get("storage.suggestion.caution"),
        "blocked" => _localizer.Get("storage.suggestion.blocked"),
        _ => _localizer.Get("storage.protection." + (Entry.ProtectionReason ?? "userData")),
    };

    public bool HasSuggestion => true;

    public StorageRiskLevel Risk => Entry.Risk;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _progressKind = "idle";

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressVisible;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    public void BeginProgress()
    {
        ProgressKind = "running";
        ProgressValue = 0;
        IsProgressVisible = true;
        ErrorText = string.Empty;
        HasError = false;
    }

    public void CompleteProgress(bool success, string? reason)
    {
        ProgressKind = success ? "success" : "failed";
        ProgressValue = 100;
        IsProgressVisible = true;
        ErrorText = success
            ? string.Empty
            : _localizer.Get("storage.delete.reasonPrefix", reason ?? string.Empty);
        HasError = !success;
    }

    public void ResetProgress()
    {
        ProgressKind = "idle";
        ProgressValue = 0;
        IsProgressVisible = false;
        ErrorText = string.Empty;
        HasError = false;
    }
}
