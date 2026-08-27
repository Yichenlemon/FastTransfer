using System;

namespace FastTransfer.Models;

/// <summary>
/// 文件管理器左侧导航侧栏的一行（快速访问 / 收藏夹 / 最近使用 / 设备共用）。
/// 绑定 SideItemTemplate（图标 + 标题 + 副标题），点击后按 IsDevice 分流到设备或本机目录。
/// </summary>
public sealed class SideItem
{
    public string Icon { get; set; } = "\uE8A5";
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;

    /// <summary>是否设备节点：true 时 Path 为该设备的根目录、Device 携带真实设备对象。</summary>
    public bool IsDevice { get; set; }

    public Device? Device { get; set; }

    public override string ToString() => Title;
}