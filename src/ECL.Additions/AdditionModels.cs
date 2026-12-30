// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;
using Ecl.Deployment;

namespace Ecl.Additions;

/// <summary>扩展的生命周期状态；Installed、Enabled、Loaded 是不同概念（ADR 0032 §7）。</summary>
public enum AdditionState
{
    Available,
    Downloading,
    Installing,
    Installed,
    Enabled,
    UpdateAvailable,
    Incompatible,
    Broken,
}

public sealed record AdditionPackage(string Url, long Size, string Sha256, string? ReleaseTag = null);

public sealed record AdditionCoreApiRange(ReleaseVersion Min, ReleaseVersion Max)
{
    public bool Contains(ReleaseVersion version) => version.CompareTo(Min) >= 0 && version.CompareTo(Max) <= 0;
}

public sealed record AdditionDependency(
    AdditionId Id,
    ReleaseVersion MinVersion,
    ReleaseVersion? MaxVersion = null,
    bool Optional = false)
{
    public bool IsSatisfiedBy(ReleaseVersion version) =>
        version.CompareTo(MinVersion) >= 0 && (MaxVersion is null || version.CompareTo(MaxVersion) <= 0);
}

/// <summary>
/// 官方目录中的一条扩展。目录本身由发布者签名，条目中的哈希用于包校验；
/// Capabilities 是该目录声明并随后在安装前由用户授权的宿主能力。
/// </summary>
public sealed record AdditionEntry(
    AdditionId Id,
    AdditionType Type,
    string Name,
    string Description,
    ReleaseVersion Version,
    AdditionPackage Package,
    AdditionCoreApiRange CoreApi,
    IReadOnlyList<AdditionDependency> Dependencies,
    IReadOnlyList<AdditionId> ConflictsWith,
    int? DataSchemaVersion,
    IReadOnlyList<string> Platforms,
    bool Withdrawn)
{
    public bool SupportsPlatform(string platform) =>
        Platforms.Count == 0 || Platforms.Contains(platform, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AdditionCapabilityDeclaration> Capabilities { get; init; } = [];
}

public sealed record AdditionCatalog(
    int SchemaVersion,
    ReleaseVersion CoreApiVersion,
    IReadOnlyList<AdditionEntry> Additions);

/// <summary>安装包内的自描述清单；包内容必须在安装前逐文件校验。</summary>
public sealed record AdditionPackageManifest(
    int SchemaVersion,
    AdditionId Id,
    ReleaseVersion Version,
    string? EntryAssembly,
    IReadOnlyList<AdditionPackageFile> Files,
    int? DataSchemaVersion = null)
{
    public IReadOnlyList<AdditionCapabilityDeclaration> Capabilities { get; init; } = [];
}

public sealed record AdditionPackageFile(string Path, long Size, string Sha256);

public sealed record InstalledAdditionFile(string Path, long Size, string Sha256);

/// <summary>
/// 一个已安装扩展的本地记录。它保存安装来源、入口程序集与上一版本，便于回滚与按需加载；
/// 不保存任何用户数据路径，卸载不会触碰用户数据目录（ADR 0032 §7）。
/// </summary>
public sealed record InstalledAddition(
    AdditionId Id,
    AdditionType Type,
    ReleaseVersion Version,
    string Directory,
    string? EntryAssembly,
    bool Enabled,
    int? DataSchemaVersion,
    IReadOnlyList<InstalledAdditionFile> Files,
    DateTimeOffset InstalledAt,
    ReleaseVersion? PreviousVersion = null)
{
    /// <summary>安装时声明的必需依赖 ID，用于卸载前检查引用关系。</summary>
    public IReadOnlyList<AdditionId> Dependencies { get; init; } = [];

    /// <summary>安装时声明的 Core API 兼容范围，用于按需加载前复核。</summary>
    public ReleaseVersion? CoreApiMin { get; init; }

    public ReleaseVersion? CoreApiMax { get; init; }

    /// <summary>验证目录签名时使用的发布者密钥 ID；授权记录必须与其绑定。</summary>
    public string? PublisherKeyId { get; init; }

    /// <summary>安装时声明的完整权限清单摘要；权限变更后旧授权不再适用。</summary>
    public string? PermissionsDigest { get; init; }

    /// <summary>安装时目录声明的能力列表，用于权限查看与运行时检查。</summary>
    public IReadOnlyList<AdditionCapabilityDeclaration> Capabilities { get; init; } = [];
}

public sealed class InstalledAdditionsDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public List<InstalledAddition> Additions { get; set; } = [];
}

/// <summary>安装计划预览：安装、更新、依赖变化与警告必须在下载前可见（ADR 0032 §6）。</summary>
public sealed record PlannedAddition(AdditionEntry Entry, string Reason);

public sealed record AdditionInstallPlan(
    IReadOnlyList<PlannedAddition> Install,
    IReadOnlyList<PlannedAddition> Update,
    IReadOnlyList<AdditionId> Remove,
    IReadOnlyList<string> Warnings)
{
    /// <summary>按依赖优先顺序排列的安装/更新项；执行时必须使用此顺序，不能把 Install 与 Update 简单拼接。</summary>
    public IReadOnlyList<PlannedAddition> Ordered { get; init; } = [];

    public IReadOnlyList<PlannedAddition> All => Ordered.Count > 0
        ? Ordered
        : Install.Concat(Update).ToArray();

    public bool IsEmpty => Install.Count == 0 && Update.Count == 0 && Remove.Count == 0;
}
