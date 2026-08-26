using System.Text.Json.Serialization;

namespace FastTransfer.Services;

/// <summary>工作流节点类型。</summary>
public enum WfNodeKind
{
    Start,      // 唯一起点
    Action,     // 动作（复制/移动/重命名/删除/归档/清理/清单…）
    Condition,  // 条件分支（出线 Label: True/False）
    Loop,       // 逐文件枚举遍历
    End         // 终点
}

/// <summary>动作节点异常处理策略。</summary>
public enum ErrorPolicy
{
    Stop,   // 抛中止整次运行
    Skip,   // 记录错误后继续
    Retry   // 重试 Retries 次后按 Skip 处理
}

/// <summary>
/// 工作流节点。动作类型存于 <see cref="Params"/>["action"]。
/// 布局用 Left/Top（编辑器坐标）。
/// </summary>
public sealed class WfNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public WfNodeKind Kind { get; set; } = WfNodeKind.Action;
    public string Title { get; set; } = "";
    public double Left { get; set; }
    public double Top { get; set; }
    public Dictionary<string, string> Params { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public ErrorPolicy ErrorPolicy { get; set; } = ErrorPolicy.Stop;
    public int Retries { get; set; }

    /// <summary>编辑器/报告用摘要（不入库）。</summary>
    [JsonIgnore] public string Brief { get; set; } = "";

    /// <summary>编辑器徽章文本（不入库）。</summary>
    [JsonIgnore] public string KindBadge { get; set; } = "";

    /// <summary>编辑器徽章高亮色（不入库）。</summary>
    [JsonIgnore] public string BadgeColor { get; set; } = "#0078D4";
}

/// <summary>有向边。Condition 出线用 Label 区分 True/False。</summary>
public sealed class WfEdge
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid From { get; set; }
    public Guid To { get; set; }
    public string Label { get; set; } = "";
}

/// <summary>一套 RPA 节点式 SOP。</summary>
public sealed class WfSop
{
    public string Name { get; set; } = "未命名流程";
    public List<WfNode> Nodes { get; set; } = new();
    public List<WfEdge> Edges { get; set; } = new();
}

/// <summary>单文件上下文，用于变量表达式 `{var}` 求值。</summary>
public sealed class WfFileContext
{
    /// <summary>原文件完整路径 → {path}</summary>
    public string Path { get; set; } = "";
    /// <summary>文件名 → {name}</summary>
    public string Name { get; set; } = "";
    /// <summary>无扩展名主干 → {stem}</summary>
    public string Stem { get; set; } = "";
    /// <summary>含开头的扩展名 → {ext}</summary>
    public string Ext { get; set; } = "";
    /// <summary>修改日期 yyyy-MM-dd → {date}</summary>
    public string Date { get; set; } = "";
    /// <summary>计数器 → {counter}</summary>
    public int Counter { get; set; }

    /// <summary>把字符串中的 `{变量}` 替换为当前上下文的值。</summary>
    public string Resolve(string template) => WfExpression.Resolve(template, this);
}

/// <summary>变量表达式求值器。</summary>
public static class WfExpression
{
    /// <summary>把模板串中的 `{path} {name} {stem} {ext} {date} {counter}` 替换为实际值。</summary>
    public static string Resolve(string template, WfFileContext? ctx)
    {
        if (string.IsNullOrEmpty(template)) return template;
        ctx ??= new WfFileContext();
        return template
            .Replace("{path}", ctx.Path)
            .Replace("{name}", ctx.Name)
            .Replace("{stem}", ctx.Stem)
            .Replace("{ext}", ctx.Ext)
            .Replace("{date}", ctx.Date)
            .Replace("{counter}", ctx.Counter.ToString());
    }
}

/// <summary>单个节点的执行报告。</summary>
public sealed class NodeReport
{
    public Guid Id { get; set; }
    public string NodeName { get; set; } = "";
    public WfNodeKind Kind { get; set; }
    public string Result { get; set; } = "";
    public string Error { get; set; } = "";
    public List<string> Affected { get; set; } = new();
    public int FilesAffected => Affected.Count;
}

/// <summary>一次运行的整体报告。</summary>
public sealed class RpaReport
{
    public string SopName { get; set; } = "";
    public string Input { get; set; } = "";
    public bool DryRun { get; set; }
    public string StartedAt { get; set; } = "";
    public string FinishedAt { get; set; } = "";
    public List<NodeReport> Nodes { get; set; } = new();
    public List<string> AffectedFiles { get; set; } = new();
    public List<RpaError> Errors { get; set; } = new();
    public string Error { get; set; } = "";
}

/// <summary>单条执行错误（记录 Skip/Retry 失败的明细）。</summary>
public sealed class RpaError
{
    public string NodeName { get; set; } = "";
    public string Action { get; set; } = "";
    public string File { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>逐步报告的步骤事件（用于试运行/单步边界）。</summary>
public sealed class WfStepEvent
{
    public string NodeName { get; set; } = "";
    public WfNodeKind Kind { get; set; }
    public string Action { get; set; } = "";
    public string File { get; set; } = "";
    /// <summary>是否命中某条条件分支（True/False）。</summary>
    public string? Branch { get; set; }
    public string Summary { get; set; } = "";
}