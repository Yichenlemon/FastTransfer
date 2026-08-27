using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FastTransfer.Services;

namespace FastTransfer.Models;

/// <summary>
/// 统一文件/目录数据契约（§3.1）。全局共用：文件管理器、传输引擎、搜索、分析、导出。
/// 所有可变字段带通知，供 UI 绑定。
/// </summary>
public sealed class FileEntry : INotifyPropertyChanged
{
    private long _sizeBytes;
    private bool _isDirectory;
    private bool _isHidden;
    private bool _isReadOnly;
    private int _childCount;
    private int _fileCount;
    private bool _isLoadingChildren;
    private string? _hash;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>绝对路径（本机为 Windows 路径，设备为 /xxx/xxx 逻辑路径）。</summary>
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>不含点号的扩展名，目录为空串。</summary>
    public string Ext
    {
        get
        {
            if (IsDirectory) return string.Empty;
            var i = Name.LastIndexOf('.');
            return i > 0 ? Name[(i + 1)..] : string.Empty;
        }
    }

    public long SizeBytes
    {
        get => _sizeBytes;
        set { if (_sizeBytes != value) { _sizeBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeHuman)); } }
    }

    public string SizeHuman
    {
        get
        {
            if (IsDirectory) return string.Empty;
            return HumanizeBytes(SizeBytes);
        }
    }

    public DateTime Modified { get; set; } = DateTime.MinValue;
    public DateTime Created { get; set; } = DateTime.MinValue;
    public DateTime Accessed { get; set; } = DateTime.MinValue;

    public bool IsDirectory
    {
        get => _isDirectory;
        set { if (_isDirectory != value) { _isDirectory = value; OnPropertyChanged(); OnPropertyChanged(nameof(Ext)); } }
    }

    public bool IsHidden
    {
        get => _isHidden;
        set { if (_isHidden != value) { _isHidden = value; OnPropertyChanged(); } }
    }

    public bool IsReadOnly
    {
        get => _isReadOnly;
        set { if (_isReadOnly != value) { _isReadOnly = value; OnPropertyChanged(); } }
    }

    /// <summary>目录的直接子项数（惰性填充）。</summary>
    public int ChildCount
    {
        get => _childCount;
        set { if (_childCount != value) { _childCount = value; OnPropertyChanged(); } }
    }

    /// <summary>目录递归文件数（分析/导出用）。</summary>
    public int FileCount
    {
        get => _fileCount;
        set { if (_fileCount != value) { _fileCount = value; OnPropertyChanged(); } }
    }

    public bool IsLoadingChildren
    {
        get => _isLoadingChildren;
        set { if (_isLoadingChildren != value) { _isLoadingChildren = value; OnPropertyChanged(); } }
    }

    /// <summary>可选哈希（搜索索引/校验用）。</summary>
    public string? Hash
    {
        get => _hash;
        set { if (_hash != value) { _hash = value; OnPropertyChanged(); } }
    }

    /// <summary>是否为符号链接（本机）。</summary>
    public bool IsLink { get; set; }

    /// <summary>链接种类（本机，由 LinkClassifier 识别；非链接为 None）。</summary>
    public LinkKind Kind { get; set; } = LinkKind.None;

    /// <summary>链接目标（符号链接/交接点解析到的真实路径；孤儿链接为 null）。</summary>
    public string? LinkTarget { get; set; }

    public static string HumanizeBytes(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        int i = 0;
        var v = bytes;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes:0} B" : $"{v:0.##} {units[i]}";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}