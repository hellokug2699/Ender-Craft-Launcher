// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.PlayerWorkspace;

/// <summary>
/// 隔离的 ECL Player Workspace 扩展模块（ADR 0063）：
/// 1. 通用玩家个人工作空间，不限定内容必须与 Minecraft 相关，不强制绑定任何实例或项目层级；
/// 2. 提供自定义项目/分组、结构化表格（含防公式注入的 CSV/TSV 导入导出与损失边界说明）、
///    目标与层级任务（可解释进度推导，绝不静默篡改用户状态）、笔记与附件/引用管理；
/// 3. 玩家数据默认本地优先存于 self-data（经 Document Service 修订保存与冲突恢复），卸载不删除，不默认上传。
/// </summary>
public sealed class PlayerWorkspaceModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const int CurrentSchemaVersion = 1;
    private const string DbPath = "workspace-db.json";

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
            var code = sep > 0 ? exception.Message[..sep] : "workspace.error";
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
            "workspace.summary" => await GetSummaryAsync(context, cancellationToken).ConfigureAwait(false),
            "project.upsert" => await UpsertProjectAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "project.delete" => await DeleteProjectAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "table.upsert" => await UpsertTableAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "table.query" => await QueryTableAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "table.import-csv" => await ImportDelimitedTableAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "table.export-csv" => await ExportDelimitedTableAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "goal.upsert" => await UpsertGoalAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "task.upsert" => await UpsertTaskAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "note.upsert" => await UpsertNoteAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "attachment.link" => await LinkAttachmentAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "backup.export" => await ExportNativeBackupAsync(context, cancellationToken).ConfigureAwait(false),
            "native-ui" => await BuildNativeUiAsync(context, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"未知的 Player Workspace 命令：{command}"),
        };
    }

    private static async Task<string> GetSummaryAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            schemaVersion = db.SchemaVersion,
            localFirst = true,
            minecraftRequired = false,
            counts = new
            {
                projects = db.Projects.Count,
                tables = db.Tables.Count,
                goals = db.Goals.Count,
                tasks = db.Tasks.Count,
                notes = db.Notes.Count,
                attachments = db.Attachments.Count,
            },
            projects = db.Projects,
            tables = db.Tables.Select(t => new { t.Id, t.Name, t.ProjectId, columnCount = t.Columns.Count, rowCount = t.Rows.Count }).ToArray(),
            goals = db.Goals.Select(g => BuildGoalWithDerivedProgress(g, db.Tasks)).ToArray(),
            tasks = db.Tasks,
            notes = db.Notes,
            attachments = db.Attachments,
        }, EclJson.Default);
    }

    private static async Task<string> UpsertProjectAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ProjectUpsertRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Name))
        {
            throw new InvalidOperationException("workspace.project_name_required: 项目名称不能为空。");
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id.Trim();
        var project = new WorkspaceProject(
            id,
            req.Name.Trim(),
            req.Description?.Trim() ?? string.Empty,
            req.ParentProjectId?.Trim(),
            req.Tags ?? [],
            DateTimeOffset.UtcNow);

        var updated = db with
        {
            Projects = db.Projects.Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).Append(project).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { project }, EclJson.Default);
    }

    private static async Task<string> DeleteProjectAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<IdRequest>(payload);
        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var updated = db with
        {
            Projects = db.Projects.Where(p => !string.Equals(p.Id, req.Id, StringComparison.Ordinal)).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { deletedProjectId = req.Id, itemsPreserved = true }, EclJson.Default);
    }

    private static async Task<string> UpsertTableAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TableUpsertRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Name) || req.Columns is null || req.Columns.Count == 0)
        {
            throw new InvalidOperationException("workspace.table_invalid: 表格必须包含名称与至少一列。");
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id.Trim();
        var table = new WorkspaceTable(
            id,
            req.Name.Trim(),
            req.ProjectId?.Trim(),
            req.Columns,
            req.Rows ?? [],
            DateTimeOffset.UtcNow);
        var updated = db with
        {
            Tables = db.Tables.Where(t => !string.Equals(t.Id, id, StringComparison.Ordinal)).Append(table).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { table }, EclJson.Default);
    }

    private static async Task<string> QueryTableAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TableQueryRequest>(payload);
        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var table = db.Tables.FirstOrDefault(t => string.Equals(t.Id, req.TableId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("workspace.table_not_found: 找不到指定表格。");

        IEnumerable<Dictionary<string, string>> rows = table.Rows;
        if (!string.IsNullOrWhiteSpace(req.FilterColumn) && !string.IsNullOrWhiteSpace(req.FilterContains))
        {
            rows = rows.Where(r =>
                r.TryGetValue(req.FilterColumn, out var val) &&
                val.Contains(req.FilterContains, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(req.SortColumn))
        {
            rows = req.SortDescending
                ? rows.OrderByDescending(r => r.GetValueOrDefault(req.SortColumn, string.Empty), StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(r => r.GetValueOrDefault(req.SortColumn, string.Empty), StringComparer.OrdinalIgnoreCase);
        }

        var materialized = rows.ToArray();
        double? numericSum = null;
        if (!string.IsNullOrWhiteSpace(req.SumColumn))
        {
            double sum = 0;
            var any = false;
            foreach (var row in materialized)
            {
                if (row.TryGetValue(req.SumColumn, out var raw) &&
                    double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    sum += num;
                    any = true;
                }
            }

            numericSum = any ? Math.Round(sum, 4) : 0;
        }

        return JsonSerializer.Serialize(new
        {
            table.Id,
            table.Name,
            table.Columns,
            rowCount = materialized.Length,
            rows = materialized,
            sumColumn = req.SumColumn,
            numericSum,
        }, EclJson.Default);
    }

    private static async Task<string> ImportDelimitedTableAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TableImportCsvRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Content))
        {
            throw new InvalidOperationException("workspace.import_empty: 导入文本为空。");
        }

        var delimiter = string.Equals(req.Format, "tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
        var parsedRows = ParseDelimited(req.Content, delimiter);
        if (parsedRows.Count == 0 || parsedRows[0].Count == 0)
        {
            throw new InvalidOperationException("workspace.import_invalid: 未解析到有效表头行。");
        }

        var headers = parsedRows[0].Select((h, idx) => string.IsNullOrWhiteSpace(h) ? $"Column{idx + 1}" : h.Trim()).ToArray();
        var dataRows = new List<Dictionary<string, string>>();
        for (var i = 1; i < parsedRows.Count; i++)
        {
            var row = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var c = 0; c < headers.Length; c++)
            {
                row[headers[c]] = c < parsedRows[i].Count ? parsedRows[i][c] : string.Empty;
            }

            dataRows.Add(row);
        }

        if (req.PreviewOnly)
        {
            return JsonSerializer.Serialize(new
            {
                previewOnly = true,
                format = delimiter == '\t' ? "tsv" : "csv",
                columns = headers,
                rowCount = dataRows.Count,
                sampleRows = dataRows.Take(5).ToArray(),
                impactNotice = "预览阶段未写入工作空间；确认导入后将创建新表格或更新指定表格（ADR 0063 §4）。",
            }, EclJson.Default);
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.TargetTableId) ? Guid.NewGuid().ToString("N") : req.TargetTableId.Trim();
        var table = new WorkspaceTable(
            id,
            string.IsNullOrWhiteSpace(req.TableName) ? "Imported Table" : req.TableName.Trim(),
            req.ProjectId?.Trim(),
            headers.Select(h => new WorkspaceColumn(h, "text")).ToArray(),
            dataRows,
            DateTimeOffset.UtcNow);
        var updated = db with
        {
            Tables = db.Tables.Where(t => !string.Equals(t.Id, id, StringComparison.Ordinal)).Append(table).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            tableId = table.Id,
            tableName = table.Name,
            format = delimiter == '\t' ? "tsv" : "csv",
            importedRows = dataRows.Count,
            lossyRoundtripNotice = "CSV/TSV 仅保留纯文本单元格与列名，不保留项目关联或列类型元数据（ADR 0063 §4）。",
        }, EclJson.Default);
    }

    private static async Task<string> ExportDelimitedTableAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TableExportCsvRequest>(payload);
        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var table = db.Tables.FirstOrDefault(t => string.Equals(t.Id, req.TableId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("workspace.table_not_found: 找不到指定表格。");

        var delimiter = string.Equals(req.Format, "tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(delimiter, table.Columns.Select(c => EscapeDelimitedCell(c.Name, delimiter))));
        foreach (var row in table.Rows)
        {
            sb.AppendLine(string.Join(delimiter, table.Columns.Select(c =>
                EscapeDelimitedCell(row.GetValueOrDefault(c.Name, string.Empty), delimiter))));
        }

        return JsonSerializer.Serialize(new
        {
            tableId = table.Id,
            format = delimiter == '\t' ? "tsv" : "csv",
            formulaInjectionProtected = true,
            lossyRoundtripNotice = "已对以 =/+/-/@ 开头的单元格做防电子表格公式注入转义；CSV/TSV 导出不含项目层级与任务关联，完整迁移请使用 backup.export（ADR 0063 §4/§6）。",
            content = sb.ToString(),
        }, EclJson.Default);
    }

    private static async Task<string> UpsertGoalAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<GoalUpsertRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Title))
        {
            throw new InvalidOperationException("workspace.goal_title_required: 目标标题不能为空。");
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id.Trim();
        var goal = new WorkspaceGoal(
            id,
            req.Title.Trim(),
            req.ProjectId?.Trim(),
            req.Status?.Trim() ?? "active",
            req.AutoSuggestCompletion,
            DateTimeOffset.UtcNow);
        var updated = db with
        {
            Goals = db.Goals.Where(g => !string.Equals(g.Id, id, StringComparison.Ordinal)).Append(goal).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { goal = BuildGoalWithDerivedProgress(goal, updated.Tasks) }, EclJson.Default);
    }

    private static async Task<string> UpsertTaskAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<TaskUpsertRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Title))
        {
            throw new InvalidOperationException("workspace.task_title_required: 任务标题不能为空。");
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id.Trim();
        var task = new WorkspaceTask(
            id,
            req.Title.Trim(),
            req.ProjectId?.Trim(),
            req.GoalId?.Trim(),
            req.ParentTaskId?.Trim(),
            req.LinkedTableId?.Trim(),
            req.Completed,
            DateTimeOffset.UtcNow);
        var updated = db with
        {
            Tasks = db.Tasks.Where(t => !string.Equals(t.Id, id, StringComparison.Ordinal)).Append(task).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { task }, EclJson.Default);
    }

    private static async Task<string> UpsertNoteAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<NoteUpsertRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Title))
        {
            throw new InvalidOperationException("workspace.note_title_required: 笔记标题不能为空。");
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id.Trim();
        var note = new WorkspaceNote(
            id,
            req.Title.Trim(),
            req.Body ?? string.Empty,
            req.ProjectId?.Trim(),
            req.Tags ?? [],
            DateTimeOffset.UtcNow);
        var updated = db with
        {
            Notes = db.Notes.Where(n => !string.Equals(n.Id, id, StringComparison.Ordinal)).Append(note).ToArray(),
        };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { note }, EclJson.Default);
    }

    private static async Task<string> LinkAttachmentAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<AttachmentLinkRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.Label) || string.IsNullOrWhiteSpace(req.Target))
        {
            throw new InvalidOperationException("workspace.attachment_invalid: 附件/引用必须提供名称与目标。");
        }

        var kind = (req.Kind ?? "reference").Trim().ToLowerInvariant();
        if (kind is not ("reference" or "external-url" or "instance-ref" or "workspace-copy"))
        {
            kind = "reference";
        }

        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        var attachment = new WorkspaceAttachment(
            Guid.NewGuid().ToString("N"),
            req.Label.Trim(),
            kind,
            req.Target.Trim(),
            req.ProjectId?.Trim(),
            DateTimeOffset.UtcNow);
        var updated = db with { Attachments = [.. db.Attachments, attachment] };
        await SaveDbAsync(context, updated, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            attachment,
            privacyNotice = "保存外部链接或实例引用不会自动访问目标站点、不会自动复制文件，也不向其他扩展授予访问权（ADR 0063 §7）。",
        }, EclJson.Default);
    }

    private static async Task<string> ExportNativeBackupAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            backupSchemaVersion = CurrentSchemaVersion,
            exportedAtUtc = DateTimeOffset.UtcNow,
            losslessNativeFormat = true,
            data = db,
        }, EclJson.Default);
    }

    private static async Task<string> BuildNativeUiAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var db = await LoadDbAsync(context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL 玩家工作空间（Player Workspace）",
            children = new object[]
            {
                new
                {
                    type = "text",
                    id = "pw-summary",
                    text = $"本地优先通用工作空间（不限 Minecraft 用途）：{db.Projects.Count} 个项目 · {db.Tables.Count} 张表格 · {db.Goals.Count} 个目标 · {db.Tasks.Count} 项任务 · {db.Notes.Count} 篇笔记。",
                },
            },
        }, EclJson.Default);
    }

    private static object BuildGoalWithDerivedProgress(WorkspaceGoal goal, IReadOnlyList<WorkspaceTask> tasks)
    {
        var linked = tasks.Where(t => string.Equals(t.GoalId, goal.Id, StringComparison.Ordinal)).ToArray();
        var completed = linked.Count(t => t.Completed);
        var ratio = linked.Length == 0 ? 0.0 : Math.Round((double)completed / linked.Length, 3);
        return new
        {
            goal.Id,
            goal.Title,
            goal.ProjectId,
            goal.Status,
            goal.AutoSuggestCompletion,
            linkedTaskCount = linked.Length,
            completedTaskCount = completed,
            derivedProgressRatio = ratio,
            progressExplanation = linked.Length == 0
                ? "无关联任务，目标状态完全由玩家手动维护。"
                : $"由 {completed}/{linked.Length} 个关联任务推导；不会静默修改目标完成状态（ADR 0063 §5）。",
        };
    }

    internal static string EscapeDelimitedCell(string raw, char delimiter)
    {
        var value = raw ?? string.Empty;
        // ADR 0063 §4：防止电子表格软件将不可信文本误执行为公式
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        var needsQuotes = value.Contains(delimiter) || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        return needsQuotes ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static List<List<string>> ParseDelimited(string content, char delimiter)
    {
        var rows = new List<List<string>>();
        var currentRow = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == delimiter)
            {
                currentRow.Add(cell.ToString());
                cell.Clear();
            }
            else if (ch == '\r')
            {
                if (i + 1 < content.Length && content[i + 1] == '\n')
                {
                    i++;
                }

                currentRow.Add(cell.ToString());
                cell.Clear();
                rows.Add(currentRow);
                currentRow = [];
            }
            else if (ch == '\n')
            {
                currentRow.Add(cell.ToString());
                cell.Clear();
                rows.Add(currentRow);
                currentRow = [];
            }
            else
            {
                cell.Append(ch);
            }
        }

        if (cell.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(cell.ToString());
            rows.Add(currentRow);
        }

        return rows;
    }

    private static async Task<WorkspaceDb> LoadDbAsync(
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var read = await context.ReadSelfDataAsync(DbPath, cancellationToken).ConfigureAwait(false);
        if (!read.Success || read.Content is null || read.Content.Length == 0)
        {
            return new WorkspaceDb(CurrentSchemaVersion, [], [], [], [], [], []);
        }

        try
        {
            var db = JsonSerializer.Deserialize<WorkspaceDb>(read.Content, EclJson.Default);
            return db ?? new WorkspaceDb(CurrentSchemaVersion, [], [], [], [], [], []);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("workspace.db_corrupt: 工作空间数据文件损坏，已停止覆盖以保护玩家数据。");
        }
    }

    private static async Task SaveDbAsync(
        AdditionHostContext context,
        WorkspaceDb db,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(db, EclJson.Default));
        var open = await context.ExecuteDocumentOperationAsync(
            new AdditionDocumentRequest("open", "self-data", DbPath),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (open.Success && !string.IsNullOrWhiteSpace(open.PayloadJson))
        {
            using var doc = JsonDocument.Parse(open.PayloadJson);
            var sessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
            var rev = doc.RootElement.TryGetProperty("revision", out var r) ? r.GetInt32() : 0;
            var update = await context.ExecuteDocumentOperationAsync(
                new AdditionDocumentRequest("update", SessionId: sessionId, ExpectedRevision: rev),
                bytes,
                cancellationToken).ConfigureAwait(false);
            if (!update.Success)
            {
                await context.ExecuteDocumentOperationAsync(
                    new AdditionDocumentRequest("close", SessionId: sessionId, DiscardChanges: true),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException($"{update.ErrorCode ?? "workspace.save_failed"}: {update.ErrorMessage}");
            }

            using var uDoc = JsonDocument.Parse(update.PayloadJson!);
            var nextRev = uDoc.RootElement.TryGetProperty("revision", out var nr) ? nr.GetInt32() : rev + 1;
            var save = await context.ExecuteDocumentOperationAsync(
                new AdditionDocumentRequest("save", SessionId: sessionId, ExpectedRevision: nextRev),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await context.ExecuteDocumentOperationAsync(
                new AdditionDocumentRequest("close", SessionId: sessionId, DiscardChanges: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!save.Success)
            {
                throw new InvalidOperationException($"{save.ErrorCode ?? "workspace.save_conflict"}: {save.ErrorMessage}");
            }

            return;
        }

        var write = await context.WriteSelfDataAsync(DbPath, bytes, cancellationToken).ConfigureAwait(false);
        if (!write.Success)
        {
            throw new InvalidOperationException($"{write.ErrorCode ?? "workspace.save_failed"}: {write.ErrorMessage}");
        }
    }

    private static T ParsePayload<T>(string? payload)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("workspace.payload_missing: 命令缺少 JSON 参数。");
        }

        return JsonSerializer.Deserialize<T>(payload, EclJson.Default)
               ?? throw new InvalidOperationException("workspace.payload_invalid: 命令参数无效。");
    }

    private sealed record IdRequest(string Id);

    private sealed record ProjectUpsertRequest(
        string? Id,
        string Name,
        string? Description = null,
        string? ParentProjectId = null,
        IReadOnlyList<string>? Tags = null);

    private sealed record TableUpsertRequest(
        string? Id,
        string Name,
        string? ProjectId,
        IReadOnlyList<WorkspaceColumn> Columns,
        IReadOnlyList<Dictionary<string, string>>? Rows = null);

    private sealed record TableQueryRequest(
        string TableId,
        string? FilterColumn = null,
        string? FilterContains = null,
        string? SortColumn = null,
        bool SortDescending = false,
        string? SumColumn = null);

    private sealed record TableImportCsvRequest(
        string Content,
        string? Format = "csv",
        string? TableName = null,
        string? ProjectId = null,
        string? TargetTableId = null,
        bool PreviewOnly = false);

    private sealed record TableExportCsvRequest(string TableId, string? Format = "csv");

    private sealed record GoalUpsertRequest(
        string? Id,
        string Title,
        string? ProjectId = null,
        string? Status = "active",
        bool AutoSuggestCompletion = false);

    private sealed record TaskUpsertRequest(
        string? Id,
        string Title,
        string? ProjectId = null,
        string? GoalId = null,
        string? ParentTaskId = null,
        string? LinkedTableId = null,
        bool Completed = false);

    private sealed record NoteUpsertRequest(
        string? Id,
        string Title,
        string? Body = null,
        string? ProjectId = null,
        IReadOnlyList<string>? Tags = null);

    private sealed record AttachmentLinkRequest(
        string Label,
        string Target,
        string? Kind = "reference",
        string? ProjectId = null);

    private sealed record WorkspaceColumn(string Name, string Type);

    private sealed record WorkspaceProject(
        string Id,
        string Name,
        string Description,
        string? ParentProjectId,
        IReadOnlyList<string> Tags,
        DateTimeOffset UpdatedAtUtc);

    private sealed record WorkspaceTable(
        string Id,
        string Name,
        string? ProjectId,
        IReadOnlyList<WorkspaceColumn> Columns,
        IReadOnlyList<Dictionary<string, string>> Rows,
        DateTimeOffset UpdatedAtUtc);

    private sealed record WorkspaceGoal(
        string Id,
        string Title,
        string? ProjectId,
        string Status,
        bool AutoSuggestCompletion,
        DateTimeOffset UpdatedAtUtc);

    private sealed record WorkspaceTask(
        string Id,
        string Title,
        string? ProjectId,
        string? GoalId,
        string? ParentTaskId,
        string? LinkedTableId,
        bool Completed,
        DateTimeOffset UpdatedAtUtc);

    private sealed record WorkspaceNote(
        string Id,
        string Title,
        string Body,
        string? ProjectId,
        IReadOnlyList<string> Tags,
        DateTimeOffset UpdatedAtUtc);

    private sealed record WorkspaceAttachment(
        string Id,
        string Label,
        string Kind,
        string Target,
        string? ProjectId,
        DateTimeOffset CreatedAtUtc);

    private sealed record WorkspaceDb(
        int SchemaVersion,
        IReadOnlyList<WorkspaceProject> Projects,
        IReadOnlyList<WorkspaceTable> Tables,
        IReadOnlyList<WorkspaceGoal> Goals,
        IReadOnlyList<WorkspaceTask> Tasks,
        IReadOnlyList<WorkspaceNote> Notes,
        IReadOnlyList<WorkspaceAttachment> Attachments);
}
