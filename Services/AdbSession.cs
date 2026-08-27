using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>ADB 设备（安卓）目录浏览的一条记录。</summary>
public sealed class AdbEntry
{
    public required string Path { get; init; }        // 设备上绝对路径
    public required string Name { get; init; }
    public required bool IsFolder { get; init; }
    public long Size { get; init; }
}

/// <summary>
/// ADB 会话：定位 adb.exe、列出设备、浏览安卓文件系统、push/pull 传输。
/// 每个命令都是独立 adb 进程（串行执行），天然线程安全。
/// 相比 MTP（WPD COM），ADB 协议稳定、不走 Windows 便携设备栈，可完全绕开
/// 0xc0000005 等原生层崩溃，是小米/红米/Oppo 等设备的最佳传输通道。
/// </summary>
public sealed class AdbSession : IDisposable
{
    private static readonly Regex ProgressRx = new(@"\[\s*([0-9]{1,3})%\]", RegexOptions.Compiled);

    public string Serial { get; }

    public AdbSession(string serial) => Serial = serial;

    // ======================================================================
    // adb 定位
    // ======================================================================
    /// <summary>按优先级查找 adb.exe：用户配置 → PATH → ANDROID_HOME → 常见 SDK 目录。找不到返回 null。</summary>
    public static string? LocateAdb(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return Path.GetFullPath(configured);

        var candidates = new List<string>();

        // 环境变量
        foreach (var env in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var home = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(home))
            {
                candidates.Add(Path.Combine(home, "platform-tools", "adb.exe"));
                candidates.Add(Path.Combine(home, "adb.exe"));
            }
        }

