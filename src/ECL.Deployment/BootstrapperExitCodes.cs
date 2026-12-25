// SPDX-License-Identifier: GPL-3.0-only

using Ecl.Core;

namespace Ecl.Deployment;

/// <summary>
/// Bootstrapper 的稳定退出码契约（ADR 0016 §5）。调用方与自动化依赖这些值，
/// 不得在失败路径上临时发明新的数字。
/// </summary>
public static class BootstrapperExitCodes
{
    public const int Success = 0;
    public const int ArgumentError = 2;

    public const int ElevationRefused = 126;
    public const int TrustError = 3;
    public const int DeployError = 4;
    public const int LaunchError = 5;

    /// <summary>ADR 0034：自身完整性失败且无法完成修复。</summary>
    public const int IntegrityError = 6;

    /// <summary>把结构化错误映射到退出码。未识别的部署错误一律按部署失败处理。</summary>
    public static int FromError(EclError? error)
    {
        if (error is null)
        {
            return Success;
        }

        return error.Code switch
        {
            "update.trust_missing"
                or "update.unknown_key"
                or "update.signature_invalid"
                or "update.trust_invalid"
                or "update.signature_malformed" => TrustError,

            "update.executable_missing"
                or "update.launch_failed" => LaunchError,

            "bootstrapper.arguments" => ArgumentError,

            "integrity.current_missing"
                or "integrity.manifest_missing"
                or "integrity.manifest_invalid"
                or "integrity.manifest_unreadable"
                or "integrity.repair_untrusted"
                or "integrity.repair_unavailable"
                or "integrity.cache_source_damaged"
                or "integrity.cache_source_untrusted"
                or "integrity.cache_source_incomplete"
                or "integrity.cache_copy_mismatch"
                or "integrity.cache_capture_failed"
                or "integrity.cache_missing"
                or "integrity.cache_incomplete"
                or "integrity.repair_version_mismatch" => IntegrityError,

            _ => DeployError,
        };
    }
}
