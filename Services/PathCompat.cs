using System.Text;

namespace FastTransfer.Services;

/// <summary>
/// 跨文件系统/跨编码兼容工具：把不合法 / 有歧义的文件名清理成安全名。
/// 覆盖 FAT32 / exFAT / NTFS / MTP(WPD) 的常见约束：
///   1) 非法字符（&lt; &gt; : " / \ | ? *）；
///   2) 控制字符（0x00–0x1F）；
///   3) 保留设备名（CON, PRN, AUX, NUL, COM1-9, LPT1-9）；
///   4) 尾部空格 / 尾部点（Windows 自动剥离，导致混淆）；
///   5) 文件名长度上限（FAT32 255 字节 / NTFS 255 UTF-16 单元）；
///   6) Unicode 规范化（兼容性分解，避免 NFC/NFD 编码差异导致“同名不同文件”）。
/// </summary>
public static class PathCompat
{
    private static readonly char[] InvalidChars =
        { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    // Windows 保留设备名（含扩展名），按 FAT 约定
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CLOCK$"
    };

    public const int MaxNameLength = 255;

    /// <summary>非法字符集合（供外部清理工具复用）。</summary>
    public static IReadOnlyList<char> InvalidFileNameChars => InvalidChars;

    /// <summary>清理单个文件名（不含目录）。返回安全、非空的名称。</summary>
    public static string Sanitize(string name, string fallback = "未命名")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            // 控制字符和非法字符 → 下划线
            if (ch < 0x20 || ch == 0x7F || Array.IndexOf(InvalidChars, ch) >= 0)
            {
                sb.Append('_');
                continue;
            }
            sb.Append(ch);
        }

        // Unicode 规范化 → 兼容性分解（NFKC），合并全半角等编码差异
        string normalized = sb.ToString().Normalize(NormalizationForm.FormKC);

        // 修剪尾部空格与点
        normalized = normalized.TrimEnd('.', ' ');
        if (normalized.Length == 0) normalized = fallback;

        // 保留设备名 → 加后缀
        string namePart = normalized;
        int dot = normalized.IndexOf('.');
        if (dot > 0) namePart = normalized[..dot];
        if (ReservedNames.Contains(namePart))
            normalized = "_" + normalized;

        // 长度上限（按 UTF-16 单元，兼容 NTFS/FAT32）
        if (normalized.Length > MaxNameLength)
        {
            int dotIdx = normalized.LastIndexOf('.');
            string stem = dotIdx > 1 ? normalized[..dotIdx] : normalized;
            string ext = dotIdx > 1 ? normalized[dotIdx..] : "";
            normalized = stem[..Math.Max(1, MaxNameLength - ext.Length)] + ext;
        }

        return normalized.Length == 0 ? fallback : normalized;
    }

    /// <summary>清理一整段相对路径（每段单独 Sanitize，保证嵌套目录也安全）。</summary>
    public static string SanitizePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return "";
        var segs = relativePath.Replace('\\', '/').Split('/');
        var parts = new string[segs.Length];
        for (int i = 0; i < segs.Length; i++)
            parts[i] = Sanitize(segs[i]);
        return string.Join("/", parts);
    }
}