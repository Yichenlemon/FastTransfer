using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Providers;

namespace FastTransfer.Services;

/// <summary>
/// 设备管理与枚举（§3.6）：真实枚举 ADB 与 MTP 设备，统一成 <see cref="Device"/> 列表。
/// - ADB：真实运行 `adb devices -l`，对每台设备执行 `adb shell` 解析存储容量（readlink 解析 + 最大容量卷优先，
///   避免误判系统分区）。进程级超时看门狗，超时 kill 进程树并记日志。
/// - MTP：委托 <see cref="WpdService"/>（独立 STA + 超时）。
/// - 用 <see cref="DatabaseService.LoadDeviceOverrides"/> 回填 Alias/Transport/授权；Refresh 时重建缓存。
///   Serial 为唯一键，Id 跨刷新保持稳定，便于转移历史外键关联。
/// 不造假容量/路径：解析不到一律置为空并在 UI 明示"未知"。
/// </summary>
public sealed class DeviceService
{
    public static readonly DeviceService Current = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _idsBySerial = new();
    private readonly object _idsGate = new();
    private List<Device> _cache = new();

    private DeviceService() { }

    /// <summary>UI 各页订阅：列表被刷新后触发（后台线程，订阅者自行切 UI 线程）。</summary>
    public event Action? DevicesChanged;

    /// <summary>当前选中的设备（供传输页等消费；静态跨页传递）。</summary>
    public static Device? SelectedDevice { get; set; }

    /// <summary>当前缓存列表快照（线程安全）。</summary>
    public IReadOnlyList<Device> Devices
    {
        get { lock (_gate) return _cache.ToList(); }
    }

    /// <summary>ADB 是否可用（未安装/路径错误时为 false，配合 <see cref="AdbError"/> 给出明确提示）。</summary>
    public bool AdbAvailable { get; private set; } = true;
    public string AdbError { get; private set; } = string.Empty;

    private static string Adb => string.IsNullOrWhiteSpace(AppSettings.Current.AdbPath) ? "adb" : AppSettings.Current.AdbPath.Trim();

    #region 刷新

    /// <summary>重新真实枚举 ADB + MTP（按开关）并重建缓存、回填覆盖项。可取消。</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Run(async () =>
        {
            var all = new List<Device>();
            try
            {
                all.AddRange(await EnumerateAdbAsync(ct).ConfigureAwait(false));
                AdbAvailable = true;
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException) throw;
                AdbAvailable = false;
                AdbError = ex.Message;
                AppLog.Error("DeviceSvc", ex, "ADB 设备枚举失败");
            }

            if (AppSettings.Current.EnableMtp)
            {
                try
                {
                    foreach (var m in WpdService.Current.EnumerateDevices())
                        if (all.All(x => x.Serial != m.Serial)) all.Add(m);
                }
                catch (Exception ex)
                {
                    AppLog.Error("DeviceSvc", ex, "MTP 设备枚举失败（跳过）");
                }
            }

            // 回填 DB 覆盖项（Alias / 传输方式 / 授权）并保证 Id 稳定。
            var overrides = DatabaseService.Current.LoadDeviceOverrides();
            foreach (var d in all)
            {
                d.Id = StableId(d.Serial);
                if (overrides.TryGetValue(d.Serial, out var ov))
                {
                    if (!string.IsNullOrWhiteSpace(ov.Alias)) d.Alias = ov.Alias;
                    if (Enum.TryParse<DeviceTransport>(ov.Transport, out var t)) d.Transport = t;
                    d.IsAuthorized = ov.Authorized;
                }
            }

