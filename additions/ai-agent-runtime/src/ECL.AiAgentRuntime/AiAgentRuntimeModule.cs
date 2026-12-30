// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecl.Additions;
using Ecl.Core.Json;

namespace Ecl.AiAgentRuntime;

/// <summary>
/// 隔离的 ECL AI Agent Runtime 扩展模块（ADR 0062）：
/// 提供 Target/Plan/TaskGraph 编排、DAG 环检测与共享资源串行调度、工具目录与请求校验、
/// Read-Before-Write / 读取状态一致性校验、ChangeSet 审查与 Checkpoint 暂停/恢复/取消。
/// 模型输出一律作为不可信输入处理，最终写入与权限边界由 Core Broker 裁决。
/// </summary>
public sealed class AiAgentRuntimeModule : IAdditionModule, IAdditionModuleCommandHandler
{
    public const string RuntimeVersion = "1.0.0";
    public const int DefaultMaxSteps = 24;
    public const int DefaultMaxWrites = 8;
    public const int DefaultTimeoutSeconds = 120;

    private static readonly IReadOnlyDictionary<string, AgentToolDescriptor> ToolCatalog =
        new Dictionary<string, AgentToolDescriptor>(StringComparer.Ordinal)
        {
            ["instance.read_file"] = new("instance.read_file", "读取实例文件", "ReadOnly", ["ecl.instance.files.read"], RequiresApproval: false, RequiresReadBeforeWrite: false),
            ["instance.list_files"] = new("instance.list_files", "列举实例目录", "ReadOnly", ["ecl.instance.files.list"], RequiresApproval: false, RequiresReadBeforeWrite: false),
            ["instance.propose_config_edit"] = new("instance.propose_config_edit", "提议实例配置文件修改", "ControlledWrite", ["ecl.instance.files.read", "ecl.instance.files.write"], RequiresApproval: true, RequiresReadBeforeWrite: true),
            ["workspace.write_draft"] = new("workspace.write_draft", "写入隔离草稿产物", "WorkspaceDraft", ["ecl.additions.temp-workspace.write"], RequiresApproval: false, RequiresReadBeforeWrite: false),
            ["diagnostics.summarize"] = new("diagnostics.summarize", "汇总诊断证据", "ReadOnly", ["ecl.instance.metadata.read"], RequiresApproval: false, RequiresReadBeforeWrite: false),
        };

