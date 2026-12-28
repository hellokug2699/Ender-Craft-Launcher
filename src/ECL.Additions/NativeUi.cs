// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using Ecl.Core;

namespace Ecl.Additions;

/// <summary>Native UI SDK 基础节点：由宿主校验并映射为原生控件，Addition 不能注入任意 XAML/WebView/脚本。</summary>
public sealed record NativeUiNode(
    string Type,
    string? Id = null,
    string? Title = null,
    string? Text = null,
    string? Label = null,
    string? Placeholder = null,
    string? Command = null,
    string? Value = null,
    IReadOnlyList<string>? Items = null,
    IReadOnlyList<NativeUiNode>? Children = null);

/// <summary>Native UI SDK 基础文档：单个 page 根与有界原生组件树。</summary>
public sealed record NativeUiDocument(string Title, IReadOnlyList<NativeUiNode> Children);

/// <summary>Native UI SDK 版本与宿主能力协商基线（ADR 0055 §6）。</summary>
public static class NativeUiSdk
{
    public const string ApiVersion = "1.0.0";
    public const int MaxNodes = 300;
    public const int MaxDepth = 10;
    public const int MaxTitleLength = 120;
    public const int MaxTextLength = 2000;
    public const int MaxLabelLength = 200;
    public const int MaxInputValueLength = 2000;
    public const int MaxListItems = 200;
    public const int MaxListItemLength = 500;
    public const int MaxCommandLength = 48;

    public static IReadOnlyList<string> SupportedNodeTypes { get; } =
        ["page", "section", "text", "list", "input", "button"];
}

/// <summary>
/// Native UI Host 的声明式文档校验器：只接受支持的原生组件类型与属性，强制深度/节点/文本/列表上限，
/// 拒绝重复 input ID、未知字段与任意命令名；输出结构化文档供宿主渲染与动作路由。
/// </summary>
public static class NativeUiValidator
{
    private static readonly HashSet<string> AllowedCommonProperties = new(StringComparer.Ordinal)
    {
        "type", "id",
    };

