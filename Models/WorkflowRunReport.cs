using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTransfer.Models;

/// <summary>
/// 一次工作流运行的完整报告（含每节点明细）。与现有 <see cref="NodeResult"/> 共用同一契约，
/// 可整体 JSON 序列化后经 DatabaseService.AddWorkflowRun 写入 workflow_runs.Report。
/// </summary>
public sealed class WorkflowRunReport
{
    /// <summary>运行标识（每次运行唯一）。</summary>
    public string RunId { get; set; } = Guid.NewGuid().ToString();

    public string WorkflowId { get; set; } = string.Empty;
    public string WorkflowName { get; set; } = string.Empty;

    public DateTime StartedAt { get; set; } = DateTime.Now;
    public DateTime? FinishedAt { get; set; }

    /// <summary>运行总状态：Running / Completed / Failed / Canceled / Stopped。</summary>
    public string Status { get; set; } = "Running";

    /// <summary>是否为试运行（不落库）。</summary>
    public bool IsTrial { get; set; }

    /// <summary>每节点结果明细，按执行顺序排列。</summary>
    public List<NodeResult> Nodes { get; set; } = new();

    /// <summary>整体运行摘要（如：成功 5 项 / 失败 1 项，共耗时 xx 毫秒）。</summary>
    public string Summary { get; set; } = string.Empty;

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static WorkflowRunReport? FromJson(string json)
        => JsonSerializer.Deserialize<WorkflowRunReport>(json, JsonOpts);

    /// <summary>生成易读的纯文本摘要日志（拼接每节点结果）。</summary>
    public string ToText()
    {
        var lines = new List<string> { $"工作流[{WorkflowName}] 状态={Status} 开始={StartedAt:O}" };
        foreach (var n in Nodes)
            lines.Add($"[{(n.Success ? "OK" : "FAIL")}] {n.NodeType} {n.Message} | 影响{n.AffectedCount}项/{n.AffectedBytes}字节 | {n.ElapsedMs}ms");
        return string.Join(Environment.NewLine, lines);
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };
}