// SPDX-License-Identifier: GPL-3.0-only

using System.Reflection;
using System.Text;

namespace Ecl.Deployment;

public sealed record EmbeddedNotice(string Name, string Text);

/// <summary>
/// 从随程序集嵌入的资源读取许可证和第三方通知，供只能分发单文件的恢复入口使用。
/// 通知不是通过网络临时取得的，因此在目标机器断网或无法访问 Release 页面时仍可查阅。
/// </summary>
public static class EmbeddedNoticeCatalog
{
    public const string ResourcePrefix = "Ecl.Notices.";

    public static IReadOnlyList<EmbeddedNotice> Load(params Assembly[] assemblies)
    {
        var notices = new List<EmbeddedNotice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assembly in assemblies.Where(assembly => assembly is not null).Distinct())
        {
            foreach (var resource in assembly.GetManifestResourceNames()
                         .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                         .OrderBy(name => NoticeOrder(name))
                         .ThenBy(name => name, StringComparer.Ordinal))
            {
                if (!seen.Add(resource))
                {
                    continue;
                }

                using var stream = assembly.GetManifestResourceStream(resource)
                                   ?? throw new InvalidOperationException($"已登记的通知资源无法读取：{resource}");
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                notices.Add(new EmbeddedNotice(DisplayName(resource), reader.ReadToEnd()));
            }
        }

        return notices;
    }

    public static string ReadAll(params Assembly[] assemblies)
    {
        var notices = Load(assemblies);
        if (notices.Count == 0)
        {
            return "此构建未嵌入许可证通知。请从同版本发布目录或源码仓库读取 THIRD-PARTY-LICENSES.md。";
        }

        var text = new StringBuilder();
        foreach (var notice in notices)
        {
            if (text.Length > 0)
            {
                text.AppendLine();
                text.AppendLine(new string('=', 72));
                text.AppendLine();
            }

            text.Append(notice.Text.TrimEnd());
            text.AppendLine();
        }

        return text.ToString();
    }

    private static int NoticeOrder(string resource)
    {
        var name = resource[ResourcePrefix.Length..];
        if (name.Equals("GPL-3.0.txt", StringComparison.Ordinal))
        {
            return 0;
        }

        if (name.Equals("THIRD-PARTY-LICENSES.md", StringComparison.Ordinal))
        {
            return 1;
        }

        return name.Contains("Runtime", StringComparison.Ordinal) ? 2 : 3;
    }

    private static string DisplayName(string resource)
    {
        var name = resource[ResourcePrefix.Length..];
        return name switch
        {
            "GPL-3.0.txt" => "GNU GPL version 3 only — ECL 原创代码许可证",
            "THIRD-PARTY-LICENSES.md" => "Third-Party Licenses and Notices — ECL 第三方材料清单",
            "Runtime-LICENSE.txt" => "Microsoft .NET Runtime License",
            "Runtime-ThirdPartyNotices.txt" => "Microsoft .NET Runtime Third-Party Notices",
            _ => name,
        };
    }
}
