using System;
using System.IO;

namespace FastTransfer.Services;

/// <summary>应用数据路径集中管理，保证所有模块读写同一目录。</summary>
public static class AppPaths
{
    private static readonly string BaseDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTransfer2");

    public static string Root => Ensure(BaseDir);
    public static string DbFile => Path.Combine(Root, "fasttransfer.db");
    public static string LogDir => Ensure(Path.Combine(Root, "logs"));
    public static string BackupDir => Ensure(Path.Combine(Root, "backups"));
    public static string TempDir => Ensure(Path.Combine(Root, "temp"));
    public static string PartSuffix => ".part";

    private static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}