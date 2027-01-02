// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Ecl.App.Shell;

/// <summary>全局命令面板（Ctrl+K）中的单条可执行项。</summary>
public sealed record CommandPaletteItem(
    string Id,
    string Category,
    string Title,
    string Subtitle,
    string Keywords,
    Action Execute);

/// <summary>
/// 全局命令面板（Ctrl+K）ViewModel：
/// 支持在任意页面模糊搜索并直达导航页、实例（打开工作区 / 直接启动）、工具中心扩展与设置子页。
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    private const int MaxVisibleResults = 14;

    private readonly Func<IReadOnlyList<CommandPaletteItem>> _sourceProvider;
    private IReadOnlyList<CommandPaletteItem> _snapshot = [];

    public CommandPaletteViewModel(Func<IReadOnlyList<CommandPaletteItem>> sourceProvider)
    {
        ArgumentNullException.ThrowIfNull(sourceProvider);
        _sourceProvider = sourceProvider;
    }

    public ObservableCollection<CommandPaletteItem> Results { get; } = [];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private CommandPaletteItem? _selectedItem;

    public bool HasResults => Results.Count > 0;

    public event EventHandler? Opened;

    [RelayCommand]
    public void Open()
    {
        _snapshot = _sourceProvider();
        Query = string.Empty;
        ApplyFilter();
        IsOpen = true;
        Opened?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    [RelayCommand]
    public void Close()
    {
        IsOpen = false;
        Query = string.Empty;
    }

    [RelayCommand]
    public void ExecuteItem(CommandPaletteItem? item)
    {
        var target = item ?? SelectedItem;
        if (target is null)
        {
            return;
        }

        Close();
        target.Execute();
    }

    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
        {
            SelectedItem = null;
            return;
        }

        var currentIndex = SelectedItem is null ? -1 : Results.IndexOf(SelectedItem);
        var nextIndex = currentIndex < 0
            ? (delta > 0 ? 0 : Results.Count - 1)
            : (currentIndex + delta + Results.Count) % Results.Count;
        SelectedItem = Results[nextIndex];
    }

    partial void OnQueryChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var trimmed = Query.Trim();
        var terms = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IEnumerable<CommandPaletteItem> matches;
        if (terms.Length == 0)
        {
            matches = _snapshot.Take(MaxVisibleResults);
        }
        else
        {
            matches = _snapshot
                .Select(item => (Item: item, Score: Score(item, terms)))
                .Where(scored => scored.Score > 0)
                .OrderByDescending(scored => scored.Score)
                .ThenBy(scored => scored.Item.Title, StringComparer.OrdinalIgnoreCase)
                .Take(MaxVisibleResults)
                .Select(scored => scored.Item);
        }

        Results.Clear();
        foreach (var item in matches)
        {
            Results.Add(item);
        }

        SelectedItem = Results.Count > 0 ? Results[0] : null;
        OnPropertyChanged(nameof(HasResults));
    }

    private static int Score(CommandPaletteItem item, string[] terms)
    {
        var score = 0;
        foreach (var term in terms)
        {
            var termScore = 0;
            if (item.Title.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 100;
            }
            else if (item.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 70;
            }
            else if (item.Category.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 50;
            }
            else if (item.Subtitle.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                     item.Keywords.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 35;
            }

            if (termScore == 0)
            {
                return 0;
            }

            score += termScore;
        }

        return score;
    }
}
