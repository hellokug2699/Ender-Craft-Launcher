// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.AppearanceEnhance;

/// <summary>
/// 隔离的 Appearance Enhance 扩展模块（ADD-01 / ADR 0070）：
/// 1. 经 Core 只读外观网关与凭据代理读取当前/指定账户外观与能力矩阵（绝不接触令牌，第三方账户严禁衣柜关联与写入）；
/// 2. 在 self-data 管理内容寻址本地衣柜（PNG 签名/IHDR/64×64 或 64×32/≤512 KiB 校验、去重、引用保护、Document Service 修订保存与恢复）；
/// 3. 生成 Native UI v1.1/v1.2 model3d（kind="player"）供宿主 PlayerModel3DControl 渲染。
/// </summary>
public sealed class AppearanceEnhanceModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxSkinBytes = 512 * 1024;
    public const int MaxInlineTextureBytes = 128 * 1024;
    public const int MaxWardrobeItems = 500;
    private const string WardrobePath = "wardrobe.json";

    private string? _lastRenderedModel = "classic";
    private string? _lastRenderedTextureBase64;
    private string _lastCaption = "尚未加载皮肤预览";

    public ValueTask InitializeAsync(AdditionHostContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public async ValueTask<AdditionModuleCommandResult> HandleCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteCommandAsync(command, payload, context, cancellationToken).ConfigureAwait(false);
            return new AdditionModuleCommandResult(true, result);
        }
        catch (InvalidOperationException exception)
        {
            var sep = exception.Message.IndexOf(": ", StringComparison.Ordinal);
            var code = sep > 0 ? exception.Message[..sep] : "appearance.error";
            return new AdditionModuleCommandResult(false, ErrorCode: code, ErrorMessage: exception.Message);
        }
    }

    public async ValueTask<string?> ExecuteCommandAsync(
        string command,
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        return command switch
        {
            "ping" => "pong",
            "accounts.list" => await ListAccountsAsync(context, cancellationToken).ConfigureAwait(false),
            "appearance.read" => await ReadAppearanceAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "wardrobe.list" => await ListWardrobeAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "wardrobe.import" => await ImportSkinAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "wardrobe.update" => await UpdateWardrobeItemAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "wardrobe.delete" => await DeleteWardrobeItemAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "wardrobe.preview" => await PreviewWardrobeItemAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "wardrobe.recover" => await ListRecoverableDraftsAsync(context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiDocument(),
            _ => throw new InvalidOperationException($"未知的 Appearance Enhance 命令：{command}"),
        };
    }

    private static async Task<string> ListAccountsAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var result = await context.ExecuteCredentialOperationAsync("account.list", null, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.PayloadJson))
        {
            throw new InvalidOperationException($"{result.ErrorCode ?? "appearance.accounts_unavailable"}: {result.ErrorMessage ?? "无法获取账户列表。"}");
        }

        return result.PayloadJson;
    }

    private async Task<string> ReadAppearanceAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        string? accountId = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            var req = JsonSerializer.Deserialize<AppearanceReadRequest>(payload, EclJson.Default);
            accountId = req?.AccountId;
        }

        var result = await context.ReadAccountAppearanceAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.PayloadJson))
        {
            throw new InvalidOperationException($"{result.ErrorCode ?? "appearance.read_failed"}: {result.ErrorMessage ?? "读取账户只读外观失败。"}");
        }

        using var doc = JsonDocument.Parse(result.PayloadJson);
        var root = doc.RootElement;
        var accountType = root.TryGetProperty("accountType", out var at) ? at.GetString() ?? "offline" : "offline";
        var state = root.TryGetProperty("state", out var st) ? st.GetString() ?? "unavailable" : "unavailable";
        var model = root.TryGetProperty("model", out var mt) ? mt.GetString() ?? "unknown" : "unknown";
        var reasonCode = root.TryGetProperty("reasonCode", out var rc) ? rc.GetString() : null;
        var accountName = root.TryGetProperty("accountName", out var an) ? an.GetString() ?? string.Empty : string.Empty;
        var skinBase64 = root.TryGetProperty("skinPngBase64", out var sb) ? sb.GetString() : null;

        var variant = string.Equals(model, "slim", StringComparison.OrdinalIgnoreCase) ? "slim" : "classic";
        string? inlineTexture = null;
        if (state == "available" && !string.IsNullOrWhiteSpace(skinBase64))
        {
            var png = Convert.FromBase64String(skinBase64);
            if (ValidateSkinPng(png, out _, out _, out _) && png.Length <= MaxInlineTextureBytes)
            {
                inlineTexture = skinBase64;
                _lastRenderedModel = variant;
                _lastRenderedTextureBase64 = skinBase64;
                _lastCaption = $"{accountName}（{variant}）{(model == "unknown" ? " · 模型未知按 classic 展示" : string.Empty)}";
            }
        }
        else
        {
            _lastRenderedModel = variant;
            _lastRenderedTextureBase64 = null;
            _lastCaption = state == "unavailable" && string.Equals(accountType, "offline", StringComparison.OrdinalIgnoreCase)
                ? "离线账户无上游外观；可在本地衣柜查看自有皮肤。"
                : $"外观状态：{state}（{reasonCode ?? "无"}）";
        }

        // ADR 0070 账户能力矩阵硬边界：第三方永不提供衣柜关联或任何写入入口；Microsoft 写入在逐项验证前始终禁用。
        var capabilityMatrix = BuildAccountCapabilityMatrix(accountType);
        return JsonSerializer.Serialize(new
        {
            accountId = root.TryGetProperty("accountId", out var aid) ? aid.GetString() : accountId,
            accountName,
            accountType,
            state,
            source = root.TryGetProperty("source", out var src) ? src.GetString() : accountType,
            model,
            modelNote = model == "unknown" ? "模型类型未知，暂按 classic 展示" : null,
            reasonCode,
            hasSkinTexture = inlineTexture is not null,
            capabilityMatrix,
            nativeUiDocument = BuildModel3DPage(accountName, variant, inlineTexture, _lastCaption),
        }, EclJson.Default);
    }

    private static async Task<string> ListWardrobeAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var filter = string.IsNullOrWhiteSpace(payload)
            ? new WardrobeListRequest()
            : JsonSerializer.Deserialize<WardrobeListRequest>(payload, EclJson.Default) ?? new WardrobeListRequest();

        var loaded = await LoadWardrobeMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        IEnumerable<WardrobeItem> items = loaded.Metadata.Items;
        if (filter.FavoritesOnly)
        {
            items = items.Where(item => item.Favorite);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var q = filter.Search.Trim();
            items = items.Where(item =>
                item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        var list = items.OrderByDescending(item => item.Favorite).ThenByDescending(item => item.UpdatedAtUtc).ToArray();
        return JsonSerializer.Serialize(new
        {
            schemaVersion = loaded.Metadata.SchemaVersion,
            readOnly = loaded.IsReadOnly,
            warningCode = loaded.WarningCode,
            totalCount = loaded.Metadata.Items.Count,
            items = list,
        }, EclJson.Default);
    }

    private async Task<string> ImportSkinAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = string.IsNullOrWhiteSpace(payload)
            ? new WardrobeImportRequest()
            : JsonSerializer.Deserialize<WardrobeImportRequest>(payload, EclJson.Default) ?? new WardrobeImportRequest();

        var loaded = await LoadWardrobeMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        if (loaded.IsReadOnly)
        {
            throw new InvalidOperationException($"{loaded.WarningCode ?? "wardrobe.read_only"}: 衣柜元数据处于只读保护态，拒绝写入。");
        }

        if (loaded.Metadata.Items.Count >= MaxWardrobeItems)
        {
            throw new InvalidOperationException("wardrobe.metadata_too_large: 衣柜条目已达 500 上限，请先整理或删除。");
        }

        byte[] pngBytes;
        string displayName;
        if (!string.IsNullOrWhiteSpace(request.WorkspaceRelativePath))
        {
            var read = await context.ReadTempWorkspaceFileAsync(request.WorkspaceRelativePath, 0, MaxSkinBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!read.Success || read.Content is null)
            {
                throw new InvalidOperationException($"{read.ErrorCode ?? "wardrobe.import_failed"}: {read.ErrorMessage ?? "无法读取暂存皮肤文件。"}");
            }

            pngBytes = read.Content;
            displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? "Imported Skin" : request.DisplayName.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(request.SkinPngBase64))
        {
            try
            {
                pngBytes = Convert.FromBase64String(request.SkinPngBase64);
            }
            catch (FormatException)
            {
                throw new InvalidOperationException("wardrobe.import_invalid_png: 皮肤数据不是有效的 Base64。");
            }

            displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? "Imported Skin" : request.DisplayName.Trim();
        }
        else
        {
            var imported = await context.ImportUserFileAsync(
                new AdditionFileImportRequest("选择 PNG 皮肤文件（64×64 或 64×32）", ["png"], MaxSkinBytes),
                cancellationToken).ConfigureAwait(false);
            if (!imported.Success || string.IsNullOrWhiteSpace(imported.PayloadJson))
            {
                throw new InvalidOperationException($"{imported.ErrorCode ?? "wardrobe.import_cancelled"}: {imported.ErrorMessage ?? "未选择皮肤文件。"}");
            }

            using var impDoc = JsonDocument.Parse(imported.PayloadJson);
            var wsPath = impDoc.RootElement.GetProperty("relativePath").GetString()!;
            var suggestedName = impDoc.RootElement.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
            var read = await context.ReadTempWorkspaceFileAsync(wsPath, 0, MaxSkinBytes, cancellationToken).ConfigureAwait(false);
            await context.DeleteTempWorkspaceFileAsync(wsPath, cancellationToken).ConfigureAwait(false);
            if (!read.Success || read.Content is null)
            {
                throw new InvalidOperationException($"{read.ErrorCode ?? "wardrobe.import_failed"}: 读取导入皮肤失败。");
            }

            pngBytes = read.Content;
            displayName = !string.IsNullOrWhiteSpace(request.DisplayName)
                ? request.DisplayName.Trim()
                : Path.GetFileNameWithoutExtension(suggestedName ?? "skin");
        }

        if (pngBytes.Length > MaxSkinBytes)
        {
            throw new InvalidOperationException("wardrobe.import_too_large: 皮肤文件超过 512 KiB 上限。");
        }

        if (!ValidateSkinPng(pngBytes, out var width, out var height, out var validationError))
        {
            throw new InvalidOperationException(validationError!);
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(pngBytes));
        var skinRelativePath = $"wardrobe/skins/{sha256}.png";
        var existingSkin = await context.ReadSelfDataAsync(skinRelativePath, cancellationToken).ConfigureAwait(false);
        var deduplicated = existingSkin.Success && existingSkin.Content is { Length: > 0 };
        if (!deduplicated)
        {
            // 先写皮肤二进制，再写元数据（ADD-01 §8.1：元数据绝不先于皮肤文件出现）
            var writeSkin = await context.WriteSelfDataAsync(skinRelativePath, pngBytes, cancellationToken).ConfigureAwait(false);
            if (!writeSkin.Success)
            {
                throw new InvalidOperationException($"{writeSkin.ErrorCode ?? "wardrobe.skin_write_failed"}: {writeSkin.ErrorMessage}");
            }
        }

        var normalizedModel = (request.Model ?? "classic").Trim().ToLowerInvariant();
        if (normalizedModel is not ("classic" or "slim" or "unknown"))
        {
            normalizedModel = "unknown";
        }

        var safeName = SanitizeDisplayName(displayName);
        var tags = NormalizeTags(request.Tags);
        var now = DateTimeOffset.UtcNow;
        var item = new WardrobeItem(
            Guid.NewGuid().ToString("N"),
            sha256,
            normalizedModel,
            safeName,
            tags,
            request.Favorite,
            now,
            now,
            new WardrobeSource("local-import"),
            width,
            height);

        var updatedItems = new List<WardrobeItem>(loaded.Metadata.Items) { item };
        var updatedMetadata = loaded.Metadata with { Items = updatedItems };
        await SaveWardrobeMetadataViaDocumentServiceAsync(context, updatedMetadata, cancellationToken).ConfigureAwait(false);

        if (pngBytes.Length <= MaxInlineTextureBytes)
        {
            _lastRenderedModel = normalizedModel == "slim" ? "slim" : "classic";
            _lastRenderedTextureBase64 = Convert.ToBase64String(pngBytes);
            _lastCaption = $"{safeName}（{width}×{height} · {_lastRenderedModel}）";
        }

        return JsonSerializer.Serialize(new
        {
            item,
            deduplicated,
            stateStage = "已导入衣柜",
            skinDimensions = $"{width}x{height}",
        }, EclJson.Default);
    }

    private static async Task<string> UpdateWardrobeItemAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<WardrobeUpdateRequest>(payload);
        var loaded = await LoadWardrobeMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        if (loaded.IsReadOnly)
        {
            throw new InvalidOperationException($"{loaded.WarningCode ?? "wardrobe.read_only"}: 衣柜处于只读保护态。");
        }

        var list = loaded.Metadata.Items.ToList();
        var index = list.FindIndex(item => string.Equals(item.Id, request.Id, StringComparison.Ordinal));
        if (index < 0)
        {
            throw new InvalidOperationException("wardrobe.item_not_found: 找不到指定的衣柜条目。");
        }

        var existing = list[index];
        var updated = existing with
        {
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? existing.DisplayName : SanitizeDisplayName(request.DisplayName),
            Model = request.Model is "classic" or "slim" or "unknown" ? request.Model : existing.Model,
            Tags = request.Tags is null ? existing.Tags : NormalizeTags(request.Tags),
            Favorite = request.Favorite ?? existing.Favorite,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        list[index] = updated;
        await SaveWardrobeMetadataViaDocumentServiceAsync(context, loaded.Metadata with { Items = list }, cancellationToken)
            .ConfigureAwait(false);

        return JsonSerializer.Serialize(new { item = updated }, EclJson.Default);
    }

    private static async Task<string> DeleteWardrobeItemAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<WardrobeDeleteRequest>(payload);
        var loaded = await LoadWardrobeMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        if (loaded.IsReadOnly)
        {
            throw new InvalidOperationException($"{loaded.WarningCode ?? "wardrobe.read_only"}: 衣柜处于只读保护态。");
        }

        var list = loaded.Metadata.Items.ToList();
        var target = list.FirstOrDefault(item => string.Equals(item.Id, request.Id, StringComparison.Ordinal));
        if (target is null)
        {
            throw new InvalidOperationException("wardrobe.item_not_found: 找不到指定的衣柜条目。");
        }

        list.Remove(target);
        var remainingRefs = list.Count(item => string.Equals(item.SkinSha256, target.SkinSha256, StringComparison.OrdinalIgnoreCase));
        await SaveWardrobeMetadataViaDocumentServiceAsync(context, loaded.Metadata with { Items = list }, cancellationToken)
            .ConfigureAwait(false);

        // ADD-01 §6.4：默认仅移除条目；有其余引用时绝不删除皮肤文件。
        return JsonSerializer.Serialize(new
        {
            deletedId = target.Id,
            remainingAssetReferences = remainingRefs,
            assetRetained = true,
            note = remainingRefs > 0
                ? $"仍有 {remainingRefs} 个衣柜条目引用同一皮肤资产，已保留底层皮肤文件。"
                : "已移除衣柜条目；底层内容寻址皮肤文件默认保留以避免误删。",
        }, EclJson.Default);
    }

    private async Task<string> PreviewWardrobeItemAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var request = ParsePayload<WardrobePreviewRequest>(payload);
        var loaded = await LoadWardrobeMetadataAsync(context, cancellationToken).ConfigureAwait(false);
        var item = loaded.Metadata.Items.FirstOrDefault(x => string.Equals(x.Id, request.Id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("wardrobe.item_not_found: 找不到指定的衣柜条目。");

        var read = await context.ReadSelfDataAsync($"wardrobe/skins/{item.SkinSha256}.png", cancellationToken)
            .ConfigureAwait(false);
        if (!read.Success || read.Content is null || read.Content.Length == 0)
        {
            throw new InvalidOperationException("wardrobe.missing_asset: 皮肤资产文件缺失，不自动删除条目。");
        }

        var variant = item.Model == "slim" ? "slim" : "classic";
        var base64 = read.Content.Length <= MaxInlineTextureBytes ? Convert.ToBase64String(read.Content) : null;
        _lastRenderedModel = variant;
        _lastRenderedTextureBase64 = base64;
        _lastCaption = $"{item.DisplayName}（{variant} · {item.Width}×{item.Height}）";
        return JsonSerializer.Serialize(new
        {
            item,
            nativeUiDocument = BuildModel3DPage(item.DisplayName, variant, base64, _lastCaption),
        }, EclJson.Default);
    }

    private static async Task<string> ListRecoverableDraftsAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var result = await context.ExecuteDocumentOperationAsync(
            new AdditionDocumentRequest("list-recoverable"),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"{result.ErrorCode ?? "wardrobe.recover_failed"}: {result.ErrorMessage}");
        }

        return result.PayloadJson ?? "{\"drafts\":[]}";
    }

    private string BuildNativeUiDocument() =>
        JsonSerializer.Serialize(
            BuildModel3DPage("外观增强 3D 查看器", _lastRenderedModel ?? "classic", _lastRenderedTextureBase64, _lastCaption),
            EclJson.Default);

    private static object BuildModel3DPage(string title, string variant, string? pngBase64, string caption) =>
        new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = string.IsNullOrWhiteSpace(title) ? "3D 玩家模型查看" : title,
            children = new object[]
            {
                new
                {
                    type = "model3d",
                    id = "player-model",
                    kind = "player",
                    variant,
                    texture = pngBase64 is null ? null : $"data:image/png;base64,{pngBase64}",
                    caption,
                    yaw = 28.0,
                    pitch = -12.0,
                    zoom = 1.0,
                },
            },
        };

    private static object BuildAccountCapabilityMatrix(string accountType) =>
        accountType.ToLowerInvariant() switch
        {
            "microsoft" => new
            {
                canReadAppearance = true,
                canView3D = true,
                canUseLocalWardrobe = true,
                canAssociateWardrobe = false,
                canApplyToAccount = false,
                canUploadSkin = false,
                canResetSkin = false,
                canManageCapes = false,
                note = "Microsoft 账户仅开放只读 2D/3D 查看；上传、重置皮肤与披风管理需逐项实机验证通过后方可开放（ADR 0070 §4）。",
            },
            "third-party" => new
            {
                canReadAppearance = true,
                canView3D = true,
                canUseLocalWardrobe = true,
                canAssociateWardrobe = false,
                canApplyToAccount = false,
                canUploadSkin = false,
                canResetSkin = false,
                canManageCapes = false,
                note = "第三方 Yggdrasil 账户仅支持只读当前外观；严禁衣柜关联、应用、上传、删除或披风入口（忽略 uploadableTextures，ADR 0070 §5）。",
            },
            _ => new
            {
                canReadAppearance = false,
                canView3D = true,
                canUseLocalWardrobe = true,
                canAssociateWardrobe = true,
                canApplyToAccount = false,
                canUploadSkin = false,
                canResetSkin = false,
                canManageCapes = false,
                note = "离线账户无上游外观；可在本地衣柜导入、整理并 3D 查看皮肤资源。应用到游戏属于后续实例事务批次（ADR 0070 §3）。",
            },
        };

    private static async Task<LoadedWardrobe> LoadWardrobeMetadataAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var read = await context.ReadSelfDataAsync(WardrobePath, cancellationToken).ConfigureAwait(false);
        if (!read.Success)
        {
            if (read.ErrorCode is "additions.data_not_found" or "files.not_found")
            {
                return new LoadedWardrobe(new WardrobeMetadata(CurrentSchemaVersion, []), false, null);
            }

            // 初次文件不存在时宿主可能返回 data_not_found 或读取失败
            if (read.ErrorMessage?.Contains("不存在", StringComparison.Ordinal) == true ||
                read.ErrorMessage?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new LoadedWardrobe(new WardrobeMetadata(CurrentSchemaVersion, []), false, null);
            }

            return new LoadedWardrobe(new WardrobeMetadata(CurrentSchemaVersion, []), true, read.ErrorCode ?? "wardrobe.read_failed");
        }

        if (read.Content is null || read.Content.Length == 0)
        {
            return new LoadedWardrobe(new WardrobeMetadata(CurrentSchemaVersion, []), false, null);
        }

        try
        {
            var metadata = JsonSerializer.Deserialize<WardrobeMetadata>(read.Content, EclJson.Default);
            if (metadata is null)
            {
                return new LoadedWardrobe(new WardrobeMetadata(CurrentSchemaVersion, []), true, "wardrobe.metadata_corrupt");
            }

            if (metadata.SchemaVersion > CurrentSchemaVersion)
            {
                return new LoadedWardrobe(metadata, true, "wardrobe.schema_newer");
            }

            return new LoadedWardrobe(
                metadata with { SchemaVersion = CurrentSchemaVersion, Items = metadata.Items ?? [] },
                false,
                null);
        }
        catch (JsonException)
        {
            return new LoadedWardrobe(new WardrobeMetadata(CurrentSchemaVersion, []), true, "wardrobe.metadata_corrupt");
        }
    }

    private static async Task SaveWardrobeMetadataViaDocumentServiceAsync(
        AdditionHostContext context,
        WardrobeMetadata metadata,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(metadata, EclJson.Default));
        if (bytes.Length > MaxSkinBytes)
        {
            throw new InvalidOperationException("wardrobe.metadata_too_large: wardrobe.json 超出 512 KiB 限制。");
        }

        // 优先走 Document Service（修订跟踪 + 磁盘冲突检测 + 恢复草稿，ADD-01 §5.4）
        var open = await context.ExecuteDocumentOperationAsync(
            new AdditionDocumentRequest("open", "self-data", WardrobePath),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (open.Success && !string.IsNullOrWhiteSpace(open.PayloadJson))
        {
            using var sessionDoc = JsonDocument.Parse(open.PayloadJson);
            var sessionId = sessionDoc.RootElement.GetProperty("sessionId").GetString()!;
            var revision = sessionDoc.RootElement.TryGetProperty("revision", out var rev) ? rev.GetInt32() : 0;

            var update = await context.ExecuteDocumentOperationAsync(
                new AdditionDocumentRequest("update", SessionId: sessionId, ExpectedRevision: revision),
                bytes,
                cancellationToken).ConfigureAwait(false);
            if (!update.Success)
            {
                await context.ExecuteDocumentOperationAsync(
                    new AdditionDocumentRequest("close", SessionId: sessionId, DiscardChanges: true),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException($"{update.ErrorCode ?? "wardrobe.save_conflict"}: {update.ErrorMessage}");
            }

            using var updatedDoc = JsonDocument.Parse(update.PayloadJson!);
            var nextRevision = updatedDoc.RootElement.TryGetProperty("revision", out var nextRev) ? nextRev.GetInt32() : revision + 1;
            var save = await context.ExecuteDocumentOperationAsync(
                new AdditionDocumentRequest("save", SessionId: sessionId, ExpectedRevision: nextRevision),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await context.ExecuteDocumentOperationAsync(
                new AdditionDocumentRequest("close", SessionId: sessionId, DiscardChanges: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!save.Success)
            {
                throw new InvalidOperationException($"{save.ErrorCode ?? "wardrobe.save_conflict"}: {save.ErrorMessage}");
            }

            return;
        }

        // 若宿主未授予 documents.edit，则严格拒绝，不静默绕过契约（ADD-01 §5.1）
        if (open.ErrorCode is "additions.capability_denied" or "additions.capability_operation_denied")
        {
            throw new InvalidOperationException($"{open.ErrorCode}: {open.ErrorMessage}");
        }

        var fallback = await context.WriteSelfDataAsync(WardrobePath, bytes, cancellationToken).ConfigureAwait(false);
        if (!fallback.Success)
        {
            throw new InvalidOperationException($"{fallback.ErrorCode ?? "wardrobe.save_failed"}: {fallback.ErrorMessage}");
        }
    }

    internal static bool ValidateSkinPng(byte[] bytes, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;
        error = null;
        if (bytes.Length < 33 ||
            bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47 ||
            bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A)
        {
            error = "wardrobe.import_invalid_png: 文件不是有效的 PNG 格式。";
            return false;
        }

        var ihdrLen = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8, 4));
        if (ihdrLen != 13 || bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R')
        {
            error = "wardrobe.import_invalid_png: PNG 缺少有效的 IHDR 块。";
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (width != 64 || (height != 64 && height != 32))
        {
            error = $"wardrobe.import_unsupported_dimensions: 仅支持 64×64 或 64×32 Minecraft 皮肤尺寸，实际为 {width}×{height}。";
            return false;
        }

        return true;
    }

    private static string SanitizeDisplayName(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return "Untitled Skin";
        }

        return trimmed.Length <= 64 ? trimmed : trimmed[..64];
    }

    private static IReadOnlyList<string> NormalizeTags(IReadOnlyList<string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return [];
        }

        return tags
            .Select(t => t?.Trim() ?? string.Empty)
            .Where(t => t.Length is >= 1 and <= 24)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("wardrobe.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("wardrobe.payload_invalid: 命令参数无效。");
    }

    private sealed record AppearanceReadRequest(string? AccountId = null);

    private sealed record WardrobeListRequest(string? Search = null, bool FavoritesOnly = false);

    private sealed record WardrobeImportRequest(
        string? WorkspaceRelativePath = null,
        string? SkinPngBase64 = null,
        string? DisplayName = null,
        string? Model = "classic",
        IReadOnlyList<string>? Tags = null,
        bool Favorite = false);

    private sealed record WardrobeUpdateRequest(
        string Id,
        string? DisplayName = null,
        string? Model = null,
        IReadOnlyList<string>? Tags = null,
        bool? Favorite = null);

    private sealed record WardrobeDeleteRequest(string Id);

    private sealed record WardrobePreviewRequest(string Id);

    private sealed record WardrobeSource(string Kind);

    private sealed record WardrobeItem(
        string Id,
        string SkinSha256,
        string Model,
        string DisplayName,
        IReadOnlyList<string> Tags,
        bool Favorite,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        WardrobeSource Source,
        int Width,
        int Height);

    private sealed record WardrobeMetadata(int SchemaVersion, IReadOnlyList<WardrobeItem> Items);

    private sealed record LoadedWardrobe(WardrobeMetadata Metadata, bool IsReadOnly, string? WarningCode);
}
