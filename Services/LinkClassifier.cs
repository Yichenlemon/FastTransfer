using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FastTransfer.Services;

/// <summary>链接种类：普通文件 / 符号链接 / 目录交接点(junction) / 硬链接。</summary>
public enum LinkKind : byte { None = 0, Symlink = 1, Junction = 2, HardLink = 3 }

/// <summary>
/// 软/硬链接与重解析点检测（设计文档：文件管理——链接显示）。
/// - junction 的 reparse tag = IO_REPARSE_TAG_MOUNT_POINT 0xA0000003；
/// - symlink 的 reparse tag = IO_REPARSE_TAG_SYMLINK 0xA0000005；
/// - 硬链接没有 reparse point，靠 BY_HANDLE_FILE_INFORMATION.nNumberOfLinks &gt; 1 判别；
/// - 用 GetFinalPathNameByHandle 解析真实目标（目标已删即为"孤儿链接"）。
/// 注意 .lnk 快捷方式只是普通文件，不在此列。
/// </summary>
public static class LinkClassifier
{
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA0000005;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const int FileAttributeTagInfo = 9;

    private const uint FileAccessGenericRead = 0x80000000;
    private const uint FileShareReadWriteDelete = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagDirectoryFile = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ATTRIBUTE_TAG_INFO
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(IntPtr hFile, int fileInformationClass, out FILE_ATTRIBUTE_TAG_INFO lpFileInformation, uint dwBufferSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// 识别链接种类。对不存在的 / 无权限路径返回 None（并 safe 处理孤儿链接读取失败）。
    /// 目标解析失败即判定为"孤儿链接"（悬空）。
    /// </summary>
    public static LinkKind GetKind(string path, out string? target)
    {
        target = null;
        try
        {
            bool isDir;
            try
            {
                var fa = File.GetAttributes(path);
                isDir = (fa & FileAttributes.Directory) != 0;
            }
            catch
            {
                return LinkKind.None;
            }

            // 挂载点 / 统一路径（.NET 无法区分 symlink 与 junction，需读 reparse tag）
            var h = CreateFile(path, FileAccessGenericRead, FileShareReadWriteDelete,
                IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (h != IntPtr.Zero && h != new IntPtr(-1))
            {
                try
                {
                    if (GetFileInformationByHandleEx(h, FileAttributeTagInfo, out var tagInfo, (uint)Marshal.SizeOf<FILE_ATTRIBUTE_TAG_INFO>()))
                    {
                        if (tagInfo.ReparseTag == IO_REPARSE_TAG_SYMLINK)
                        {
                            target = ResolveTarget(h);
                            return LinkKind.Symlink;
                        }
                        if (tagInfo.ReparseTag == IO_REPARSE_TAG_MOUNT_POINT)
                        {
                            target = ResolveTarget(h);
                            return LinkKind.Junction;
                        }
                    }

                    if (!isDir && GetFileInformationByHandle(h, out var info) && info.NumberOfLinks > 1)
                    {
                        target = ResolveTarget(h);
                        return LinkKind.HardLink;
                    }
                }
                finally
                {
                    CloseHandle(h);
                }
            }

            // 非链接：仅尝试给出目标（普通文件 = 自身路径），用于统一展示。
            target = null;
            return LinkKind.None;
        }
        catch
        {
            target = null;
            return LinkKind.None;
        }
    }

    /// <summary>解析句柄的最终真实路径；失败返回 null（目标缺失 → 孤儿链接）。</summary>
    private static string? ResolveTarget(IntPtr h)
    {
        try
        {
            uint len = GetFinalPathNameByHandleW(h, null!, 0, 0);
            if (len == 0) return null;
            var sb = new StringBuilder((int)len + 2);
            uint got = GetFinalPathNameByHandleW(h, sb, len + 2, 0);
            if (got == 0) return null;
            var s = sb.ToString();
            // 去掉 "\\?\"
            if (s.StartsWith("\\\\?\\", StringComparison.Ordinal))
                s = s.Length >= 6 && (s[4] == 'U' || s[4] == 'u') ? s.Substring(4) : s.Substring(4);
            return s;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>人性化显示：链接 → 目标（截断）。</summary>
    public static string Describe(LinkKind kind, string? target, string fallback)
        => kind switch
        {
            LinkKind.Symlink => target is { Length: > 0 } ? $"符号链接 → {target}" : "符号链接（悬空）",
            LinkKind.Junction => target is { Length: > 0 } ? $"目录交接点 → {target}" : "目录交接点（悬空）",
            LinkKind.HardLink => "硬链接",
            _ => fallback
        };
}