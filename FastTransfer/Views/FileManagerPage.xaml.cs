using System.Diagnostics;
using System.IO;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FastTransfer.Views;

/// <summary>
/// 双栏文件管理器：本机 ↔ 设备 浏览、双向复制/移动、删除、多设备并发传输。
/// 实时速度 + 峰值展示 + 完成弹窗报告。
/// </summary>
public sealed partial class FileManagerPage : Page
{
    private readonly DeviceService _deviceService = new();
    private readonly TransferStats _stats = new();
    private readonly CopyEngine _engine;
    private CancellationTokenSource? _cts;
    private DispatcherQueueTimer? _timer;

    // ---- 本机浏览状态 ----
    private string _localDir = "";   // "" = 在盘符根

    // ---- 设备浏览状态 ----
    private DeviceInfo? _device;
    private string _deviceDir = "";                       // 可移动磁盘当前目录
    private readonly Stack<MtpLoc> _mtpStack = new();     // MTP 导航栈
    private string _mtpRelPath = "";                      // 相对根路径，如 "DCIM/Camera"
    private string _adbPath = "";                         // ADB 设备当前目录（绝对路径）

    // ---- 复制/剪切 剪贴板（本机↔本机/设备相关混合）----
    private ClipCell? _clip;

    public FileManagerPage()
    {
        InitializeComponent();
        _engine = new CopyEngine(AppSettings.Current, _stats);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += OnTimerTick;
        _timer.Start();

        LoadLocalDrives();
        _ = RefreshDevicesAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        _timer = null;
        _cts?.Cancel();
    }

    private void ShowNotice(InfoBarSeverity sev, string title, string msg)
    {
        NoticeBar.Severity = sev;
        NoticeBar.Title = title;
        NoticeBar.Message = msg;
        NoticeBar.IsOpen = true;
    }

