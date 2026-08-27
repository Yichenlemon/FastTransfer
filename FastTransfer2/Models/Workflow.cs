using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTransfer.Models;

/// <summary>工作流触发类型。</summary>
public enum TriggerType
{
    Manual,
    Schedule,
    FileChanged,
    DeviceInserted,
    DeviceRemoved,
    AppStartup,
    Polling
}

/// <summary>工作流节点类型。</summary>
public enum NodeType
{
    Start,
    End,
    Action,
    Condition,
    Loop,
    Transfer,
    Sync,
    Rename,
    Organize,
    Backup,
    Archive,
    Verify,
    Wait,
    Notify,
    Report,
    InstallApk,
    Screenshot,
    RunShell,
    Open,
    Assign,
    Clipboard,
    Retry,
    Stop
}

/// <summary>统一触发契约（§3.1），以 JSON 序列化入库。</summary>
public sealed class Trigger
{
    public TriggerType Type { get; set; } = TriggerType.Manual;
    public string Cron { get; set; } = string.Empty;        // 定时
    public string Path { get; set; } = string.Empty;        // 文件变动/轮询
    public string DeviceEvent { get; set; } = string.Empty; // 设备事件
    public int IntervalSeconds { get; set; }                 // 轮询/每N分钟
    public bool Once { get; set; }

    public static Trigger Manual() => new() { Type = TriggerType.Manual };
    public string Describe()
    {
        return Type switch
        {
            TriggerType.Manual => "手动",
            TriggerType.Schedule => string.IsNullOrWhiteSpace(Cron) ? "定时" : $"定时 {Cron}",
            TriggerType.FileChanged => $"文件变动 {Path}",
            TriggerType.DeviceInserted => "设备插入",
            TriggerType.DeviceRemoved => "设备断开",
            TriggerType.AppStartup => "应用启动",
            TriggerType.Polling => $"轮询(每{IntervalSeconds}s) {Path}",
            _ => Type.ToString()
        };
    }
}

/// <summary>工作流节点（§3.1）：数据契约，L1/L2/L3 渲染与状态机执行共用。</summary>
public sealed class Node
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public NodeType Type { get; set; } = NodeType.Action;
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, string> Params { get; set; } = new();
    public List<string> Inputs { get; set; } = new();   // 变量引用
    public List<string> Outputs { get; set; } = new();  // 输出定义

    [JsonIgnore]
    public int Depth { get; set; }

    [JsonIgnore]
    public List<Node> Children { get; set; } = new();   // 嵌套块(L2：if/loop 的子节点)

    /// <summary>条件/循环的真/假分支（L3 自由连线）。</summary>
    [JsonIgnore]
    public List<string> TrueTargets { get; set; } = new();

    [JsonIgnore]
    public List<string> FalseTargets { get; set; } = new();

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Type.ToString() : Name;
}

/// <summary>第一节点的 lambda 运行结果（每步真实输出值，供报告）。</summary>
public sealed class NodeResult
{
    public string NodeId { get; set; } = string.Empty;
    public string NodeType { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public long AffectedCount { get; set; }
    public long AffectedBytes { get; set; }
    public long ElapsedMs { get; set; }
    public DateTime RanAt { get; set; } = DateTime.Now;
}

/// <summary>统一工作流定义。存储/渲染/执行共用同一份 JSON 契约。</summary>
public sealed class Workflow
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public Trigger Trigger { get; set; } = Trigger.Manual();
    public List<Node> Nodes { get; set; } = new();
    public int Version { get; set; } = 1;
    public string State { get; set; } = "draft";
    public List<string> Tags { get; set; } = new();

    public static string Serialize(Workflow w) => JsonSerializer.Serialize(w, JsonOpts);
    public static Workflow? Deserialize(string json) => JsonSerializer.Deserialize<Workflow>(json, JsonOpts);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };
}