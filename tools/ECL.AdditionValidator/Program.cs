// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Additions;

namespace Ecl.AdditionValidator;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"仓库根目录不存在：{root}");
            return 2;
        }

        var report = await AdditionRegistryValidator.ValidateAsync(root).ConfigureAwait(false);
        if (report.IsValid)
        {
            Console.WriteLine("Additions registry is valid.");
            return 0;
        }

        foreach (var violation in report.Violations)
        {
            Console.Error.WriteLine($"{violation.Code}: {violation.Path}: {violation.Message}");
        }

        Console.Error.WriteLine($"Additions registry validation failed with {report.Violations.Count} violation(s).");
        return 1;
    }
}