    private void ShowNotice(InfoBarSeverity sev, string title)
    {
        NoticeBar.Severity = sev;
        NoticeBar.Title = title;
        NoticeBar.Message = "";
        NoticeBar.IsOpen = true;
    }

    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        var s = _stats;
        if (!s.IsRunning) return;
        double speed = s.IsRunning ? s.ComputeSpeed() : 0;
        OverallProgress.Value = s.Progress * 100;
        SpeedText.Text = DeviceInfo.FormatBytes((long)speed) + "/s";
        PeakSpeedText.Text = "峰值 " + DeviceInfo.FormatBytes((long)s.PeakSpeed) + "/s";
        StatusText.Text = s.CurrentFileName is { } f
            ? "正在传输：" + f
            : $"已 {s.DoneItems} / {s.TotalItems} 项";
    }

    // ======================================================================
    // 本机浏览
    // ======================================================================
    private void LoadLocalDrives()
    {
        _localDir = "";
        LocalPathText.Text = "此电脑";
        var items = DriveInfo.GetDrives()
            .Where(d => d.IsReady)
            .Select(d => new FsItem
            {
                Name = string.IsNullOrWhiteSpace(d.VolumeLabel)
                    ? d.Name.TrimEnd('\\')
                    : $"{d.Name.TrimEnd('\\')} ({d.VolumeLabel})",
                IsFolder = true,
                IsDrive = true,
                LocalPath = d.RootDirectory.FullName
            })
            .OrderBy(x => x.Name)
            .ToList();
        LocalList.ItemsSource = items;
    }

    private void LoadLocalDir(string dir)
    {
        _localDir = dir;
        LocalPathText.Text = dir;
        var items = new List<FsItem>();
        try
        {
            var di = new DirectoryInfo(dir);
            foreach (var d in di.EnumerateDirectories().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                items.Add(new FsItem { Name = d.Name, IsFolder = true, LocalPath = d.FullName });
            foreach (var f in di.EnumerateFiles().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                items.Add(new FsItem { Name = f.Name, Size = f.Length, LocalPath = f.FullName });
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开目录", ex.Message);
        }
        LocalList.ItemsSource = items;
    }

    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            if (LocalList.SelectedItem is FsItem it && it.IsFolder) EnterLocalFolder(it);
            e.Handled = true;
        }
    }

    private void OnItemDoubleTap(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (LocalList.SelectedItem is FsItem it && it.IsFolder) EnterLocalFolder(it);
    }

    private void EnterLocalFolder(FsItem it)
    {
        if (!string.IsNullOrEmpty(it.LocalPath)) LoadLocalDir(it.LocalPath);
    }

    private void OnLocalUp(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_localDir)) return;
        var parent = Directory.GetParent(_localDir);
        if (parent == null) LoadLocalDrives();
        else LoadLocalDir(parent.FullName);
    }

    private void OnLocalRefresh(object sender, RoutedEventArgs e) => RefreshLocal();

    private void RefreshLocal()
    {
        if (string.IsNullOrEmpty(_localDir)) LoadLocalDrives();
        else LoadLocalDir(_localDir);
    }

    // ======================================================================
    // 设备浏览
    // ======================================================================
    private async Task RefreshDevicesAsync()
    {
        var selectedId = _device?.Id;
        DeviceCombo.ItemsSource = null;
        try
        {
            var devices = await Task.Run(() => _deviceService.GetDevices());
            DeviceCombo.ItemsSource = devices;
            if (devices.Count > 0)
            {
                int idx = selectedId != null
                    ? Array.FindIndex(devices.ToArray(), d => d.Id == selectedId)
                    : -1;
                DeviceCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "设备枚举失败", ex.Message);
        }
    }

    private void OnDeviceRefresh(object sender, RoutedEventArgs e) => _ = ReloadDeviceListAsync();

    private async void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        _device = DeviceCombo.SelectedItem as DeviceInfo;
        _mtpStack.Clear();
        _mtpRelPath = "";
        _deviceDir = "";
        _adbPath = "";
        await ReloadDeviceListAsync();
    }

    private void OnDeviceUp(object sender, RoutedEventArgs e)
    {
        if (_device?.Kind == DeviceKind.RemovableDrive)
        {
            if (string.IsNullOrEmpty(_deviceDir)) return;
            var parent = Directory.GetParent(_deviceDir);
            _deviceDir = parent?.FullName ?? _device!.RootPath ?? "";
            if (_deviceDir.Length == 0) _deviceDir = _device!.RootPath ?? "";
            _ = ReloadDeviceListAsync();
        }
        else if (_device?.Kind == DeviceKind.AndroidAdb)
        {
            string up = AdbParent(_adbPath);
            if (string.IsNullOrEmpty(up) || up == _adbPath) return;
            _adbPath = up;
            _ = ReloadDeviceListAsync();
        }
        else
        {
            if (_mtpStack.Count > 0)
            {
                _mtpStack.Pop();
                RebuildMtpRelPath();
                _ = ReloadDeviceListAsync();
            }
        }
    }

    private void OnDeviceRoot(object sender, RoutedEventArgs e)
    {
        if (_device?.Kind == DeviceKind.RemovableDrive)
        {
            _deviceDir = _device.RootPath ?? "";
        }
        else if (_device?.Kind == DeviceKind.AndroidAdb)
        {
            _adbPath = _device.RootPath ?? "/sdcard";
        }
        else
        {
            _mtpStack.Clear();
            _mtpRelPath = "";
        }
        _ = ReloadDeviceListAsync();
    }

    private void OnDeviceListDoubleTap(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is FsItem it && it.IsFolder) EnterDeviceFolder(it);
    }

    private void OnDeviceListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            if (DeviceList.SelectedItem is FsItem it && it.IsFolder) EnterDeviceFolder(it);
            e.Handled = true;
        }
    }

    private void EnterDeviceFolder(FsItem it)
    {
        if (_device?.Kind == DeviceKind.RemovableDrive && !string.IsNullOrEmpty(it.LocalPath))
        {
            _deviceDir = it.LocalPath;
            _ = ReloadDeviceListAsync();
        }
        else if (_device?.Kind == DeviceKind.AndroidAdb && !string.IsNullOrEmpty(it.AdbPath))
        {
            _adbPath = it.AdbPath;
            _ = ReloadDeviceListAsync();
        }
        else if (it.ObjectId != null)
        {
            _mtpStack.Push(new MtpLoc(it.ObjectId, it.Name));
            RebuildMtpRelPath();
            _ = ReloadDeviceListAsync();
        }
    }

    private void RebuildMtpRelPath() => _mtpRelPath = string.Join("/", _mtpStack.Select(x => x.Name));

    private async Task ReloadDeviceListAsync()
    {
        var dev = _device;
        if (dev == null) { DeviceList.ItemsSource = new List<FsItem>(); DevicePathText.Text = ""; return; }

        if (dev.Kind == DeviceKind.RemovableDrive)
        {
            var dir = string.IsNullOrEmpty(_deviceDir) ? (dev.RootPath ?? "") : _deviceDir;
            var path = dir;
            var items = await Task.Run(() =>
            {
                var list = new List<FsItem>();
                try
                {
                    var di = new DirectoryInfo(dir);
                    foreach (var d in di.EnumerateDirectories().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                        list.Add(new FsItem { Name = d.Name, IsFolder = true, LocalPath = d.FullName });
                    foreach (var f in di.EnumerateFiles().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                        list.Add(new FsItem { Name = f.Name, Size = f.Length, LocalPath = f.FullName });
                }
                catch { }
                return list;
            });
            DevicePathText.Text = path;
            DeviceList.ItemsSource = items;
            return;
        }

        if (dev.Kind == DeviceKind.AndroidAdb)
        {
            var dir = string.IsNullOrEmpty(_adbPath) ? (dev.RootPath ?? "/sdcard") : _adbPath;
            var adbBrowse = await Task.Run(() =>
            {
                try
                {
                    using var s = new AdbSession(dev.Id);
                    s.Open();
                    var list = s.ListDirectory(dir)
                        .Select(x => new FsItem
                        {
                            Name = x.Name,
                            IsFolder = x.IsFolder,
                            Size = x.Size,
                            AdbPath = x.Path
                        }).ToList();
                    return (Items: list, Error: (string?)null);
                }
                catch (Exception ex) { return (Items: new List<FsItem>(), Error: (string?)ex.Message); }
            });
            DevicePathText.Text = dir;
            DeviceList.ItemsSource = adbBrowse.Items;
            if (adbBrowse.Error != null) ShowNotice(InfoBarSeverity.Error, "无法打开设备", adbBrowse.Error);
            return;
        }

        // MTP：后台线程打开独立会话枚举
        var stack = _mtpStack.Select(x => x.ObjectId).ToList();
        var objId0 = stack.Count == 0 ? "" : stack[^1];
        var relPath = _mtpRelPath;
        var result = await Task.Run(() =>
        {
            try
            {
                using var s = new MtpSession(dev.Id);
                s.Open();
                string cur = string.IsNullOrEmpty(objId0) ? s.RootObjectId : objId0;
                var list = s.ListDirectory(cur)
                    .Select(x => new FsItem
                    {
                        Name = x.Name,
                        IsFolder = x.IsFolder,
                        Size = x.Size,
                        ObjectId = x.ObjectId
                    }).ToList();
                return (Items: list, Error: (string?)null);
            }
            catch (Exception ex) { return (Items: new List<FsItem>(), Error: (string?)ex.Message); }
        });
        DevicePathText.Text = string.IsNullOrEmpty(relPath) ? "/" : "/" + relPath;
        DeviceList.ItemsSource = result.Items;
        if (result.Error != null) ShowNotice(InfoBarSeverity.Error, "无法打开设备", result.Error);
    }

    // ======================================================================
    // 传输
    // ======================================================================
    private async void OnCopyToDevice(object sender, RoutedEventArgs e) => await RunTransferAsync(OperationMode.Copy, toDevice: true);
    private async void OnMoveToDevice(object sender, RoutedEventArgs e) => await RunTransferAsync(OperationMode.Move, toDevice: true);
    private async void OnCopyToLocal(object sender, RoutedEventArgs e) => await RunTransferAsync(OperationMode.Copy, toDevice: false);
    private async void OnMoveToLocal(object sender, RoutedEventArgs e) => await RunTransferAsync(OperationMode.Move, toDevice: false);

    private async Task RunTransferAsync(OperationMode op, bool toDevice)
    {
        if (_cts is { IsCancellationRequested: false }) return; // 已有传输进行中
        var dev = _device;
        if (dev == null && toDevice) { ShowNotice(InfoBarSeverity.Warning, "请选择目标设备"); return; }

        List<FsItem> source;
        if (toDevice)
        {
            source = LocalList.SelectedItems.Cast<FsItem>().ToList();
            if (source.Count == 0 && !string.IsNullOrEmpty(_localDir))
            {
                ShowNotice(InfoBarSeverity.Warning, "请在左侧选择要传输的文件");
                return;
            }
        }
        else
        {
            source = DeviceList.SelectedItems.Cast<FsItem>().ToList();
            if (source.Count == 0) { ShowNotice(InfoBarSeverity.Warning, "请在右侧选择要传输到本机的文件"); return; }
        }

        if (source.Count == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, toDevice ? "请在左侧选择要传输的文件" : "请在右侧选择要传输到本机的文件");
            return;
        }

        AppSettings.Current.OperationMode = op;
        TransferDirection direction = ResolveDirection(dev, toDevice);
        var jobs = await BuildJobsAsync(source, toDevice, dev, direction, CancellationToken.None);
        await ExecuteTransferAsync(direction, jobs, dev);
    }

    /// <summary>
    /// 统一的传输执行器：所有批量按钮与复制/剪切/粘贴右键都走这里。
    /// 真实调用 CopyEngine 并把结果写入 DatabaseService 的 transfers / history_items。
    /// </summary>
    private async Task ExecuteTransferAsync(TransferDirection direction, List<TransferJobItem> jobs, DeviceInfo? dev)
    {
        if (jobs.Count == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "没有可传输的文件");
            return;
        }
        if (_cts is { IsCancellationRequested: false }) return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        TransientBegin();

        long transferId = 0;
        string started = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        try
        {
            transferId = DatabaseService.Current.BeginTransfer(
                direction.ToString(), dev?.Name ?? dev?.Id, started,
                jobs.Count, 0, 0, 0, jobs.Sum(j => j.Size));
        }
        catch (Exception ex) { AppLog.Error("FileManager", ex, "记录传输开始失败"); }

        try
        {
            await _engine.RunAsync(jobs, direction, ct);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "传输异常", ex.Message);
        }
        finally
        {
            if (transferId > 0)
            {
                try
                {
                    foreach (var j in jobs)
                    {
                        string target = j.TargetLocal ??
                            (string.IsNullOrEmpty(j.TargetMtpParent) && string.IsNullOrEmpty(j.TargetAdbParent)
                                ? j.TargetName
                                : $"{j.TargetMtpParent ?? j.TargetAdbParent?.TrimEnd('/')}/{j.TargetName}");
                        DatabaseService.Current.AddHistoryItem(transferId,
                            j.SourceLocal ?? j.SourceMtpObjectId ?? j.SourceAdbPath, target, j.Size, "done", null);
                    }
                    var s = _stats;
                    DatabaseService.Current.FinishTransfer(transferId,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        s.DoneItems, s.FailedItems, s.SkippedItems,
                        s.CopiedBytes, (int)s.PeakSpeed, s.IsCancelled, s.LastError);
                }
                catch (Exception ex) { AppLog.Error("FileManager", ex, "记录传输完成失败"); }
            }
            TransientEnd();
        }
    }

    private static TransferDirection ResolveDirection(DeviceInfo? dev, bool toDevice)
    {
        if (dev?.Kind == DeviceKind.MtpDevice)
            return toDevice ? TransferDirection.LocalToMtp : TransferDirection.MtpToLocal;
        if (dev?.Kind == DeviceKind.AndroidAdb)
            return toDevice ? TransferDirection.LocalToAdb : TransferDirection.AdbToLocal;
        return TransferDirection.LocalToLocal;
    }

    private Task<List<TransferJobItem>> BuildJobsAsync(
        List<FsItem> source, bool toDevice, DeviceInfo? dev, TransferDirection direction, CancellationToken ct)
        => Task.Run(() =>
        {
            if (direction == TransferDirection.LocalToMtp)
                return BuildLocalToMtp(source, dev!.Id, _mtpRelPath);

            if (direction == TransferDirection.MtpToLocal)
            {
                string localDest = string.IsNullOrEmpty(_localDir)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                    : _localDir;
                return BuildMtpToLocal(source, dev!.Id, localDest);
            }

            if (direction == TransferDirection.LocalToAdb)
            {
                string adbDest = string.IsNullOrEmpty(_adbPath) ? (dev!.RootPath ?? "/sdcard") : _adbPath;
                return BuildLocalToAdb(source, dev!.Id, adbDest);
            }

            if (direction == TransferDirection.AdbToLocal)
            {
                string localDest = string.IsNullOrEmpty(_localDir)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                    : _localDir;
                return BuildAdbToLocal(source, dev!.Id, localDest);
            }

            // LocalToLocal：本机 ↔ 可移动磁盘
            string destDir = toDevice
                ? (string.IsNullOrEmpty(_deviceDir) ? (dev!.RootPath ?? "") : _deviceDir)
                : (string.IsNullOrEmpty(_localDir) ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop) : _localDir);
            return BuildLocalToLocal(source, destDir);
        }, ct);

    private static List<TransferJobItem> BuildLocalToLocal(List<FsItem> source, string destDir)
    {
        var jobs = new List<TransferJobItem>();
        foreach (var it in source)
        {
            string srcFull = it.LocalPath ?? "";
            if (srcFull.Length == 0) continue;
            if (it.IsFolder) EnumerateLocalTree(srcFull, srcFull, destDir, jobs);
            else jobs.Add(new TransferJobItem
            {
                SourceLocal = srcFull,
                TargetLocal = Path.Combine(destDir, Path.GetFileName(srcFull)),
                TargetName = Path.GetFileName(srcFull),
                Size = it.Size,
                IsFolder = false
            });
        }
        return jobs;
    }

    private static void EnumerateLocalTree(string folder, string baseDir, string destDir, List<TransferJobItem> jobs)
    {
        foreach (var d in Directory.EnumerateDirectories(folder))
            EnumerateLocalTree(d, baseDir, destDir, jobs);
        foreach (var f in Directory.EnumerateFiles(folder))
        {
            string rel = f[(baseDir.Length + 1)..];
            jobs.Add(new TransferJobItem
            {
                SourceLocal = f,
                TargetLocal = Path.Combine(destDir, rel),
                TargetName = Path.GetFileName(f),
                Size = new FileInfo(f).Length,
                IsFolder = false
            });
        }
    }

    private static List<TransferJobItem> BuildLocalToMtp(List<FsItem> source, string deviceId, string mtpRelPath)
    {
        var jobs = new List<TransferJobItem>();
        foreach (var it in source)
        {
            string srcFull = it.LocalPath ?? "";
            if (srcFull.Length == 0) continue;
            if (it.IsFolder) EnumerateLocalTreeToMtp(srcFull, mtpRelPath, deviceId, jobs);
            else jobs.Add(new TransferJobItem
            {
                DeviceId = deviceId,
                SourceLocal = srcFull,
                TargetMtpParent = mtpRelPath,
                TargetName = Path.GetFileName(srcFull),
                Size = it.Size,
                IsFolder = false
            });
        }
        return jobs;
    }

    private static void EnumerateLocalTreeToMtp(string folder, string baseRel, string deviceId, List<TransferJobItem> jobs)
    {
        var folderName = Path.GetFileName(folder);
        string currentRel = string.IsNullOrEmpty(baseRel) ? folderName : baseRel + "/" + folderName;
        foreach (var f in Directory.EnumerateFiles(folder))
            jobs.Add(new TransferJobItem
            {
                DeviceId = deviceId,
                SourceLocal = f,
                TargetMtpParent = currentRel,
                TargetName = Path.GetFileName(f),
                Size = new FileInfo(f).Length,
                IsFolder = false
            });
        foreach (var d in Directory.EnumerateDirectories(folder))
            EnumerateLocalTreeToMtp(d, currentRel, deviceId, jobs);
    }

    private static List<TransferJobItem> BuildMtpToLocal(List<FsItem> source, string deviceId, string localDest)
    {
        var jobs = new List<TransferJobItem>();
        using var s = new MtpSession(deviceId);
        s.Open();
        foreach (var it in source)
        {
            string oid = it.ObjectId ?? "";
            if (oid.Length == 0) continue;
            if (it.IsFolder) EnumerateMtpTree(oid, it.Name, s, deviceId, localDest, jobs);
            else jobs.Add(new TransferJobItem
            {
                DeviceId = deviceId,
                SourceMtpObjectId = oid,
                Size = it.Size,
                TargetLocal = Path.Combine(localDest, it.Name),
                TargetName = it.Name,
                IsFolder = false
            });
        }
        return jobs;
    }

    private static void EnumerateMtpTree(string oid, string rel, MtpSession s, string deviceId, string localDest, List<TransferJobItem> jobs)
    {
        foreach (var en in s.ListDirectory(oid))
        {
            if (en.IsFolder)
                EnumerateMtpTree(en.ObjectId, rel + "/" + en.Name, s, deviceId, localDest, jobs);
            else
                jobs.Add(new TransferJobItem
                {
                    DeviceId = deviceId,
                    SourceMtpObjectId = en.ObjectId,
                    Size = en.Size,
                    TargetLocal = Path.Combine(localDest, rel + "/" + en.Name),
                    TargetName = en.Name,
                    IsFolder = false
                });
        }
    }

    // ------------------------------------------------------------------
    // ADB 任务构建（本地 → 安卓 / 安卓 → 本地）
    // ------------------------------------------------------------------

    /// <summary>本机 → ADB。单文件 TargetAdbParent=当前设备目录；
    /// 文件夹则按相对路径映射到设备目录树下（CopyEngine 会递归 EnsureDir）。</summary>
    private static List<TransferJobItem> BuildLocalToAdb(List<FsItem> source, string deviceId, string adbDir)
    {
        var jobs = new List<TransferJobItem>();
        foreach (var it in source)
        {
            string srcFull = it.LocalPath ?? "";
            if (srcFull.Length == 0) continue;
            string parent = adbDir.TrimEnd('/');
            if (it.IsFolder)
                EnumerateLocalTreeToAdb(srcFull, parent, deviceId, jobs);
            else
                jobs.Add(new TransferJobItem
                {
                    DeviceId = deviceId,
                    SourceLocal = srcFull,
                    TargetAdbParent = parent,
                    TargetName = Path.GetFileName(srcFull),
                    Size = it.Size,
                    IsFolder = false
                });
        }
        return jobs;
    }

    private static void EnumerateLocalTreeToAdb(string folder, string parentAdbDir, string deviceId, List<TransferJobItem> jobs)
    {
        var folderName = Path.GetFileName(folder);
        string current = parentAdbDir + "/" + folderName;
        foreach (var f in Directory.EnumerateFiles(folder))
            jobs.Add(new TransferJobItem
            {
                DeviceId = deviceId,
                SourceLocal = f,
                TargetAdbParent = current,
                TargetName = Path.GetFileName(f),
                Size = new FileInfo(f).Length,
                IsFolder = false
            });
        foreach (var d in Directory.EnumerateDirectories(folder))
            EnumerateLocalTreeToAdb(d, current, deviceId, jobs);
    }

    /// <summary>ADB → 本机。递归枚举设备子树，逐文件生成 pull 任务。</summary>
    private static List<TransferJobItem> BuildAdbToLocal(List<FsItem> source, string deviceId, string localDest)
    {
        var jobs = new List<TransferJobItem>();
        using var s = new AdbSession(deviceId);
        s.Open();
        foreach (var it in source)
        {
            string path = it.AdbPath ?? "";
            if (path.Length == 0) continue;
            if (it.IsFolder)
                EnumerateAdbTree(s, path, it.Name, deviceId, localDest, jobs);
            else
                jobs.Add(new TransferJobItem
                {
                    DeviceId = deviceId,
                    SourceAdbPath = path,
                    Size = it.Size,
                    TargetLocal = Path.Combine(localDest, it.Name),
                    TargetName = it.Name,
                    IsFolder = false
                });
        }
        return jobs;
    }

    private static void EnumerateAdbTree(AdbSession s, string folder, string rel, string deviceId, string localDest, List<TransferJobItem> jobs)
    {
        foreach (var en in s.ListDirectory(folder))
        {
            if (en.IsFolder)
                EnumerateAdbTree(s, en.Path, rel + "/" + en.Name, deviceId, localDest, jobs);
            else
                jobs.Add(new TransferJobItem
                {
                    DeviceId = deviceId,
                    SourceAdbPath = en.Path,
                    Size = en.Size,
                    TargetLocal = Path.Combine(localDest, rel + "/" + en.Name),
                    TargetName = en.Name,
                    IsFolder = false
                });
        }
    }

    // ======================================================================
    // 右键上下文菜单（批量复选 + 右键项菜单 + 空白菜单）
    // ======================================================================
    private void OnLocalContextRequested(UIElement sender, ContextRequestedEventArgs args)
        => ShowContextMenu(sender, args, isDeviceBar: false);

    private void OnDeviceContextRequested(UIElement sender, ContextRequestedEventArgs args)
        => ShowContextMenu(sender, args, isDeviceBar: true);

    private void ShowContextMenu(UIElement sender, ContextRequestedEventArgs args, bool isDeviceBar)
    {
        ListView list = isDeviceBar ? DeviceList : LocalList;
        FsItem? target = FindAncestorOrSelf<ListViewItem>(args.OriginalSource as DependencyObject)
            ?.Content as FsItem;
        bool isMtp = isDeviceBar && _device?.Kind == DeviceKind.MtpDevice;
        bool isAdb = isDeviceBar && _device?.Kind == DeviceKind.AndroidAdb;

        var menu = new MenuFlyout();

        if (target != null)
        {
            // ---- 命中项：文件/文件夹操作 ----
            if (target.IsFolder)
            {
                var open = new MenuFlyoutItem { Text = "打开", Icon = new SymbolIcon(Symbol.OpenFile) };
                open.Click += (_, __) =>
                {
                    if (isDeviceBar) EnterDeviceFolder(target);
                    else EnterLocalFolder(target);
                };
                menu.Items.Add(open);
            }
            else
            {
                var open = new MenuFlyoutItem { Text = "打开", Icon = new SymbolIcon(Symbol.OpenFile) };
                open.Click += (_, __) =>
                {
                    if (isMtp || isAdb) { ShowNotice(InfoBarSeverity.Informational, "无法直接打开", "请先把该文件复制到本机后再打开。"); return; }
                    if (!string.IsNullOrEmpty(target.LocalPath)) OpenWithShell(target.LocalPath);
                };
                menu.Items.Add(open);

                var loc = new MenuFlyoutItem { Text = "打开所在文件夹" };
                loc.IsEnabled = !isMtp && !isAdb && !string.IsNullOrEmpty(target.LocalPath) && File.Exists(target.LocalPath);
                loc.Click += (_, __) => { if (!string.IsNullOrEmpty(target.LocalPath)) OpenShellSelect(target.LocalPath); };
                menu.Items.Add(loc);
            }

            if (target.IsFolder)
            {
                var ren = new MenuFlyoutItem { Text = "重命名", Icon = new SymbolIcon(Symbol.Rename) };
                ren.IsEnabled = !isMtp; // MTP 设备内重命名暂不支持；ADB 支持
                ren.Click += async (_, __) => { if (isMtp) ShowNotice(InfoBarSeverity.Warning, "暂不支持", "MTP 设备内重命名暂不支持。"); else await RenameItemAsync(target, isDeviceBar); };
                menu.Items.Add(ren);
            }

            var del = new MenuFlyoutItem { Text = "删除", Icon = new SymbolIcon(Symbol.Delete) };
            del.Click += async (_, __) => await DeleteItemsAsync(ResolveSelection(list, target), isDeviceBar);
            menu.Items.Add(del);

            var copy = new MenuFlyoutItem { Text = "复制", Icon = new SymbolIcon(Symbol.Copy) };
            copy.Click += (_, __) =>
            {
                _clip = MakeClip(ResolveSelection(list, target), isDeviceBar, cut: false);
                ShowNotice(InfoBarSeverity.Success, "已复制", $"已复制 {_clip.Items.Count} 项到剪贴板，可在任意面板粘贴。");
            };
            menu.Items.Add(copy);

            var cut = new MenuFlyoutItem { Text = "剪切", Icon = new SymbolIcon(Symbol.Cut) };
            cut.Click += (_, __) =>
            {
                _clip = MakeClip(ResolveSelection(list, target), isDeviceBar, cut: true);
                ShowNotice(InfoBarSeverity.Success, "已剪切", $"已剪切 {_clip.Items.Count} 项，粘贴后原位置将被删除。");
            };
            menu.Items.Add(cut);

            menu.Items.Add(new MenuFlyoutSeparator());
        }
        else
        {
            // ---- 空白处：刷新 / 新建文件夹 / 粘贴 ----
            var refresh = new MenuFlyoutItem { Text = "刷新", Icon = new SymbolIcon(Symbol.Refresh) };
            refresh.Click += (_, __) =>
            {
                if (isDeviceBar) _ = ReloadDeviceListAsync();
                else RefreshLocal();
            };
            menu.Items.Add(refresh);

            var nf = new MenuFlyoutItem { Text = "新建文件夹", Icon = new SymbolIcon(Symbol.NewFolder) };
            nf.Click += async (_, __) => await NewFolderAsync(isDeviceBar);
            menu.Items.Add(nf);
        }

        // 粘贴始终可用（命中项与空白菜单都提供）
        var paste = new MenuFlyoutItem { Text = "粘贴", Icon = new SymbolIcon(Symbol.Paste) };
        paste.IsEnabled = _clip != null;
        paste.Click += async (_, __) => await PasteIntoAsync(isDeviceBar);
        menu.Items.Add(paste);

        args.TryGetPosition(list, out var pt);
        menu.ShowAt(list, pt);
    }

    private static T? FindAncestorOrSelf<T>(DependencyObject? o) where T : DependencyObject
    {
        while (o != null)
        {
            if (o is T t) return t;
            o = VisualTreeHelper.GetParent(o);
        }
        return null;
    }

    private static List<FsItem> ResolveSelection(ListView list, FsItem? target)
    {
        var sel = list.SelectedItems.OfType<FsItem>().ToList();
        if (target != null && sel.Any(x => ReferenceEquals(x, target))) return sel;
        if (target != null) return new List<FsItem> { target };
        return sel;
    }

    private ClipCell MakeClip(List<FsItem> items, bool fromDevice, bool cut)
    {
        bool isMtp = fromDevice && _device?.Kind == DeviceKind.MtpDevice;
        bool isAdb = fromDevice && _device?.Kind == DeviceKind.AndroidAdb;
        return new ClipCell
        {
            Items = items,
            IsCut = cut,
            SourceIsMtp = isMtp,
            SourceIsAdb = isAdb,
            SourceDeviceId = (isMtp || isAdb) ? _device!.Id : null,
            SourceDeviceName = fromDevice ? _device?.Name : null,
            SourceMtpRel = isMtp ? _mtpRelPath : null,
            SourceAdbDir = isAdb ? (string.IsNullOrEmpty(_adbPath) ? (_device!.RootPath ?? "/sdcard") : _adbPath) : null
        };
    }

    // ---- 右键/菜单的粘贴：把剪贴板内容按方向粘到目标栏 ----
    private async Task PasteIntoAsync(bool toLocalBar)
    {
        if (_clip == null) return;
        if (_cts is { IsCancellationRequested: false }) return;
        var cl = _clip;
        DeviceInfo? tgtDev = toLocalBar ? null : _device;
        bool tgtMtp = !toLocalBar && tgtDev?.Kind == DeviceKind.MtpDevice;
        bool tgtAdb = !toLocalBar && tgtDev?.Kind == DeviceKind.AndroidAdb;

        AppSettings.Current.OperationMode = cl.IsCut ? OperationMode.Move : OperationMode.Copy;

        TransferDirection direction;
        if (cl.SourceIsMtp)
        {
            if (tgtMtp)
            {
                if (cl.SourceDeviceId != tgtDev!.Id)
                {
                    ShowNotice(InfoBarSeverity.Warning, "暂不支持跨设备粘贴", "目标设备与源设备不是同一台，请先复制到本机中转。");
                    return;
                }
                direction = TransferDirection.MtpToMtp;
            }
            else direction = TransferDirection.MtpToLocal;
        }
        else if (cl.SourceIsAdb)
        {
            if (tgtAdb)
            {
                if (cl.SourceDeviceId != tgtDev!.Id)
                {
                    ShowNotice(InfoBarSeverity.Warning, "暂不支持跨设备粘贴", "目标设备与源设备不是同一台，请先复制到本机中转。");
                    return;
                }
                direction = TransferDirection.AdbToAdb;
            }
            else direction = TransferDirection.AdbToLocal;
        }
        else
        {
            direction = tgtMtp ? TransferDirection.LocalToMtp
                : tgtAdb ? TransferDirection.LocalToAdb
                : TransferDirection.LocalToLocal;
        }

        var jobs = await BuildPasteJobsAsync(cl, direction, tgtDev, tgtMtp, CancellationToken.None);
        DeviceInfo? logDev = (tgtMtp || tgtAdb) ? tgtDev
            : (cl.SourceIsAdb || cl.SourceIsMtp) ? _device
            : null;
        await ExecuteTransferAsync(direction, jobs, logDev);
    }

    private Task<List<TransferJobItem>> BuildPasteJobsAsync(
        ClipCell cl, TransferDirection dir, DeviceInfo? tgtDev, bool tgtMtp, CancellationToken ct)
        => Task.Run(() =>
        {
            switch (dir)
            {
                case TransferDirection.MtpToMtp:
                {
                    string targetParent;
                    using (var s = new MtpSession(tgtDev!.Id))
                    {
                        s.Open();
                        targetParent = _mtpStack.Count > 0 ? _mtpStack.Peek().ObjectId : s.RootObjectId;
                    }
                    var jobs = new List<TransferJobItem>();
                    foreach (var it in cl.Items)
                    {
                        if (string.IsNullOrEmpty(it.ObjectId)) continue;
                        jobs.Add(new TransferJobItem
                        {
                            DeviceId = tgtDev.Id,
                            SourceMtpObjectId = it.ObjectId,
                            TargetMtpParent = targetParent,
                            TargetName = it.Name,
                            Size = it.Size,
                            IsFolder = it.IsFolder
                        });
                    }
                    return jobs;
                }
                case TransferDirection.MtpToLocal:
                {
                    string localDest = string.IsNullOrEmpty(_localDir)
                        ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                        : _localDir;
                    return BuildMtpToLocal(cl.Items, cl.SourceDeviceId!, localDest);
                }
                case TransferDirection.LocalToMtp:
                    return BuildLocalToMtp(
                        cl.Items.Where(i => !string.IsNullOrEmpty(i.LocalPath)).ToList(), tgtDev!.Id, _mtpRelPath);
                case TransferDirection.AdbToAdb:
                {
                    string targetAdb = string.IsNullOrEmpty(_adbPath)
                        ? (tgtDev!.RootPath ?? "/sdcard") : _adbPath;
                    var jobs = new List<TransferJobItem>();
                    foreach (var it in cl.Items)
                    {
                        if (string.IsNullOrEmpty(it.AdbPath)) continue;
                        jobs.Add(new TransferJobItem
                        {
                            DeviceId = tgtDev!.Id,
                            SourceAdbPath = it.AdbPath,
                            TargetAdbParent = targetAdb,
                            TargetName = it.Name,
                            Size = it.Size,
                            IsFolder = it.IsFolder
                        });
                    }
                    return jobs;
                }
                case TransferDirection.AdbToLocal:
                {
                    string localDest = string.IsNullOrEmpty(_localDir)
                        ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                        : _localDir;
                    return BuildAdbToLocal(cl.Items, cl.SourceDeviceId!, localDest);
                }
                case TransferDirection.LocalToAdb:
                {
                    string targetAdb = string.IsNullOrEmpty(_adbPath)
                        ? (tgtDev!.RootPath ?? "/sdcard") : _adbPath;
                    return BuildLocalToAdb(
                        cl.Items.Where(i => !string.IsNullOrEmpty(i.LocalPath)).ToList(), tgtDev!.Id, targetAdb);
                }
                default:
                {
                    string destDir;
                    if (tgtDev != null)
                        destDir = string.IsNullOrEmpty(_deviceDir) ? (tgtDev.RootPath ?? "") : _deviceDir;
                    else
                        destDir = string.IsNullOrEmpty(_localDir)
                            ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                            : _localDir;
                    return BuildLocalToLocal(
                        cl.Items.Where(i => !string.IsNullOrEmpty(i.LocalPath)).ToList(), destDir);
                }
            }
        }, ct);

    // ---- 右键操作：重命名 / 删除 / 新建文件夹 ----
    private async Task RenameItemAsync(FsItem target, bool isDeviceBar)
    {
        var dev = _device;
        if (isDeviceBar && dev?.Kind == DeviceKind.MtpDevice)
        {
            ShowNotice(InfoBarSeverity.Warning, "暂不支持", "MTP 设备内重命名暂不支持。");
            return;
        }

        string? newName = await PromptTextAsync("重命名", target.Name);
        if (newName == null || string.Equals(newName, target.Name, StringComparison.OrdinalIgnoreCase)) return;

        // ADB 设备内重命名（mv）
        if (isDeviceBar && dev?.Kind == DeviceKind.AndroidAdb)
        {
            var adbPath = target.AdbPath;
            if (string.IsNullOrEmpty(adbPath)) return;
            newName = SafeAdbName(newName);
            string adbNewPath = AdbParentJoin(adbPath, newName);
            try
            {
                await Task.Run(() =>
                {
                    using var s = new AdbSession(dev.Id);
                    s.Open();
                    if (!s.RenameItem(adbPath, adbNewPath)) throw new IOException("设备重命名命令执行失败。");
                });
            }
            catch (Exception ex)
            {
                ShowNotice(InfoBarSeverity.Error, "重命名失败", ex.Message);
                return;
            }
            await ReloadAfterMutationAsync(isDeviceBar);
            return;
        }

        string? oldPath = target.LocalPath;
        if (string.IsNullOrEmpty(oldPath)) return;

        newName = PathCompat.Sanitize(newName);
        string dir = Path.GetDirectoryName(oldPath)!;
        string newPath = Path.Combine(dir, newName);
        try
        {
            if (target.IsFolder) Directory.Move(oldPath, newPath);
            else File.Move(oldPath, newPath);
            try
            {
                DatabaseService.Current.RecordRenameAsync(oldPath, target.Name, newName,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            }
            catch (Exception ex) { AppLog.Error("FileManager", ex, "记录重命名失败"); }
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "重命名失败", ex.Message);
            return;
        }
        await ReloadAfterMutationAsync(isDeviceBar);
    }

    private async Task DeleteItemsAsync(List<FsItem> items, bool isDeviceBar)
    {
        if (items.Count == 0) return;
        if (XamlRoot == null) return;
        var dev = _device;
        var confirm = new ContentDialog
        {
            Title = "删除所选",
            Content = $"确定删除选中的 {items.Count} 个项目吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        if (isDeviceBar && dev?.Kind == DeviceKind.AndroidAdb)
        {
            var paths = items.Where(x => x.AdbPath != null).Select(x => x.AdbPath!).ToList();
            if (paths.Count > 0)
                await Task.Run(() =>
                {
                    using var s = new AdbSession(dev.Id);
                    s.Open();
                    foreach (var p in paths)
                    {
                        try { s.DeleteItem(p); }
                        catch (Exception ex) { AppLog.Warn("FileManager", $"ADB 删除失败 {p}：{ex.Message}"); }
                    }
                });
        }
        else if (isDeviceBar && dev?.Kind == DeviceKind.MtpDevice)
        {
            var ids = items.Where(x => x.ObjectId != null).Select(x => x.ObjectId!).ToList();
            if (ids.Count > 0)
                await Task.Run(() =>
                {
                    using var s = new MtpSession(dev.Id);
                    s.Open();
                    foreach (var id in ids) s.DeleteItem(id);
                });
        }
        else
        {
            foreach (var it in items)
            {
                try
                {
                    if (string.IsNullOrEmpty(it.LocalPath)) continue;
                    if (it.IsFolder) Directory.Delete(it.LocalPath, true);
                    else File.Delete(it.LocalPath);
                }
                catch (Exception ex)
                {
                    ShowNotice(InfoBarSeverity.Error, "删除失败", ex.Message);
                }
            }
        }
        await ReloadAfterMutationAsync(isDeviceBar);
    }

    private async Task NewFolderAsync(bool isDeviceBar)
    {
        var dev = _device;
        string? name = await PromptTextAsync("新建文件夹", "新建文件夹");
        if (name == null) return;
        string safeName = SafeAdbName(name);

        if (isDeviceBar && dev?.Kind == DeviceKind.AndroidAdb)
        {
            string baseAdb = string.IsNullOrEmpty(_adbPath) ? (dev.RootPath ?? "/sdcard") : _adbPath;
            await Task.Run(() =>
            {
                using var s = new AdbSession(dev.Id);
                s.Open();
                s.EnsureDir(baseAdb.TrimEnd('/') + "/" + safeName.TrimStart('/'));
            });
        }
        else if (isDeviceBar && dev?.Kind == DeviceKind.MtpDevice)
        {
            await Task.Run(() =>
            {
                using var s = new MtpSession(dev.Id);
                s.Open();
                string parent = _mtpStack.Count > 0 ? _mtpStack.Peek().ObjectId : s.RootObjectId;
                s.EnsureFolder(parent, name);
            });
        }
        else
        {
            string baseDir = isDeviceBar
                ? (string.IsNullOrEmpty(_deviceDir) ? (dev?.RootPath ?? "") : _deviceDir)
                : _localDir;
            if (string.IsNullOrEmpty(baseDir))
            {
                ShowNotice(InfoBarSeverity.Warning, "请先进入目录", "请先进入任意文件夹后再新建。");
                return;
            }
            try { Directory.CreateDirectory(Path.Combine(baseDir, PathCompat.Sanitize(name))); }
            catch (Exception ex) { ShowNotice(InfoBarSeverity.Error, "新建失败", ex.Message); return; }
        }
        await ReloadAfterMutationAsync(isDeviceBar);
    }

    private async Task ReloadAfterMutationAsync(bool isDeviceBar)
    {
        if (isDeviceBar) { await ReloadDeviceListAsync(); return; }
        RefreshLocal();
    }

    private async Task<string?> PromptTextAsync(string title, string initial)
    {
        if (XamlRoot == null) return null;
        var box = new TextBox { Text = initial, MinWidth = 260 };
        box.SelectAll();
        var dlg = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        var name = box.Text?.Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static void OpenWithShell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    private static void OpenShellSelect(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch { }
    }

    // ======================================================================
    // ADB 路径辅助
    // ======================================================================
    /// <summary>设备路径的上级目录；根/空输入返回 ""。</summary>
    private static string AdbParent(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var t = path.TrimEnd('/');
        if (t.Length == 0) return "";
        int i = t.LastIndexOf('/');
        return i <= 0 ? "/" : t[..i];
    }

    /// <summary>把 name 拼到 path 的父目录上（重命名用）。</summary>
    private static string AdbParentJoin(string path, string name)
    {
        string parent = AdbParent(path);
        return (parent == "/" ? "/" + name.TrimStart('/') : parent.TrimEnd('/') + "/" + name.TrimStart('/'));
    }

    /// <summary>ADB/Linux 文件名清洗：仅去除路径分隔与 NUL，保留全 Unicode 与扩展字符。</summary>
    private static string SafeAdbName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "未命名";
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c == '/' || c == '\\' || c == '\0') sb.Append('_');
            else sb.Append(c);
        }
        return sb.Length == 0 ? "未命名" : sb.ToString();
    }

    // ======================================================================
    // 删除
    // ======================================================================
    private async void OnDeleteSelected(object sender, RoutedEventArgs e)
    {
        var sel = DeviceList.SelectedItems.OfType<FsItem>().ToList();
        if (sel.Count == 0) return;
        await DeleteItemsAsync(sel, isDeviceBar: true);
    }

    // ======================================================================
    // 暂停 / 取消
    // ======================================================================
    private void OnPauseToggle(object sender, RoutedEventArgs e)
    {
        if (_engine.IsPaused) { _engine.RequestResume(); PauseBtn.Content = "暂停"; }
        else { _engine.RequestPause(); PauseBtn.Content = "继续"; }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ======================================================================
    // 传输过程状态 / 完成弹窗
    // ======================================================================
    private void TransientBegin()
    {
        CancelBtn.IsEnabled = true;
        PauseBtn.IsEnabled = true;
        OverallProgress.Value = 0;
        SpeedText.Text = "";
        PeakSpeedText.Text = "";
        StatusText.Text = "准备中…";
    }

    private async void TransientEnd()
    {
        try
        {
            CancelBtn.IsEnabled = false;
            PauseBtn.IsEnabled = false;
            _cts = null;
            _stats.MarkIdle();
            await ShowResultDialogAsync();
            await ReloadDeviceListAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("FileManager", ex, "传输结束处理异常");
        }
    }

    private async Task ShowResultDialogAsync()
    {
        var s = _stats;
        long avg = (long)(s.CopiedBytes / Math.Max(1e-6, s.Elapsed.TotalSeconds));
        string title = s.IsCancelled ? "传输已中断" : (s.FailedItems == 0 ? "传输完成" : "传输完成（有失败）");
        string headline = s.IsCancelled
            ? $"已中断：完成 {s.DoneItems} / {s.TotalItems} 项"
            : s.FailedItems == 0
                ? $"传输成功，共 {s.DoneItems} 项"
                : $"已完成，存在 {s.FailedItems} 个失败项";

        var panel = new StackPanel { Spacing = 8, MinWidth = 320, MaxWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = headline,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var detail = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
        AddResultLine(detail, "成功", $"{s.DoneItems} 项");
        AddResultLine(detail, "失败", $"{s.FailedItems} 项");
        AddResultLine(detail, "跳过", $"{s.SkippedItems} 项");
        AddResultLine(detail, "传输量", $"{DeviceInfo.FormatBytes(s.CopiedBytes)} / {DeviceInfo.FormatBytes(s.TotalBytes)}");
        AddResultLine(detail, "耗时", $"{s.Elapsed.TotalSeconds:0.0} 秒");
        AddResultLine(detail, "平均速度", $"{DeviceInfo.FormatBytes(avg)}/s");
        AddResultLine(detail, "速度峰值", $"{DeviceInfo.FormatBytes((long)s.PeakSpeed)}/s");
        panel.Children.Add(detail);

        if (!string.IsNullOrEmpty(s.LastError))
            panel.Children.Add(new TextBlock
            {
                Text = "最后错误：" + s.LastError,
                FontSize = 12,
                Foreground = GetBrush("ErrRedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });
        else
            panel.Children.Add(new TextBlock
            {
                Text = s.SkippedItems > 0
                    ? $"跳过 {s.SkippedItems} 项：目标已存在且大小一致（断点续传），或策略为跳过。"
                    : "全部文件已成功处理。",
                FontSize = 12,
                Foreground = GetBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });

        if (XamlRoot == null) return;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }

    private void AddResultLine(StackPanel panel, string label, string value)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labelTb = new TextBlock
        {
            Text = label,
            FontSize = 13,
            Foreground = GetBrush("TextFillColorSecondaryBrush")
        };
        var valueTb = new TextBlock
        {
            Text = value,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        Grid.SetColumn(valueTb, 1);
        grid.Children.Add(labelTb);
        grid.Children.Add(valueTb);
        panel.Children.Add(grid);
    }

    private static Brush GetBrush(string key)
    {
        try { return (Brush)Application.Current.Resources[key]; }
        catch { return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9C, 0xA5, 0xB4)); }
    }

    private sealed record MtpLoc(string ObjectId, string Name);

    /// <summary>复制/剪切剪贴板单元：记录源来自本机 / MTP / ADB，供粘贴时解析方向。</summary>
    private sealed class ClipCell
    {
        public List<FsItem> Items = new();
        public bool IsCut;
        public bool SourceIsMtp;          // 源来自 MTP 设备
        public bool SourceIsAdb;          // 源来自 ADB 设备
        public string? SourceDeviceId;     // 设备源 Id（MTP / ADB）
        public string? SourceDeviceName;   // 源设备显示名
        public string? SourceMtpRel;       // MTP 源所在相对路径（备用）
        public string? SourceAdbDir;       // ADB 源所在绝对目录（备用）
    }
}