    public static Result<NativeUiDocument> Validate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result<NativeUiDocument>.Fail("additions.native_ui_empty", "原生界面文档为空。");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String ||
                !string.Equals(typeElement.GetString(), "page", StringComparison.Ordinal))
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_root_invalid", "原生界面根节点必须是 page。");
            }

            if (!TryValidateProperties(root, "page", out var error) ||
                !TryReadString(root, "title", NativeUiSdk.MaxTitleLength, required: true, out var title, out error))
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_invalid", error ?? "page 属性无效。");
            }

            var context = new ValidationContext();
            var children = ParseChildren(root, depth: 1, context, out error);
            if (children is null)
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_invalid", error ?? "page 子节点无效。");
            }

            if (context.NodeCount > NativeUiSdk.MaxNodes)
            {
                return Result<NativeUiDocument>.Fail("additions.native_ui_too_large", $"原生界面节点超过 {NativeUiSdk.MaxNodes} 个上限。");
            }

            return Result<NativeUiDocument>.Ok(new NativeUiDocument(title!, children));
        }
        catch (JsonException exception)
        {
            return Result<NativeUiDocument>.Fail("additions.native_ui_invalid_json", $"原生界面文档不是有效 JSON：{exception.Message}");
        }
    }

    /// <summary>按文档顺序收集全部 input 的当前默认值，用于宿主向按钮命令提交输入。</summary>
    public static IReadOnlyDictionary<string, string> CollectInputs(NativeUiDocument document)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        Collect(document.Children, inputs);
        return inputs;

        static void Collect(IEnumerable<NativeUiNode>? nodes, Dictionary<string, string> target)
        {
            if (nodes is null)
            {
                return;
            }

            foreach (var node in nodes)
            {
                if (string.Equals(node.Type, "input", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(node.Id))
                {
                    target[node.Id] = node.Value ?? string.Empty;
                }

                Collect(node.Children, target);
            }
        }
    }

    private static IReadOnlyList<NativeUiNode>? ParseChildren(
        JsonElement parent,
        int depth,
        ValidationContext context,
        out string? error)
    {
        error = null;
        if (depth > NativeUiSdk.MaxDepth)
        {
            error = $"原生界面嵌套超过 {NativeUiSdk.MaxDepth} 层上限。";
            return null;
        }

        if (!parent.TryGetProperty("children", out var childrenElement) || childrenElement.ValueKind != JsonValueKind.Array)
        {
            error = "page/section 节点必须包含 children 数组。";
            return null;
        }

        var children = new List<NativeUiNode>();
        foreach (var child in childrenElement.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.Object ||
                !child.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                error = "子节点必须是带 type 的对象。";
                return null;
            }

            var type = typeElement.GetString() ?? string.Empty;
            if (type is not ("section" or "text" or "list" or "input" or "button"))
            {
                error = $"不支持的原生组件类型：{type}";
                return null;
            }

            context.NodeCount++;
            if (context.NodeCount > NativeUiSdk.MaxNodes)
            {
                error = $"原生界面节点超过 {NativeUiSdk.MaxNodes} 个上限。";
                return null;
            }

            if (!TryValidateProperties(child, type, out error))
            {
                return null;
            }

            if (!TryReadOptionalString(child, "id", 64, out var id, out error))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                if (!context.Ids.Add(id!))
                {
                    error = $"原生界面节点 id 重复：{id}";
                    return null;
                }
            }

            switch (type)
            {
                case "section":
                    if (!TryReadOptionalString(child, "title", NativeUiSdk.MaxTitleLength, out var sectionTitle, out error) ||
                        string.IsNullOrWhiteSpace(sectionTitle))
                    {
                        error ??= "section 节点必须提供 title。";
                        return null;
                    }

                    var nested = ParseChildren(child, depth + 1, context, out error);
                    if (nested is null)
                    {
                        return null;
                    }

                    children.Add(new NativeUiNode("section", Id: id, Title: sectionTitle, Children: nested));
                    break;

                case "text":
                    if (!TryReadString(child, "text", NativeUiSdk.MaxTextLength, required: true, out var text, out error))
                    {
                        return null;
                    }

                    children.Add(new NativeUiNode("text", Id: id, Text: text));
                    break;

                case "list":
                    var items = ParseList(child, out error);
                    if (items is null)
                    {
                        return null;
                    }

                    children.Add(new NativeUiNode("list", Id: id, Items: items));
                    break;

                case "input":
                    if (string.IsNullOrWhiteSpace(id) ||
                        !TryReadString(child, "label", NativeUiSdk.MaxLabelLength, required: true, out var label, out error) ||
                        !TryReadOptionalString(child, "placeholder", NativeUiSdk.MaxLabelLength, out var placeholder, out error) ||
                        !TryReadOptionalString(child, "value", NativeUiSdk.MaxInputValueLength, out var value, out error))
                    {
                        error ??= "input 节点必须提供 id 与 label。";
                        return null;
                    }

                    children.Add(new NativeUiNode("input", Id: id, Label: label, Placeholder: placeholder, Value: value ?? string.Empty));
                    break;

                case "button":
                    if (!TryReadString(child, "label", NativeUiSdk.MaxLabelLength, required: true, out var buttonLabel, out error) ||
                        !TryReadString(child, "command", NativeUiSdk.MaxCommandLength, required: true, out var command, out error) ||
                        !IsValidCommand(command!))
                    {
                        error ??= $"button 节点必须提供合法 command（[a-z][a-z0-9_-]*，上限 {NativeUiSdk.MaxCommandLength}）。";
                        return null;
                    }

                    children.Add(new NativeUiNode("button", Id: id, Label: buttonLabel, Command: command));
                    break;
            }
        }

        return children;
    }

    private static IReadOnlyList<string>? ParseList(JsonElement node, out string? error)
    {
        error = null;
        if (!node.TryGetProperty("items", out var itemsElement) || itemsElement.ValueKind != JsonValueKind.Array)
        {
            error = "list 节点必须包含 items 字符串数组。";
            return null;
        }

        var items = new List<string>();
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = "list items 只能包含字符串。";
                return null;
            }

            var value = item.GetString() ?? string.Empty;
            if (value.Length > NativeUiSdk.MaxListItemLength)
            {
                error = $"list 单项超过 {NativeUiSdk.MaxListItemLength} 字符上限。";
                return null;
            }

            if (items.Count >= NativeUiSdk.MaxListItems)
            {
                error = $"list 项数超过 {NativeUiSdk.MaxListItems} 上限。";
                return null;
            }

            items.Add(value);
        }

        return items;
    }

    private static bool TryValidateProperties(JsonElement node, string type, out string? error)
    {
        error = null;
        foreach (var property in node.EnumerateObject())
        {
            var allowed = type switch
            {
                "page" => property.Name is "type" or "title" or "children",
                "section" => property.Name is "type" or "id" or "title" or "children",
                "text" => property.Name is "type" or "id" or "text",
                "list" => property.Name is "type" or "id" or "items",
                "input" => property.Name is "type" or "id" or "label" or "placeholder" or "value",
                "button" => property.Name is "type" or "id" or "label" or "command",
                _ => false,
            };
            if (!allowed)
            {
                error = $"{type} 节点包含不支持的属性：{property.Name}";
                return false;
            }
        }

        return true;
    }

    private static bool TryReadString(
        JsonElement node,
        string name,
        int maxLength,
        bool required,
        out string? value,
        out string? error)
    {
        error = null;
        value = null;
        if (!node.TryGetProperty(name, out var element))
        {
            if (required)
            {
                error = $"缺少必填属性：{name}";
                return false;
            }

            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"属性 {name} 必须是字符串。";
            return false;
        }

        value = element.GetString();
        if (value is null || (required && string.IsNullOrWhiteSpace(value)) || value.Length > maxLength)
        {
            error = $"属性 {name} 为空或超过 {maxLength} 字符上限。";
            return false;
        }

        return true;
    }

    private static bool TryReadOptionalString(
        JsonElement node,
        string name,
        int maxLength,
        out string? value,
        out string? error)
    {
        value = null;
        if (!node.TryGetProperty(name, out var element))
        {
            error = null;
            return true;
        }

        return TryReadString(node, name, maxLength, required: false, out value, out error);
    }

    private static bool IsValidCommand(string command)
    {
        if (command.Length is < 1 or > NativeUiSdk.MaxCommandLength || command[0] is < 'a' or > 'z')
        {
            return false;
        }

        return command.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
    }

    private sealed class ValidationContext
    {
        public int NodeCount { get; set; }

        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
    }
}