            lock (_gate) _cache = all;
            DevicesChanged?.Invoke();
        }, ct).ConfigureAwait(false);
    }

    private string StableId(string serial)
    {
        lock (_idsGate)
        {
            if (_idsBySerial.TryGetValue(serial, out var id)) return id;
            id = Guid.NewGuid().ToString();
            _idsBySerial[serial] = id;
            return id;
        }
    }

    #endregion

    #region ADB 枚举

    private async Task<IReadOnlyList<Device>> EnumerateAdbAsync(CancellationToken ct)
    {
        var (ok, exit, output) = await AdbExecAsync(new[] { "devices", "-l" }, ct).ConfigureAwait(false);
        if (!ok || exit != 0)
            throw new InvalidOperationException($"{Adb} 不可用或无响应" + (exit != 0 ? $"(exit={exit})" : "") +
                "。请到设置页检查 adb 路径并安装 Android 平台工具。");

        var result = new List<Device>();
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("List of", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("*", StringComparison.Ordinal)) continue;

            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;

            var serial = tokens[0];
            var state = tokens[1].ToLowerInvariant();

            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 2; i < tokens.Length; i++)
            {
                var idx = tokens[i].IndexOf(':');
                if (idx > 0) props[tokens[i][..idx]] = tokens[i][(idx + 1)..];
            }

            var connected = state is "device" or "unauthorized" or "sideload";
            var authorized = state == "device";
            var dev = new Device
            {
                Serial = serial,
                Transport = DeviceTransport.Adb,
                IsConnected = connected,
                IsAuthorized = authorized
            };

            if (connected && authorized)
            {
                dev.Name = await ResolveModelNameAsync(serial, props, ct).ConfigureAwait(false);
                var cap = await ResolveCapacityAsync(serial, ct).ConfigureAwait(false);
                dev.RootPath = cap.RootPath;
                dev.TotalBytes = cap.TotalBytes;
                dev.FreeBytes = cap.FreeBytes;
            }
            else
            {
                dev.Name = props.TryGetValue("model", out var m) ? m : props.TryGetValue("product", out var p) ? p : serial;
            }
            if (string.IsNullOrWhiteSpace(dev.Name)) dev.Name = serial;

            result.Add(dev);
        }

        if (result.Count == 0)
            AppLog.Info("DeviceSvc", "adb devices 未检测到任何设备。");

        // 持久化发现的真实 ADB 设备（便于下次启动回填，仅存真实项）。
        foreach (var d in result)
        {
            try { if (d.IsConnected) DatabaseService.Current.UpsertDevice(d); }
            catch (Exception ex) { AppLog.Error("DeviceSvc", ex, "保存设备记录失败"); }
        }

        return result;
    }

    private async Task<string> ResolveModelNameAsync(string serial, IReadOnlyDictionary<string, string> props, CancellationToken ct)
    {
        if (props.TryGetValue("model", out var m) && !string.IsNullOrWhiteSpace(m))
            return m.Replace('_', ' ');
        if (props.TryGetValue("product", out var p) && !string.IsNullOrWhiteSpace(p))
            return p.Replace('_', ' ');
        var (ok, exit, output) = await AdbExecAsync(new[] { "-s", serial, "shell", "getprop", "ro.product.model" }, ct).ConfigureAwait(false);
        var name = ok && exit == 0 ? output.Trim() : string.Empty;
        return string.IsNullOrWhiteSpace(name)
            ? (props.TryGetValue("model", out var mm) ? mm : serial)
            : name;
    }

    /// <summary>解析"最合理"的存储根卷。先 readlink 解析候选存储目录，再按最大容量卷优先取 df 结果，避免误判系统分区。</summary>
    private async Task<(string RootPath, long TotalBytes, long FreeBytes)> ResolveCapacityAsync(string serial, CancellationToken ct)
    {
        var script =
            "for p in /sdcard /storage/emulated/0 /storage/* /mnt/sdcard; do " +
            "if [ -e \"$p\" ]; then r=$(readlink -f \"$p\" 2>/dev/null); echo \"R|$p|$r\"; fi; done; " +
            "echo \"S|df\"; df -P -k 2>/dev/null; " +
            "echo \"S|mount\"; mount 2>/dev/null; echo \"S|end\"";

        var (ok, exit, output) = await AdbExecAsync(new[] { "-s", serial, "shell", script }, ct).ConfigureAwait(false);
        if (!ok || exit != 0) return (string.Empty, 0, 0);

        return ParseCapacity(output);
    }

    internal static (string RootPath, long TotalBytes, long FreeBytes) ParseCapacity(string output)
    {
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        var dfCandidates = new List<(string Mount, long TotalK, long AvailK)>();

        var lines = output.Split('\n');
        var section = "root";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("S|", StringComparison.Ordinal)) { section = line[2..]; continue; }

            if (section == "root" && line.StartsWith("R|", StringComparison.Ordinal))
            {
                var parts = line.Split('|');
                if (parts.Length >= 3)
                {
                    var resolved = parts[2].Trim();
                    if (resolved.StartsWith("/storage/", StringComparison.Ordinal)
                        || resolved.StartsWith("/mnt/", StringComparison.Ordinal)
                        || resolved == "/sdcard")
                        accepted.Add(resolved);
                }
            }
            else if (section == "df")
            {
                var t = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length < 6) continue;
                if (t[0] == "Filesystem") continue;
                if (!long.TryParse(t[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var totalK)) continue;
                long.TryParse(t[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var availK);
                var mount = t[5];
                if (mount.StartsWith("/storage/", StringComparison.Ordinal)
                    || mount.StartsWith("/mnt/", StringComparison.Ordinal)
                    || mount == "/sdcard")
                    dfCandidates.Add((mount, totalK, availK));
            }
        }

        if (dfCandidates.Count == 0) return (string.Empty, 0, 0);

        // 优先与 readlink 解析根一致，其次回退到全部候选；统一按"最大容量卷"选取。
        var preferred = dfCandidates.Where(c => accepted.Contains(c.Mount)).ToList();
        if (preferred.Count == 0) preferred = dfCandidates;
        var best = preferred.OrderByDescending(c => c.TotalK).First();
        return (best.Mount, best.TotalK * 1024L, best.AvailK * 1024L);
    }

    #endregion

    #region 进程看门狗

    private static void KillTree(Process p)
    {
        try { if (p != null && !p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    /// <summary>运行 adb（命令行参数数组，自动转义）。超时 kill 进程树并记日志；进程无法启动视为不可用。返回 (是否成功启动, exitCode, stdout)。</summary>
    private async Task<(bool Ok, int Exit, string Out)> AdbExecAsync(IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Adb,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
            {
                AppLog.Error("DeviceSvc", $"无法启动 adb 进程: {Adb}");
                return (false, -1, string.Empty);
            }

            var readOut = proc.StandardOutput.ReadToEndAsync();
            var readErr = proc.StandardError.ReadToEndAsync();
            var timeout = TimeSpan.FromSeconds(Math.Min(Math.Max(1, AppSettings.Current.AdbProcessTimeoutSec), 60));
            var exitTask = proc.WaitForExitAsync(ct);
            var done = await Task.WhenAny(exitTask, Task.Delay(timeout, CancellationToken.None)).ConfigureAwait(false);
            if (done != exitTask)
            {
                KillTree(proc);
                AppLog.Error("DeviceSvc", $"adb {string.Join(" ", args)} 超时({timeout.TotalSeconds:0}s)，已终止进程树。");
                return (true, -1, string.Empty);
            }

            var exit = proc.ExitCode;
            var so = await readOut.ConfigureAwait(false);
            await readErr.ConfigureAwait(false);
            return (true, exit, so);
        }
        catch (OperationCanceledException) { KillTree(proc); throw; }
        catch (Exception ex)
        {
            KillTree(proc);
            AppLog.Error("DeviceSvc", ex, $"adb 运行失败: {Adb}");
            return (false, -1, string.Empty);
        }
    }

    #endregion

    #region 真实传输（供"发送到此设备"）

    /// <summary>用 AdbProvider 真实 push 本地文件到设备根目录，返回到达设备的远程路径。仅 ADB 设备有效。</summary>
    public async Task<string> SendLocalFileToDeviceAsync(Device device, string localPath, CancellationToken ct)
    {
        if (device.Transport != DeviceTransport.Adb)
            throw new InvalidOperationException("仅 ADB 设备支持直接发送。MTP 设备请通过系统文件传输完成。");
        if (string.IsNullOrWhiteSpace(device.Serial))
            throw new InvalidOperationException("设备序列号缺失。");
        var root = string.IsNullOrWhiteSpace(device.RootPath) ? "/storage/emulated/0" : device.RootPath.TrimEnd('/');
        var target = root + "/" + Path.GetFileName(localPath);

        using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var provider = new AdbProvider(device.Serial);
        await provider.WriteFromStreamAsync(target, fs, fs.Length, null, ct).ConfigureAwait(false);
        return target;
    }

    #endregion
}