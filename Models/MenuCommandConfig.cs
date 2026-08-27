namespace FastTransfer.Models;

/// <summary>
/// 一条可配置的右键菜单项（设计文档：右键菜单配置化 → SQLite 持久化）。
/// Kind 区分 普通项 / 分隔线 / 子菜单；Enabled 控制显隐；Sort 决定顺序。
/// </summary>
public sealed class MenuCommandConfig
{
    public string Id { get; set; } = string.Empty;
    public string Group { get; set; } = "pane";
    public string Label { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
    /// <summary>命令标识：供 UI 层 dispatch（open/copy/cut/…）或空串表示纯分隔/分组。</summary>
    public string Command { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int Sort { get; set; }
    public string Kind { get; set; } = "item"; // item | separator | submenu
}