        // 常见固定路径
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        candidates.Add(Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe"));
        candidates.Add(Path.Combine(local, "Android", "android-sdk", "platform-tools", "adb.exe"));
        if (!string.IsNullOrEmpty(pf)) candidates.Add(Path.Combine(pf, "Android", "android-sdk", "platform-tools", "adb.exe"));
        if (!string.IsNullOrEmpty(pf86)) candidates.Add(Path.Combine(pf86, "Android", "android-sdk", "platform-tools", "adb.exe"));
        foreach (var d in new[] { "C:\\Android", "D:\\Android", "E:\\Android" })
            candidates.Add(Path.Combine(d, "platform-tools", "adb.exe"));

        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return Path.GetFullPath(c); } catch { }
        }

        // PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim('"'), "adb.exe");
                if (File.Exists(full)) return Path.GetFullPath(full);
            }
            catch { }
        }

        return null;
    }

    private string GetExe()
    {
        var exe = LocateAdb(AppSettings.Current.AdbPath);
        if (exe == null)
        {
            throw new IOException(
                "找不到 adb.exe。请在“设置 → 设备”中填写 adb.exe 路径，" +
                "或安装 Android SDK Platform-Tools；（也可通过“设置”自动检测）。");
        }
        return exe;
    }

    // ======================================================================
    // 设备枚举
    // ======================================================================
    /// <summary>返回处于 device / unauthorized 状态的连接串号列表。</summary>
    public static IReadOnlyList<string> ListDevices(string adbExePath)
    {
        var result = new List<string>();
        try
        {
            var psi = new ProcessStartInfo(adbExePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("devices");
            psi.ArgumentList.Add("-l");
            using var p = Process.Start(psi);
            if (p == null) return result;
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);

            bool header = false;
            foreach (var raw in outp.Split('\n'))
            {
                var line = raw.Trim().TrimEnd('\r');
                if (line.Length == 0) continue;
                if (line.StartsWith("List of devices", StringComparison.Ordinal)) { header = true; continue; }
                if (!header) continue;
                var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                if (!parts[1].StartsWith("device", StringComparison.Ordinal)) continue; // device / unauthorized
                result.Add(parts[0]);
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// 该串号可供访问的存储根。安卓各版本路径碎片化严重（/sdcard、/storage/emulated/0、
    /// /storage/self/primary、/storage/sdcard0 …），不做假设：多点探测 + 按 df 容量排名，
    /// 主存储取容量最大的卷，并把符号链接解析成真实路径，避免 ls/push/pull 踩链接坑。
    /// </summary>
    public static IReadOnlyList<string> GetStorageRoots(string adbExePath, string serial)
    {
        var candidates = new Dictionary<string, long>(StringComparer.Ordinal); // path -> 总容量(字节)，-1=探测失败

        void Probe(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            if (!p.StartsWith('/')) return;
            var key = p.TrimEnd('/'); // 规整掉尾斜杠 /sdcard/ → /sdcard
            if (key.Length == 0 || candidates.ContainsKey(key)) return;
            candidates[key] = -1;
            var st = GetStorageStats(adbExePath, serial, key);
            if (st.Error.Length == 0) candidates[key] = st.Total;
        }

        // 全版本通用候选：新旧命名全试一遍（df 不存在的自动落尾）
        Probe("/sdcard");
        Probe("/storage/self/primary");
        Probe("/storage/emulated/0");
        Probe("/storage/sdcard0");
        Probe("/storage/sdcard1");
        Probe("/storage/ext_sd");
        Probe("/storage/usb0");
        Probe("/mnt/sdcard");
        Probe("/mnt/sdcard0");
        Probe("/mnt/external_sd");

        // 补充扫描 /storage 下挂载的其它卷（外置 SD / U 盘显示在此处）
        try
        {
            var shell = RunShellSync(adbExePath, serial, "ls -d /storage/* 2>/dev/null");
            foreach (var raw in shell.Out.Split('\n'))
            {
                var p = raw.Trim().TrimEnd('\r');
                if (p.Length == 0 || p.StartsWith("ls:", StringComparison.Ordinal)) continue;
                Probe(p);
            }
        }
        catch { }

        // 主存储 = 容量最大（真实磁盘优先），失败项(-1)沉底
        string? main = candidates
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(kv => kv.Value > 0).Key;

        // 解析符号链接为真实路径（/sdcard、/storage/sdcard0 → /storage/emulated/0），
        // 保证浏览与 push/pull 全部落在真实挂载点上。
        if (main != null)
        {
            try
            {
                var rl = RunShellSync(adbExePath, serial, $"readlink -f {Quot(main)} 2>/dev/null");
                var resolved = rl.Out.Trim().TrimEnd('\r');
                if (resolved.StartsWith('/') && resolved != "//" && !rl.Out.Contains("No such file", StringComparison.OrdinalIgnoreCase))
                    main = resolved;
            }
            catch { }
        }

        var ordered = new List<string>();
        if (main != null) ordered.Add(main);
        foreach (var c in candidates.Keys)
        {
            if (c == main) continue;
            if (c is "/storage/emulated" or "/storage/self" or "/storage/emulated/obb" or "/storage/persist") continue;
            ordered.Add(c);
        }
        return ordered;
    }

    /// <summary>读取设备型号（getprop ro.product.model）。</summary>
    public static string GetModel(string adbExePath, string serial)
    {
        try
        {
            var r = RunShellSync(adbExePath, serial, "getprop ro.product.model");
            return r.Out.Trim().TrimEnd('\r');
        }
        catch { return ""; }
    }

    public static (long Total, long Free, string Error) GetStorageStats(string adbExePath, string serial, string root)
    {
        try
        {
            var r = RunShellSync(adbExePath, serial, $"df -k '{Quot(root)}'");
            foreach (var raw in r.Out.Split('\n'))
            {
                var line = raw.Trim().TrimEnd('\r');
                var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                // Filesystem 1K-blocks Used Available Use% Mounted on
                if (f.Length < 6 || line.StartsWith("Filesystem", StringComparison.Ordinal)) continue;
                if (long.TryParse(f[1], out var blocks) && long.TryParse(f[3], out var avail))
                    return (blocks * 1024, avail * 1024, "");
            }
            return (0, 0, "df 输出无法解析");
        }
        catch (Exception ex) { return (0, 0, ex.Message); }
    }

    // ======================================================================
    // 基础命令执行
    // ======================================================================
    internal static (int Code, string Out) RunShellSync(string adbExe, string serial, string command)
    {
        var psi = new ProcessStartInfo(adbExe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("shell");
        psi.ArgumentList.Add(command);
        using var p = Process.Start(psi) ?? throw new IOException("无法启动 adb 进程");
        string outp = p.StandardOutput.ReadToEnd();
        string err = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(15000)) { try { p.Kill(true); } catch { } }
        if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(outp))
            return (p.ExitCode, err.Trim());
        return (p.ExitCode, outp);
    }

    private (int Code, string Out) Shell(string command)
        => RunShellSync(GetExe(), Serial, command);

    /// <summary>shell 参数单引号转义（Android mksh/toybox）。</summary>
    private static string Quot(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private static string Join(string a, string b)
    {
        if (string.IsNullOrEmpty(a)) return b;
        if (string.IsNullOrEmpty(b)) return a;
        return a.TrimEnd('/') + "/" + b.TrimStart('/');
    }

    // ======================================================================
    // 连接检查 / 目录浏览
    // ======================================================================
    /// <summary>校验与设备通信正常（会抛出带原因的异常）。</summary>
    public void Open()
    {
        var r = Shell("echo FT_OK");
        if (r.Code != 0 || !r.Out.Contains("FT_OK", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"ADB 无法与设备 {Serial} 通信，请检查：设备已开启 USB 调试、已授权本机 RSA 密钥。{(string.IsNullOrWhiteSpace(r.Out) ? "" : "\n" + r.Out)}");
    }

    /// <summary>列出目录内容；path 为空表示根。自动补尾斜杠，解引用符号链接目录（如 /sdcard → /storage/self/primary）。</summary>
    public IReadOnlyList<AdbEntry> ListDirectory(string path)
    {
        var result = new List<AdbEntry>();
        string lsPath = string.IsNullOrEmpty(path) || path == "/" ? "/" : path.TrimEnd('/') + "/";
        var r = Shell($"ls -l {Quot(lsPath)}");
        if (r.Code != 0) return result;

        foreach (var raw in r.Out.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("total ", StringComparison.Ordinal)) continue;
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 7) continue;
            char type = f[0][0];
            if (type == 'l') continue;      // 符号链接跳过，避免环
            bool isFolder = type == 'd';
            long size = 0;
            long.TryParse(f[4], out size);
            // 日期格式：YYYY-MM-DD HH:MM（8 段）或 MMM D YYYY（9+ 段，名称从 f[8] 开始）
            bool monthName = f.Length >= 6 && f[5] is "Jan" or "Feb" or "Mar" or "Apr" or "May" or "Jun"
                             or "Jul" or "Aug" or "Sep" or "Oct" or "Nov" or "Dec";
            int nameIdx = monthName ? 8 : 7;
            if (f.Length <= nameIdx) continue;
            string name = string.Join(" ", f.Skip(nameIdx));
            if (name == "." || name == "..") continue;
            var abs = Join(string.IsNullOrEmpty(path) ? "/" : path, name);
            result.Add(new AdbEntry { Path = abs, Name = name, IsFolder = isFolder, Size = size });
        }
        return result;
    }

    /// <summary>判断路径是否存在。</summary>
    public bool Exists(string path)
    {
        var r = Shell($"if [ -e {Quot(path)} ]; then echo FT_YES; else echo FT_NO; fi");
        return r.Out.Contains("FT_YES", StringComparison.Ordinal);
    }

    /// <summary>判断路径是否为目录；不存在返回 false。</summary>
    public bool IsDirectory(string path)
    {
        var r = Shell($"if [ -d {Quot(path)} ]; then echo FT_DIR; else echo FT_NO; fi");
        return r.Out.Contains("FT_DIR", StringComparison.Ordinal);
    }

    /// <summary>读取文件大小（字节）；失败/不存在返回 -1。</summary>
    public long GetFileSize(string path)
    {
        var r = Shell($"stat -c %s {Quot(path)} 2>/dev/null || wc -c < {Quot(path)}");
        var line = r.Out.Trim().TrimEnd('\r');
        var last = line.Split('\n').LastOrDefault()?.Trim();
        return long.TryParse(last, out var sz) ? sz : -1;
    }

    // ======================================================================
    // 目录与文件操作
    // ======================================================================
    /// <summary>递归创建目录（幂等）。</summary>
    public void EnsureDir(string path)
    {
        var r = Shell($"mkdir -p {Quot(path)}");
        if (r.Code != 0 && !Exists(path))
            throw new IOException($"创建设备目录失败：{path}（{r.Out.Trim()}）");
    }

    /// <summary>删除设备上的路径（文件或目录，递归）。</summary>
    public bool DeleteItem(string path)
    {
        var r = Shell($"rm -rf {Quot(path)}");
        return r.Code == 0 || !Exists(path);
    }

    /// <summary>重命名（mv）。</summary>
    public bool RenameItem(string oldPath, string newPath)
    {
        var r = Shell($"mv {Quot(oldPath)} {Quot(newPath)}");
        return r.Code == 0;
    }

    /// <summary>设备内移动：把 src 移入 dstParent（目录需已存在）。</summary>
    public void MoveItem(string src, string dstParent)
    {
        var r = Shell($"mv {Quot(src)} {Quot(dstParent.TrimEnd('/') + "/")}");
        if (r.Code != 0) throw new IOException($"设备内移动失败：{src}（{r.Out.Trim()}）");
    }

    /// <summary>设备内复制：把 src 复制为 dst 完整路径（含目标名）。</summary>
    public void CopyItem(string src, string dstFull)
    {
        var r = Shell($"cp -r {Quot(src)} {Quot(dstFull)}");
        if (r.Code != 0) throw new IOException($"设备内复制失败：{src}（{r.Out.Trim()}）");
    }

    // ======================================================================
    // push / pull（带百分比进度）
    // ======================================================================
    /// <summary>本地 → 设备。进度回调按已传输的原始字节增量上报。</summary>
    public void Push(string localFile, string remoteFile, long fileSize, Action<long>? onProgress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(GetExe())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(Serial);
        psi.ArgumentList.Add("push");
        psi.ArgumentList.Add(localFile);
        psi.ArgumentList.Add(remoteFile);

        using var p = Process.Start(psi) ?? throw new IOException("无法启动 adb push");
        var err = new StringBuilder();
        long lastPct = 0;
        var tOut = Task.Run(() => p.StandardOutput.ReadToEnd(), ct);
        var tErr = Task.Run(async () =>
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string? line = await p.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                var m = ProgressRx.Match(line);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
                {
                    if (pct > lastPct)
                    {
                        long added = (long)((pct - lastPct) / 100.0 * fileSize);
                        onProgress?.Invoke(added);
                        lastPct = pct;
                    }
                }
                else err.AppendLine(line);
            }
        }, ct);

        WaitExitCancel(p, ct);
        try { Task.WaitAll(new Task[] { tOut, tErr }, 2000); }
        catch { }

        if (p.ExitCode != 0)
            throw new IOException($"adb push 失败：{Path.GetFileName(localFile)}（{err.ToString().Trim().Truncate(200)}）");
    }

    /// <summary>设备 → 本地。</summary>
    public void Pull(string remoteFile, string localFile, long fileSize, Action<long>? onProgress, CancellationToken ct)
    {
        string localDir = Path.GetDirectoryName(localFile) ?? "";
        if (!string.IsNullOrEmpty(localDir)) Directory.CreateDirectory(localDir);

        var psi = new ProcessStartInfo(GetExe())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(Serial);
        psi.ArgumentList.Add("pull");
        psi.ArgumentList.Add(remoteFile);
        psi.ArgumentList.Add(localFile);

        using var p = Process.Start(psi) ?? throw new IOException("无法启动 adb pull");
        var err = new StringBuilder();
        long lastPct = 0;
        var tOut = Task.Run(() => p.StandardOutput.ReadToEnd(), ct);
        var tErr = Task.Run(async () =>
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string? line = await p.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                var m = ProgressRx.Match(line);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
                {
                    if (pct > lastPct)
                    {
                        long added = (long)((pct - lastPct) / 100.0 * fileSize);
                        onProgress?.Invoke(added);
                        lastPct = pct;
                    }
                }
                else err.AppendLine(line);
            }
        }, ct);

        WaitExitCancel(p, ct);
        try { Task.WaitAll(new Task[] { tOut, tErr }, 2000); }
        catch { }

        if (p.ExitCode != 0)
            throw new IOException($"adb pull 失败：{Path.GetFileName(remoteFile)}（{err.ToString().Trim().Truncate(200)}）");
    }

    private void WaitExitCancel(Process p, CancellationToken ct)
    {
        while (!p.WaitForExit(150))
        {
            if (ct.IsCancellationRequested)
            {
                try { p.Kill(true); } catch { }
                throw new OperationCanceledException(ct);
            }
        }
    }

    /// <summary>读取 ADB 设备详情（型号/厂商/系统版本/序列号等，尽力而为）。</summary>
    public DeviceDetails GetDeviceDetails()
    {
        var d = new DeviceDetails { Protocol = "ADB (Android Debug Bridge)" };
        void ReadProp(string key, Action<string> set)
        {
            try
            {
                var r = Shell($"getprop {key}");
                var v = r.Out.Trim().TrimEnd('\r');
                if (v.Length > 0) set(v);
            }
            catch { }
        }
        ReadProp("ro.product.device", v => d.FriendlyName = v);
        ReadProp("ro.product.manufacturer", v => d.Manufacturer = v);
        ReadProp("ro.product.model", v => d.Model = v);
        ReadProp("ro.serialno", v => d.SerialNumber = v);
        ReadProp("ro.build.version.release", v => d.FirmwareVersion = "Android " + v);
        if (d.Model.Length > 0 && d.Manufacturer.Length > 0)
            d.Description = $"{d.Manufacturer} {d.Model}";
        return d;
    }

    public void Dispose() { /* adb 命令为独立进程，无需清理 */ }
}

internal static class StringExt
{
    /// <summary>用省略号截断字符串（用于错误信息）。</summary>
    public static string Truncate(this string s, int max)
        => s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";
}