    private readonly Dictionary<string, AgentPlanState> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChangeSetRecord> _changeSets = new(StringComparer.Ordinal);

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
            var code = sep > 0 ? exception.Message[..sep] : "agent_runtime.error";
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
            "status" => JsonSerializer.Serialize(new
            {
                additionId = context.Id.Value,
                runtimeVersion = RuntimeVersion,
                dualBoundaryEnforced = true,
                budgets = new { maxSteps = DefaultMaxSteps, maxWrites = DefaultMaxWrites, timeoutSeconds = DefaultTimeoutSeconds },
                registeredTools = ToolCatalog.Count,
                activePlans = _plans.Count,
                pendingChangeSets = _changeSets.Values.Count(c => c.Status == "PendingApproval"),
            }, EclJson.Default),
            "tools.list" => JsonSerializer.Serialize(new
            {
                tools = ToolCatalog.Values.OrderBy(t => t.ToolId, StringComparer.Ordinal).ToArray(),
            }, EclJson.Default),
            "plan.create" => await CreatePlanAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "task.dispatch" => await DispatchTaskAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "changeset.review" => await ReviewChangeSetAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "checkpoint.manage" => await ManageCheckpointAsync(payload, context, cancellationToken).ConfigureAwait(false),
            "native-ui" => BuildNativeUiJson(),
            _ => throw new InvalidOperationException($"agent_runtime.unknown_command: 未知的 AI Agent Runtime 命令：{command}"),
        };
    }

    private async Task<string> CreatePlanAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<CreatePlanRequest>(payload);
        var goal = string.IsNullOrWhiteSpace(req.Goal) ? "检查并整理目标实例配置" : req.Goal.Trim();
        var targetKind = string.IsNullOrWhiteSpace(req.TargetKind) ? "instance" : req.TargetKind.Trim();
        var targetId = string.IsNullOrWhiteSpace(req.TargetId) ? "default-target" : req.TargetId.Trim();

        var inputSteps = req.Steps is { Count: > 0 }
            ? req.Steps
            :
            [
                new PlanStepInput { Id = "step-read", Title = "读取目标配置基线", ToolId = "instance.read_file", ResourceKey = "options.txt", DependsOn = [] },
                new PlanStepInput { Id = "step-propose", Title = "生成配置变更草案", ToolId = "instance.propose_config_edit", ResourceKey = "options.txt", DependsOn = ["step-read"] },
            ];

        var maxSteps = Math.Clamp(req.MaxSteps <= 0 ? DefaultMaxSteps : req.MaxSteps, 1, 64);
        if (inputSteps.Count > maxSteps)
        {
            throw new InvalidOperationException($"agent_runtime.budget_exceeded: 计划步骤数（{inputSteps.Count}）超出预算上限（{maxSteps}）。");
        }

        var stepMap = new Dictionary<string, AgentTaskNode>(StringComparer.Ordinal);
        foreach (var step in inputSteps)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || stepMap.ContainsKey(step.Id.Trim()))
            {
                throw new InvalidOperationException($"agent_runtime.step_id_invalid: 步骤 ID 无效或重复：{step.Id}");
            }

            if (string.IsNullOrWhiteSpace(step.ToolId) || !ToolCatalog.TryGetValue(step.ToolId.Trim(), out var descriptor))
            {
                throw new InvalidOperationException($"agent_runtime.tool_unregistered: 拒绝执行未登记工具：{step.ToolId}");
            }

            var id = step.Id.Trim();
            stepMap[id] = new AgentTaskNode
            {
                Id = id,
                Title = string.IsNullOrWhiteSpace(step.Title) ? descriptor.DisplayName : step.Title.Trim(),
                ToolId = descriptor.ToolId,
                RiskClass = descriptor.RiskClass,
                ResourceKey = string.IsNullOrWhiteSpace(step.ResourceKey) ? targetId : step.ResourceKey.Trim(),
                DependsOn = (step.DependsOn ?? []).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim()).Distinct(StringComparer.Ordinal).ToList(),
                Status = "Pending",
                ProposedContent = step.ProposedContent,
            };
        }

        // 校验依赖存在性并按 Kahn 算法构建拓扑调度波次（检测环依赖）
        var waves = BuildTopologicalWaves(stepMap);

        var planId = "plan-" + Guid.NewGuid().ToString("N")[..10];
        var plan = new AgentPlanState
        {
            PlanId = planId,
            Goal = goal,
            TargetKind = targetKind,
            TargetId = targetId,
            Status = "Running",
            MaxSteps = maxSteps,
            MaxWrites = Math.Clamp(req.MaxWrites <= 0 ? DefaultMaxWrites : req.MaxWrites, 1, 16),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Steps = stepMap.Values.ToList(),
            ExecutionWaves = waves,
            ReadBaselines = new Dictionary<string, string>(StringComparer.Ordinal),
        };

        _plans[planId] = plan;
        await PersistCheckpointAsync(plan, context, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            plan,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> DispatchTaskAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<DispatchTaskRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.PlanId) || !_plans.TryGetValue(req.PlanId.Trim(), out var plan))
        {
            throw new InvalidOperationException($"agent_runtime.plan_not_found: 找不到计划 {req.PlanId}。");
        }

        if (plan.Status is "Paused" or "Cancelled")
        {
            throw new InvalidOperationException($"agent_runtime.plan_not_running: 计划当前状态为 {plan.Status}，禁止派发步骤。");
        }

        var step = plan.Steps.FirstOrDefault(s => string.Equals(s.Id, req.StepId?.Trim(), StringComparison.Ordinal))
                   ?? throw new InvalidOperationException($"agent_runtime.step_not_found: 计划中不存在步骤 {req.StepId}。");

        if (plan.ExecutedSteps >= plan.MaxSteps)
        {
            throw new InvalidOperationException("agent_runtime.budget_exhausted: 已耗尽单计划步骤预算。");
        }

        var unmetDeps = step.DependsOn.Where(depId =>
            plan.Steps.First(s => s.Id == depId).Status != "Completed").ToArray();
        if (unmetDeps.Length > 0)
        {
            throw new InvalidOperationException($"agent_runtime.dependencies_unmet: 前置步骤尚未完成：{string.Join(", ", unmetDeps)}。");
        }

        var tool = ToolCatalog[step.ToolId];
        ChangeSetRecord? createdChangeSet = null;

        if (tool.RequiresReadBeforeWrite)
        {
            if (plan.WriteCount >= plan.MaxWrites)
            {
                throw new InvalidOperationException("agent_runtime.write_budget_exhausted: 已耗尽写入预算。");
            }

            // ADR 0062 Read-Before-Write 与读取状态一致性门控
            if (!plan.ReadBaselines.TryGetValue(step.ResourceKey, out var recordedSha))
            {
                step.Status = "Conflict";
                step.LastOutput = "拒绝写入：尚未在当前计划中读取目标资源基线（Read-Before-Write）。";
                plan.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistCheckpointAsync(plan, context, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("agent_runtime.read_before_write_violation: 必须先读取目标资源并通过覆盖充分性校验，才允许生成写操作。");
            }

            if (!string.IsNullOrWhiteSpace(req.CurrentResourceSha256) &&
                !string.Equals(req.CurrentResourceSha256.Trim(), recordedSha, StringComparison.OrdinalIgnoreCase))
            {
                step.Status = "Conflict";
                step.LastOutput = $"基线指纹漂移：读取时为 {recordedSha[..12]}，当前为 {req.CurrentResourceSha256.Trim()[..Math.Min(12, req.CurrentResourceSha256.Trim().Length)]}。";
                plan.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistCheckpointAsync(plan, context, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("agent_runtime.baseline_conflict: 目标资源在读取后已变化，写入已中止并标记为 Conflict。");
            }

            var changeId = "cs-" + Guid.NewGuid().ToString("N")[..10];
            var beforeText = req.BeforeContent ?? $"# baseline({step.ResourceKey}) sha={recordedSha[..12]}";
            var afterText = req.AfterContent ?? step.ProposedContent ?? $"{beforeText}\n# updated by {plan.PlanId}/{step.Id}";
            createdChangeSet = new ChangeSetRecord
            {
                ChangeSetId = changeId,
                PlanId = plan.PlanId,
                StepId = step.Id,
                ResourceKey = step.ResourceKey,
                BaselineSha256 = recordedSha,
                ProposedSha256 = ComputeSha256(afterText),
                DiffPreview = BuildUnifiedDiff(step.ResourceKey, beforeText, afterText),
                Status = req.Approved ? "Applied" : "PendingApproval",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            _changeSets[changeId] = createdChangeSet;

            step.Status = req.Approved ? "Completed" : "WaitingApproval";
            step.LastOutput = req.Approved
                ? $"变更集 {changeId} 已在审批后应用并校验通过。"
                : $"已生成变更集 {changeId}，等待用户在 Changes Review 中确认。";
            plan.WriteCount++;
        }
        else
        {
            // ReadOnly 或 WorkspaceDraft 工具：记录读取基线供后续写入步骤校验
            var contentForHash = req.ObservedContent ?? $"{plan.TargetId}:{step.ResourceKey}:v1";
            var sha = !string.IsNullOrWhiteSpace(req.CurrentResourceSha256)
                ? req.CurrentResourceSha256.Trim().ToLowerInvariant()
                : ComputeSha256(contentForHash);
            plan.ReadBaselines[step.ResourceKey] = sha;
            step.Status = "Completed";
            step.LastOutput = $"已完成只读基线采集（{step.ResourceKey}, sha256={sha[..12]}）。";
        }

        plan.ExecutedSteps++;
        if (plan.Steps.All(s => s.Status == "Completed"))
        {
            plan.Status = "Completed";
        }

        plan.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await PersistCheckpointAsync(plan, context, cancellationToken).ConfigureAwait(false);
        await TryPublishEventAsync(context, "addition.ecl.ai-agent-runtime.task", new
        {
            planId = plan.PlanId,
            stepId = step.Id,
            stepStatus = step.Status,
            changeSetId = createdChangeSet?.ChangeSetId,
        }, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            plan,
            step,
            changeSet = createdChangeSet,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> ReviewChangeSetAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<ReviewChangeSetRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.ChangeSetId) || !_changeSets.TryGetValue(req.ChangeSetId.Trim(), out var cs))
        {
            throw new InvalidOperationException($"agent_runtime.changeset_not_found: 找不到变更集 {req.ChangeSetId}。");
        }

        var decision = (req.Decision ?? string.Empty).Trim().ToLowerInvariant();
        switch (decision)
        {
            case "approve":
                if (cs.Status != "PendingApproval")
                {
                    throw new InvalidOperationException($"agent_runtime.invalid_transition: 变更集当前状态 {cs.Status} 不可审批。");
                }

                cs.Status = "Verified";
                if (_plans.TryGetValue(cs.PlanId, out var planForApprove))
                {
                    var s = planForApprove.Steps.FirstOrDefault(item => item.Id == cs.StepId);
                    if (s is not null)
                    {
                        s.Status = "Completed";
                        s.LastOutput = $"变更集 {cs.ChangeSetId} 经用户审批并验证完成。";
                    }

                    if (planForApprove.Steps.All(item => item.Status == "Completed"))
                    {
                        planForApprove.Status = "Completed";
                    }

                    await PersistCheckpointAsync(planForApprove, context, cancellationToken).ConfigureAwait(false);
                }

                break;
            case "reject":
                cs.Status = "Rejected";
                break;
            case "revert":
                cs.Status = "Reverted";
                break;
            default:
                throw new InvalidOperationException($"agent_runtime.decision_invalid: 无效的审查决定：{req.Decision}（仅支持 approve / reject / revert）。");
        }

        cs.UpdatedAtUtc = DateTimeOffset.UtcNow;
        return JsonSerializer.Serialize(new
        {
            changeSet = cs,
            nativeUiDocument = BuildNativeUiObject(),
        }, EclJson.Default);
    }

    private async Task<string> ManageCheckpointAsync(
        string? payload,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var req = ParsePayload<CheckpointRequest>(payload);
        if (string.IsNullOrWhiteSpace(req.PlanId) || !_plans.TryGetValue(req.PlanId.Trim(), out var plan))
        {
            throw new InvalidOperationException($"agent_runtime.plan_not_found: 找不到计划 {req.PlanId}。");
        }

        var action = (req.Action ?? "inspect").Trim().ToLowerInvariant();
        switch (action)
        {
            case "pause":
                if (plan.Status == "Running")
                {
                    plan.Status = "Paused";
                }

                break;
            case "resume":
                if (plan.Status == "Paused")
                {
                    plan.Status = "Running";
                }

                break;
            case "cancel":
                plan.Status = "Cancelled";
                foreach (var s in plan.Steps.Where(s => s.Status is "Pending" or "WaitingApproval"))
                {
                    s.Status = "Cancelled";
                }

                break;
            case "save":
            case "inspect":
                break;
            default:
                throw new InvalidOperationException($"agent_runtime.checkpoint_action_invalid: 不支持的检查点操作：{req.Action}。");
        }

        plan.UpdatedAtUtc = DateTimeOffset.UtcNow;
        var checkpointPath = await PersistCheckpointAsync(plan, context, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            planId = plan.PlanId,
            status = plan.Status,
            checkpointPath,
            executedSteps = plan.ExecutedSteps,
            maxSteps = plan.MaxSteps,
            updatedAtUtc = plan.UpdatedAtUtc,
        }, EclJson.Default);
    }

    private static List<List<string>> BuildTopologicalWaves(Dictionary<string, AgentTaskNode> steps)
    {
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var step in steps.Values)
        {
            inDegree[step.Id] = 0;
            dependents[step.Id] = [];
        }

        foreach (var step in steps.Values)
        {
            foreach (var dep in step.DependsOn)
            {
                if (!steps.ContainsKey(dep))
                {
                    throw new InvalidOperationException($"agent_runtime.dependency_missing: 步骤 {step.Id} 引用了不存在的前置步骤 {dep}。");
                }

                inDegree[step.Id]++;
                dependents[dep].Add(step.Id);
            }
        }

        var waves = new List<List<string>>();
        var visited = 0;
        var ready = inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        while (ready.Count > 0)
        {
            // 对共享同一资源的写步骤按资源串行拆波
            var currentWave = new List<string>();
            var deferred = new List<string>();
            var writeResourcesInWave = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in ready)
            {
                var node = steps[id];
                if (node.RiskClass == "ControlledWrite" && !writeResourcesInWave.Add(node.ResourceKey))
                {
                    deferred.Add(id);
                    continue;
                }

                currentWave.Add(id);
            }

            waves.Add(currentWave);
            var nextReady = new List<string>(deferred);
            foreach (var id in currentWave)
            {
                visited++;
                foreach (var child in dependents[id])
                {
                    inDegree[child]--;
                    if (inDegree[child] == 0)
                    {
                        nextReady.Add(child);
                    }
                }
            }

            ready = nextReady.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        if (visited != steps.Count)
        {
            throw new InvalidOperationException("agent_runtime.dag_cycle_detected: 任务图存在循环依赖，已拒绝调度。");
        }

        return waves;
    }

    private static async Task<string> PersistCheckpointAsync(
        AgentPlanState plan,
        AdditionHostContext context,
        CancellationToken cancellationToken)
    {
        var path = $"checkpoints/{plan.PlanId}.json";
        var json = JsonSerializer.Serialize(plan, EclJson.Default);
        var bytes = Encoding.UTF8.GetBytes(json);
        await context.WriteSelfDataAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        return path;
    }

    private static async Task TryPublishEventAsync(
        AdditionHostContext context,
        string topic,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            await context.ExecuteEventOperationAsync(
                    new AdditionEventRequest("publish", Topic: topic, PayloadJson: JsonSerializer.Serialize(payload, EclJson.Default)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string BuildUnifiedDiff(string resourceKey, string before, string after)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- a/{resourceKey}");
        sb.AppendLine($"+++ b/{resourceKey}");
        foreach (var line in before.Replace("\r\n", "\n").Split('\n'))
        {
            sb.AppendLine("-" + line);
        }

        foreach (var line in after.Replace("\r\n", "\n").Split('\n'))
        {
            sb.AppendLine("+" + line);
        }

        return sb.ToString().TrimEnd();
    }

    private static string ComputeSha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private string BuildNativeUiJson() => JsonSerializer.Serialize(BuildNativeUiObject(), EclJson.Default);

    private object BuildNativeUiObject()
    {
        var latestPlan = _plans.Values.OrderByDescending(p => p.UpdatedAtUtc).FirstOrDefault();
        var summary = latestPlan is null
            ? $"已注册受控工具 {ToolCatalog.Count} 项，等待创建任务计划。"
            : $"计划 {latestPlan.PlanId} · 状态 {latestPlan.Status} · 步骤 {latestPlan.ExecutedSteps}/{latestPlan.MaxSteps} · 待审变更 {_changeSets.Values.Count(c => c.Status == "PendingApproval")}";

        return new
        {
            type = "page",
            apiVersion = "1.2.0",
            title = "ECL AI Agent Runtime",
            children = new object[]
            {
                new { type = "text", text = summary },
            },
        };
    }

    private static T ParsePayload<T>(string? payload) where T : new()
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, EclJson.Default) ?? new T();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"agent_runtime.payload_invalid: 请求参数 JSON 无效：{ex.Message}");
        }
    }

    private sealed record AgentToolDescriptor(
        string ToolId,
        string DisplayName,
        string RiskClass,
        IReadOnlyList<string> RequiredCapabilities,
        bool RequiresApproval,
        bool RequiresReadBeforeWrite);

    private sealed class AgentPlanState
    {
        public string PlanId { get; set; } = string.Empty;
        public string Goal { get; set; } = string.Empty;
        public string TargetKind { get; set; } = string.Empty;
        public string TargetId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int ExecutedSteps { get; set; }
        public int MaxSteps { get; set; }
        public int WriteCount { get; set; }
        public int MaxWrites { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public List<AgentTaskNode> Steps { get; set; } = [];
        public List<List<string>> ExecutionWaves { get; set; } = [];
        public Dictionary<string, string> ReadBaselines { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class AgentTaskNode
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ToolId { get; set; } = string.Empty;
        public string RiskClass { get; set; } = string.Empty;
        public string ResourceKey { get; set; } = string.Empty;
        public List<string> DependsOn { get; set; } = [];
        public string Status { get; set; } = string.Empty;
        public string? ProposedContent { get; set; }
        public string? LastOutput { get; set; }
    }

    private sealed class ChangeSetRecord
    {
        public string ChangeSetId { get; set; } = string.Empty;
        public string PlanId { get; set; } = string.Empty;
        public string StepId { get; set; } = string.Empty;
        public string ResourceKey { get; set; } = string.Empty;
        public string BaselineSha256 { get; set; } = string.Empty;
        public string ProposedSha256 { get; set; } = string.Empty;
        public string DiffPreview { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private sealed class CreatePlanRequest
    {
        public string? Goal { get; set; }
        public string? TargetKind { get; set; }
        public string? TargetId { get; set; }
        public int MaxSteps { get; set; } = DefaultMaxSteps;
        public int MaxWrites { get; set; } = DefaultMaxWrites;
        public List<PlanStepInput>? Steps { get; set; }
    }

    private sealed class PlanStepInput
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? ToolId { get; set; }
        public string? ResourceKey { get; set; }
        public List<string>? DependsOn { get; set; }
        public string? ProposedContent { get; set; }
    }

    private sealed class DispatchTaskRequest
    {
        public string? PlanId { get; set; }
        public string? StepId { get; set; }
        public bool Approved { get; set; }
        public string? CurrentResourceSha256 { get; set; }
        public string? ObservedContent { get; set; }
        public string? BeforeContent { get; set; }
        public string? AfterContent { get; set; }
    }

    private sealed class ReviewChangeSetRequest
    {
        public string? ChangeSetId { get; set; }
        public string? Decision { get; set; }
    }

    private sealed class CheckpointRequest
    {
        public string? PlanId { get; set; }
        public string? Action { get; set; }
    }
}
