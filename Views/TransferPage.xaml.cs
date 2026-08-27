using System.Collections.ObjectModel;
using System.IO;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Msp = Microsoft.Windows.Storage.Pickers;

namespace FastTransfer.Views;

/// <summary>
/// 传输页：设备选择 + 文件添加（对话框/拖放）+ 进度展示。
/// </summary>
public sealed partial class TransferPage : Page
{
    private readonly DeviceService _deviceService = new();
    private readonly ObservableCollection<FileRow> _rows = new();
    private readonly Dictionary<string, TransferItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly TransferStats _stats = new();
    private readonly CopyEngine _engine;
    private CancellationTokenSource? _cts;
    private DispatcherQueueTimer? _timer;
    private DeviceInfo? _device;

    // ---- 方向与源/目标状态 ----
    private TransferDirection _direction = TransferDirection.LocalToMtp;
    private string _localTargetDir = "";              // 本地目标目录
    private string _mtpSourceOid = "";                // 设备源目录对象 ID（设备→本机 / 设备内）
    private string _mtpSourceRel = "";                // 设备源相对路径（仅用于展示）
    private string _mtpTargetOid = "";                // 设备目标目录对象 ID（设备内）
    private string _mtpTargetRel = "";                // 设备目标相对路径（本机→设备）

    public TransferPage()
    {
        InitializeComponent();
        _engine = new CopyEngine(AppSettings.Current, _stats);
        FileList.ItemsSource = _rows;
        DirectionCombo.ItemsSource = DirectionOptions;
        DirectionCombo.DisplayMemberPath = "Label";
        DirectionCombo.SelectedIndex = 1; // 默认：本机→设备
    }

    // 方向选项与提示
    private sealed class DirectionOption
    {
        public DirectionOption(TransferDirection value, string label) { Value = value; Label = label; }
        public TransferDirection Value { get; }
        public string Label { get; }
    }

    private static readonly DirectionOption[] DirectionOptions =
    {
        new(TransferDirection.LocalToLocal, "本机 → 本机"),
        new(TransferDirection.LocalToMtp,   "本机 → 设备"),
        new(TransferDirection.MtpToLocal,   "设备 → 本机"),
        new(TransferDirection.MtpToMtp,     "设备内（设备 → 设备）"),
    };

    private static (string Kind, string Browse) SourceFor(TransferDirection d) => d switch
    {
        TransferDirection.MtpToLocal or TransferDirection.MtpToMtp => ("device", "选择设备目录"),
        _ => ("localAdd", ""),
    };

    private static (string Kind, string Browse) TargetFor(TransferDirection d) => d switch
    {
        TransferDirection.LocalToLocal or TransferDirection.MtpToLocal => ("localDir", "选择本地目录"),
        _ => ("device", "选择设备目录"),
    };

    // ------------------------------------------------------------------
    // 生命周期
    // ------------------------------------------------------------------
    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += OnTimerTick;
        _timer.Start();

        await RefreshDevicesAsync();

        // 消费“设备”页选择的目标设备
        var pending = App.PendingDevice;
        App.PendingDevice = null;
        if (pending != null && DeviceCombo.ItemsSource is IReadOnlyList<DeviceInfo> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Id == pending.Id)
                {
                    DeviceCombo.SelectedIndex = i;
                    break;
                }
            }
        }

        UpdateCount();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        _timer = null;
        _cts?.Cancel();
    }

    // ------------------------------------------------------------------
    // 设备
    // ------------------------------------------------------------------
    private async void OnRefreshDevices(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        RefreshDevicesBtn.IsEnabled = false;
        string? selectedId = _device?.Id;
        DeviceCombo.ItemsSource = null;
        try
        {
            var devices = await Task.Run(() => _deviceService.GetDevices());
            DeviceCombo.ItemsSource = devices;
            if (devices.Count == 0)
                ShowNotice(InfoBarSeverity.Warning, "未发现可用设备",
                    "请插入 U 盘 / 移动硬盘，或连接手机 / 平板 / MP3 后点击“刷新设备”。");
            else if (selectedId != null)
                for (int i = 0; i < devices.Count; i++)
                    if (devices[i].Id == selectedId) { DeviceCombo.SelectedIndex = i; break; }
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "设备枚举失败", ex.Message);
        }
        finally
        {
            RefreshDevicesBtn.IsEnabled = true;
            UpdateStartEnabled();
        }
    }

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        _device = DeviceCombo.SelectedItem as DeviceInfo;
        DeviceInfoText.Text = _device == null ? "" : $"{_device.KindText} · {_device.CapacityText}";
        UpdateStartEnabled();
    }

    // ------------------------------------------------------------------
    // 方向与源/目标
    // ------------------------------------------------------------------
    private void OnDirectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DirectionCombo.SelectedItem is not DirectionOption sel) return;
        _direction = sel.Value;
        // 切换方向时保留各自已填入项（本地源列表不重置），但重置本地目标/设备选择以免张冠李戴
        _localTargetDir = "";
        _mtpSourceOid = "";
        _mtpSourceRel = "";
        _mtpTargetOid = "";
        _mtpTargetRel = "";
        UpdateDirectionUi();
        UpdateStartEnabled();
    }

    private void UpdateDirectionUi()
    {
        var src = SourceFor(_direction);
        var tgt = TargetFor(_direction);

        // 源
        SourceRow.Visibility = Visibility.Visible;
        SourceBrowseBtn.Visibility = src.Kind == "device" ? Visibility.Visible : Visibility.Collapsed;
        if (src.Kind == "device")
            SourcePathText.Text = string.IsNullOrEmpty(_mtpSourceRel) ? "（未选择设备目录）" : "/" + _mtpSourceRel;
        else
            SourcePathText.Text = _rows.Count == 0 ? "（使用上方“添加文件”选取）" : $"已添加 {_rows.Count} 个项目";

        // 目标
        TargetRow.Visibility = Visibility.Visible;
        TargetBrowseBtn.Content = tgt.Browse;
        if (tgt.Kind == "localDir")
            TargetPathText.Text = string.IsNullOrEmpty(_localTargetDir) ? "（未选择本地目录）" : _localTargetDir;
        else
            TargetPathText.Text = _direction == TransferDirection.LocalToMtp
                ? (string.IsNullOrEmpty(_mtpTargetRel) ? "设备根目录（写入到设备根）" : "/" + _mtpTargetRel)
                : (string.IsNullOrEmpty(_mtpTargetOid) ? "（未选择设备目录）" : "/" + _mtpTargetRel);

        // “添加文件”卡片仅在本地源方向显示；设备源方向改为提示
        bool sourceIsDevice = src.Kind == "device";
        AddFilesCard.Visibility = sourceIsDevice ? Visibility.Collapsed : Visibility.Visible;

        DirectionHintText.Text = _direction switch
        {
            TransferDirection.LocalToLocal => "本机↔本机：源使用上方“添加文件”，在“源与目标”中选择目标本地目录。",
            TransferDirection.LocalToMtp => "本机→设备：源使用上方“添加文件”；目标为设备目录（可留空=设备根）。",
            TransferDirection.MtpToLocal => "设备→本机：先选设备目录作为源，再选目标本地目录。需要 MTP 设备。",
            _ => "设备内：选择设备内源目录与目标目录（复制/移动），需要 MTP 设备。",
        };
    }

    private async void OnSourceBrowse(object sender, RoutedEventArgs e)
    {
        if (SourceFor(_direction).Kind != "device") return;
        var picked = await PickDeviceFolderAsync();
        if (picked == null) return;
        _mtpSourceOid = picked.Value.Oid;
        _mtpSourceRel = picked.Value.Rel;
        SourcePathText.Text = "/" + picked.Value.Rel;
        UpdateStartEnabled();
    }

    private async void OnTargetBrowse(object sender, RoutedEventArgs e)
    {
        var kind = TargetFor(_direction).Kind;
        if (kind == "localDir")
        {
            var dlg = new Msp.FolderPicker(GetWindowId());
            dlg.SuggestedStartLocation = Msp.PickerLocationId.Downloads;
            var folder = await dlg.PickSingleFolderAsync();
            if (folder?.Path is string p && !string.IsNullOrEmpty(p))
            {
                _localTargetDir = p;
                TargetPathText.Text = p;
                UpdateStartEnabled();
            }
        }
        else
        {
            var picked = await PickDeviceFolderAsync();
            if (picked == null) return;
            _mtpTargetOid = picked.Value.Oid;
            _mtpTargetRel = picked.Value.Rel;
            TargetPathText.Text = "/" + picked.Value.Rel;
            UpdateStartEnabled();
        }
    }

    /// <summary>ADB 设备目录选择（adb ls 导航），绕过 MTP/WPD 兼容层。Oid=绝对路径，Rel=相对根展示。</summary>
    private async Task<(string Oid, string Rel)?> PickAdbFolderAsync(DeviceInfo dev)
    {
        try
        {
            var session = new AdbSession(dev.Id);
            session.Open();

            var nav = new Stack<(string Path, string Name)>();
            string cur = string.IsNullOrEmpty(dev.RootPath) ? "/sdcard" : dev.RootPath;
            string Rel() => nav.Count == 0 ? "" : string.Join("/", nav.Reverse().Select(x => x.Name));

            var list = new ListView
            {
                MinWidth = 420, MinHeight = 300,
                SelectionMode = ListViewSelectionMode.Single
            };
            var pathBox = new TextBlock
            {
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = GrayBrush()
            };

            void Refresh()
            {
                try
                {
                    var names = session.ListDirectory(cur)
                        .Where(x => x.IsFolder).Select(x => x.Name).ToList();
                    list.ItemsSource = names;
                    pathBox.Text = nav.Count == 0 ? "设备根目录 /" : "/" + Rel();
                }
                catch { list.ItemsSource = new List<string>(); pathBox.Text = "读取目录失败"; }
            }
            Refresh();

            var enterBtn = new Button { Content = "进入" };
            var upBtn = new Button { Content = "返回上级" };
            var dlg = new ContentDialog
            {
                Title = $"选择设备目录 · {dev.Name}",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children = { pathBox, list, new StackPanel
                        { Orientation = Orientation.Horizontal, Spacing = 8, Children = { upBtn, enterBtn } } }
                },
                PrimaryButtonText = "选择此目录",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };

            (string Oid, string Rel)? result = null;

            void EnterSelected()
            {
                if (list.SelectedItem is not string name) return;
                try
                {
                    var entry = session.ListDirectory(cur)
                        .FirstOrDefault(x => x.IsFolder && x.Name == name);
                    if (entry != null && !string.IsNullOrEmpty(entry.Path))
                    {
                        nav.Push((cur, name));
                        cur = entry.Path;
                        Refresh();
                    }
                }
                catch { }
            }

            enterBtn.Click += (_, _) => EnterSelected();
            list.DoubleTapped += (_, _) => EnterSelected();
            upBtn.Click += (_, _) =>
            {
                if (nav.Count == 0) return;
                var top = nav.Pop();
                cur = top.Path;
                Refresh();
            };

            try
            {
                if (XamlRoot == null) return null;
                var cmd = await dlg.ShowAsync();
                if (cmd == ContentDialogResult.Primary)
                    result = (cur, Rel());
            }
            finally { session.Dispose(); }
            return result;
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开设备", ex.Message);
            return null;
        }
    }

    /// <summary>提供能加载目录的 MTP 设备目录浏览器（本地目录用 FolderPicker）。</summary>
    private async Task<(string Oid, string Rel)?> PickDeviceFolderAsync()
    {
        var dev = _device;
        if (dev == null) { ShowNotice(InfoBarSeverity.Warning, "请先选择设备", "请在上方“设备”中选择一个设备。"); return null; }
        if (dev.Kind == Models.DeviceKind.AndroidAdb)
            return await PickAdbFolderAsync(dev);
        if (dev.Kind != Models.DeviceKind.MtpDevice)
        {
            ShowNotice(InfoBarSeverity.Warning, "无法选择设备目录",
                "设备→本机 / 设备内方向需要 MTP 便携设备或 ADB 安卓设备。可移动磁盘请直接在“本机”侧操作。");
            return null;
        }

        var session = new MtpSession(dev.Id);
        try { session.Open(); }
        catch (Exception ex) { session.Dispose(); ShowNotice(InfoBarSeverity.Error, "无法打开设备", ex.Message); return null; }

        var nav = new Stack<(string Oid, string Name)>();
        string curOid = session.RootObjectId;
        string Rel() => nav.Count == 0 ? "" : string.Join("/", nav.Reverse().Select(x => x.Name));

        var list = new ListView
        {
            MinWidth = 420, MinHeight = 300,
            SelectionMode = ListViewSelectionMode.Single
        };
        var pathBox = new TextBlock
        {
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = GrayBrush()
        };

        void Refresh()
        {
            try
            {
                var names = session.ListDirectory(curOid)
                    .Where(x => x.IsFolder).Select(x => x.Name).ToList();
                list.ItemsSource = names;
                pathBox.Text = nav.Count == 0 ? "设备根目录 /" : "/" + Rel();
            }
            catch { list.ItemsSource = new List<string>(); pathBox.Text = "读取目录失败"; }
        }
        Refresh();

        var enterBtn = new Button { Content = "进入" };
        var upBtn = new Button { Content = "返回上级" };
        var dlg = new ContentDialog
        {
            Title = $"选择设备目录 · {dev.Name}",
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { pathBox, list, new StackPanel
                    { Orientation = Orientation.Horizontal, Spacing = 8, Children = { upBtn, enterBtn } } }
            },
            PrimaryButtonText = "选择此目录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        (string Oid, string Rel)? result = null;   // 仅在 Primary 时由外部解析

        void EnterSelected()
        {
            if (list.SelectedItem is not string name) return;
            try
            {
                var entry = session.ListDirectory(curOid)
                    .FirstOrDefault(x => x.IsFolder && x.Name == name);
                if (entry != null && !string.IsNullOrEmpty(entry.ObjectId))
                {
                    nav.Push((curOid, name));
                    curOid = entry.ObjectId;
                    Refresh();
                }
            }
            catch { }
        }

        enterBtn.Click += (_, _) => EnterSelected();
        list.DoubleTapped += (_, _) => EnterSelected();
        upBtn.Click += (_, _) =>
        {
            if (nav.Count == 0) return;
            var top = nav.Pop();
            curOid = top.Oid;
            Refresh();
        };

        try
        {
            if (XamlRoot == null) return null;
            var cmd = await dlg.ShowAsync();
            if (cmd == ContentDialogResult.Primary)
                result = (curOid, Rel());
        }
        finally
        {
            session.Dispose();
        }
        return result;
    }

    // ------------------------------------------------------------------
    // 添加文件
    // ------------------------------------------------------------------
    private async void OnPickFiles(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = CreateFilePicker();
            var files = await picker.PickMultipleFilesAsync();
            if (files == null) return;
            foreach (var f in files) AddFile(f.Path);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "选择文件失败", ex.Message);
        }
    }

    private async void OnPickFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = CreateFolderPicker();
            var folder = await picker.PickSingleFolderAsync();
            if (folder?.Path is string p && !string.IsNullOrEmpty(p)) AddFolder(p);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "选择文件夹失败", ex.Message);
        }
    }

    private static Msp.FileOpenPicker CreateFilePicker()
    {
        var picker = new Msp.FileOpenPicker(GetWindowId());
        picker.SuggestedStartLocation = Msp.PickerLocationId.Downloads;
        picker.FileTypeFilter.Add("*");
        return picker;
    }

    private static Msp.FolderPicker CreateFolderPicker()
    {
        var picker = new Msp.FolderPicker(GetWindowId());
        picker.SuggestedStartLocation = Msp.PickerLocationId.Downloads;
        return picker;
    }

    private static Microsoft.UI.WindowId GetWindowId()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
        return Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
    }

    private void AddFile(string path)
    {
        if (_items.ContainsKey(path)) return;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return;
            _items[path] = new TransferItem { SourceFile = path, RelativePath = fi.Name, Size = fi.Length };
            _rows.Add(new FileRow(_items[path]));
        }
        catch { }
        UpdateCount();
    }

    private void AddFolder(string root)
    {
        int added = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            }))
            {
                if (_items.ContainsKey(file)) continue;
                try
                {
                    var fi = new FileInfo(file);
                    _items[file] = new TransferItem
                    {
                        SourceFile = file,
                        RelativePath = Path.GetRelativePath(root, file),
                        Size = fi.Length
                    };
                    _rows.Add(new FileRow(_items[file]));
                    added++;
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "读取文件夹失败", ex.Message);
        }

        if (added == 0)
            ShowNotice(InfoBarSeverity.Informational, "没有可复制的文件", $"“{root}”中未找到文件。");
        UpdateCount();
    }

    // ------------------------------------------------------------------
    // 拖放
    // ------------------------------------------------------------------
    private void OnDropZoneDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "添加到传输列表";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void OnDropZoneDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        foreach (var item in items)
        {
            if (item is StorageFile f) AddFile(f.Path);
            else if (item is StorageFolder folder && folder.Path is string p && !string.IsNullOrEmpty(p))
                AddFolder(p);
        }
    }

    // ------------------------------------------------------------------
    // 开始 / 取消
    // ------------------------------------------------------------------
    private void OnClearList(object sender, RoutedEventArgs e)
    {
        if (_stats.IsRunning) return;
        _items.Clear();
        _rows.Clear();
        _stats.TotalBytes = 0;
        _stats.TotalItems = 0;
        UpdateCount();
    }

    private async void OnStartClick(object sender, RoutedEventArgs e)
    {
        List<TransferJobItem> jobs;
        try
        {
            jobs = BuildJobs();
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Warning, "无法构建传输任务", ex.Message);
            return;
        }
        if (jobs.Count == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "没有可传输的内容",
                "请先添加源文件/选择源目录，并选择目标目录。");
            return;
        }

        var direction = DirectionNeeded();
        _cts = new CancellationTokenSource();
        SetRunning(true);
        NoticeBar.IsOpen = false;

        try
        {
            await _engine.RunAsync(jobs, direction, _cts.Token);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "传输异常", ex.Message);
        }
        finally
        {
            SetRunning(false);
            _cts = null;
        }

        try
        {
            if (_stats.IsCancelled || _stats.FailedItems > 0)
                await ShowResultDialogAsync(false);
            else
                await ShowResultDialogAsync(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("TransferPage", ex, "显示结果弹窗失败");
        }
    }

    /// <summary>根据源/目标与设备类型，解析真正要交给引擎的方向。</summary>
    private TransferDirection DirectionNeeded()
    {
        if (_direction == TransferDirection.LocalToMtp)
        {
            if (_device?.Kind == Models.DeviceKind.RemovableDrive) return TransferDirection.LocalToLocal;
            if (_device?.Kind == Models.DeviceKind.AndroidAdb) return TransferDirection.LocalToAdb;
        }
        if (_direction == TransferDirection.MtpToLocal && _device?.Kind == Models.DeviceKind.AndroidAdb)
            return TransferDirection.AdbToLocal;
        if (_direction == TransferDirection.MtpToMtp && _device?.Kind == Models.DeviceKind.AndroidAdb)
            return TransferDirection.AdbToAdb;
        return _direction;
    }

    /// <summary>按当前方向构造引擎任务列表；不满足前置条件时抛异常提示。</summary>
    private List<TransferJobItem> BuildJobs() => DirectionNeeded() switch
    {
        TransferDirection.LocalToLocal => BuildLocalToLocal(),
        TransferDirection.LocalToAdb => BuildLocalToAdb(),
        TransferDirection.AdbToLocal => BuildAdbToLocal(),
        TransferDirection.AdbToAdb => BuildAdbToAdb(),
        TransferDirection.LocalToMtp => BuildLocalToMtp(),
        TransferDirection.MtpToLocal => BuildMtpToLocal(),
        _ => BuildMtpToMtp(),
    };

    private List<TransferJobItem> BuildLocalToLocal()
    {
        if (string.IsNullOrEmpty(_localTargetDir))
            throw new InvalidOperationException("请先在“源与目标”中选择目标本地目录。");
        if (_rows.Count == 0)
            throw new InvalidOperationException("请先在上方“添加文件”中添加要复制的文件或文件夹。");

        var jobs = new List<TransferJobItem>(_items.Count);
        foreach (var item in _items.Values)
        {
            string rel = item.RelativePath.TrimStart('\\', '/');
            jobs.Add(new TransferJobItem
            {
                SourceLocal = item.SourceFile,
                TargetLocal = Path.Combine(_localTargetDir, rel),
                TargetName = Path.GetFileName(item.SourceFile),
                Size = item.Size,
                IsFolder = false
            });
        }
        return jobs;
    }

    private List<TransferJobItem> BuildLocalToMtp()
    {
        if (_device == null)
            throw new InvalidOperationException("请先在左侧选择目标设备。");
        if (_rows.Count == 0)
            throw new InvalidOperationException("请先在上方“添加文件”中添加要复制的文件或文件夹。");

        var jobs = new List<TransferJobItem>(_items.Count);
        if (_device.Kind == Models.DeviceKind.RemovableDrive)
        {
            // 可移动磁盘：目标=设备根 + 相对路径
            foreach (var item in _items.Values)
            {
                string rel = item.RelativePath.TrimStart('\\', '/');
                jobs.Add(new TransferJobItem
                {
                    SourceLocal = item.SourceFile,
                    TargetLocal = Path.Combine(_device.RootPath ?? "", rel),
                    TargetName = Path.GetFileName(item.SourceFile),
                    Size = item.Size
                });
            }
            return jobs;
        }

        foreach (var item in _items.Values)
        {
            jobs.Add(new TransferJobItem
            {
                DeviceId = _device.Id,
                SourceLocal = item.SourceFile,
                TargetMtpParent = _mtpTargetRel,
                TargetName = item.FileName,
                Size = item.Size
            });
        }
        return jobs;
    }

    private List<TransferJobItem> BuildMtpToLocal()
    {
        var dev = _device;
        if (dev == null || dev.Kind != Models.DeviceKind.MtpDevice)
            throw new InvalidOperationException("设备→本机 需要 MTP 设备（手机/平板/MP3）。请在“设备”中选择 MTP 设备。");
        if (string.IsNullOrEmpty(_mtpSourceOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备源目录。");
        if (string.IsNullOrEmpty(_localTargetDir))
            throw new InvalidOperationException("请先在“源与目标”中选择目标本地目录。");

        var jobs = new List<TransferJobItem>();
        using var s = new MtpSession(dev.Id);
        s.Open();
        EnumerateMtpToLocal(s, dev.Id, _mtpSourceOid, "", _localTargetDir, jobs);
        return jobs;
    }

    private List<TransferJobItem> BuildMtpToMtp()
    {
        var dev = _device;
        if (dev == null || dev.Kind != Models.DeviceKind.MtpDevice)
            throw new InvalidOperationException("设备内 需要 MTP 设备（手机/平板/MP3）。请在“设备”中选择 MTP 设备。");
        if (string.IsNullOrEmpty(_mtpSourceOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备内源目录。");
        if (string.IsNullOrEmpty(_mtpTargetOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备内目标目录。");

        var jobs = new List<TransferJobItem>();
        using var s = new MtpSession(dev.Id);
        s.Open();
        foreach (var en in s.ListDirectory(_mtpSourceOid))
        {
            jobs.Add(new TransferJobItem
            {
                DeviceId = dev.Id,
                SourceMtpObjectId = en.ObjectId,
                Size = en.Size,
                TargetMtpParent = _mtpTargetOid,
                TargetName = en.Name,
                IsFolder = en.IsFolder
            });
        }
        return jobs;
    }

    private static void EnumerateMtpToLocal(MtpSession s, string deviceId, string oid, string rel, string localDest, List<TransferJobItem> jobs)
    {
        foreach (var en in s.ListDirectory(oid))
        {
            if (en.IsFolder)
                EnumerateMtpToLocal(s, deviceId, en.ObjectId, string.IsNullOrEmpty(rel) ? en.Name : rel + "/" + en.Name, localDest, jobs);
            else
                jobs.Add(new TransferJobItem
                {
                    DeviceId = deviceId,
                    SourceMtpObjectId = en.ObjectId,
                    Size = en.Size,
                    TargetLocal = Path.Combine(localDest, string.IsNullOrEmpty(rel) ? en.Name : rel + "/" + en.Name),
                    TargetName = en.Name,
                    IsFolder = false
                });
        }
    }

    // ---- ADB 任务构建：本机→设备 / 设备→本机 / 设备内 ----
    private List<TransferJobItem> BuildLocalToAdb()
    {
        var dev = _device;
        if (dev == null)
            throw new InvalidOperationException("请先选择目标设备。");
        if (dev.Kind != Models.DeviceKind.AndroidAdb)
            throw new InvalidOperationException("本机→设备 需要 ADB 安卓设备（手机开启 USB 调试，设置中保持 adb 可用）。");
        if (_rows.Count == 0)
            throw new InvalidOperationException("请先在上方“添加文件”中添加要复制的文件或文件夹。");
        if (string.IsNullOrEmpty(_mtpTargetOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备目标目录。");

        string basePath = _mtpTargetOid.TrimEnd('/');
        var jobs = new List<TransferJobItem>(_items.Count);
        foreach (var item in _items.Values)
        {
            jobs.Add(new TransferJobItem
            {
                DeviceId = dev.Id,
                SourceLocal = item.SourceFile,
                TargetAdbParent = basePath,
                TargetName = Path.GetFileName(item.SourceFile),
                Size = item.Size
            });
        }
        return jobs;
    }

    private List<TransferJobItem> BuildAdbToLocal()
    {
        var dev = _device;
        if (dev == null || dev.Kind != Models.DeviceKind.AndroidAdb)
            throw new InvalidOperationException("设备→本机 需要 ADB 安卓设备。请在“设备”中选择 ADB 设备。");
        if (string.IsNullOrEmpty(_mtpSourceOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备源目录。");
        if (string.IsNullOrEmpty(_localTargetDir))
            throw new InvalidOperationException("请先在“源与目标”中选择目标本地目录。");

        var jobs = new List<TransferJobItem>();
        using var s = new AdbSession(dev.Id);
        s.Open();
        EnumerateAdbToLocal(s, dev.Id, _mtpSourceOid.TrimEnd('/'), "", _localTargetDir, jobs);
        return jobs;
    }

    private List<TransferJobItem> BuildAdbToAdb()
    {
        var dev = _device;
        if (dev == null || dev.Kind != Models.DeviceKind.AndroidAdb)
            throw new InvalidOperationException("设备内 需要 ADB 安卓设备。请在“设备”中选择 ADB 设备。");
        if (string.IsNullOrEmpty(_mtpSourceOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备内源目录。");
        if (string.IsNullOrEmpty(_mtpTargetOid))
            throw new InvalidOperationException("请先在“源与目标”中选择设备内目标目录。");

        var jobs = new List<TransferJobItem>();
        using var s = new AdbSession(dev.Id);
        s.Open();
        foreach (var en in s.ListDirectory(_mtpSourceOid.TrimEnd('/')))
        {
            jobs.Add(new TransferJobItem
            {
                DeviceId = dev.Id,
                SourceAdbPath = en.Path,
                Size = en.Size,
                TargetAdbParent = _mtpTargetOid.TrimEnd('/'),
                TargetName = en.Name,
                IsFolder = en.IsFolder
            });
        }
        return jobs;
    }

    private static void EnumerateAdbToLocal(AdbSession s, string deviceId, string dir, string rel, string localDest, List<TransferJobItem> jobs)
    {
        foreach (var en in s.ListDirectory(dir))
        {
            if (en.IsFolder)
                EnumerateAdbToLocal(s, deviceId, en.Path, string.IsNullOrEmpty(rel) ? en.Name : rel + "/" + en.Name, localDest, jobs);
            else
                jobs.Add(new TransferJobItem
                {
                    DeviceId = deviceId,
                    SourceAdbPath = en.Path,
                    Size = en.Size,
                    TargetLocal = Path.Combine(localDest, string.IsNullOrEmpty(rel) ? en.Name : rel + "/" + en.Name),
                    TargetName = en.Name,
                    IsFolder = false
                });
        }
    }

    /// <summary>传输完成/取消后弹出结果报告（含成功率、耗时、速度峰值）。</summary>
    private async Task ShowResultDialogAsync(bool success)
    {
        var s = _stats;
        long avg = (long)(s.CopiedBytes / Math.Max(1e-6, s.Elapsed.TotalSeconds));

        var panel = new StackPanel { Spacing = 8, MinWidth = 320, MaxWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = s.IsCancelled
                ? $"传输被中断：已完成 {s.DoneItems} / {s.TotalItems} 项"
                : success
                    ? $"复制完成，共 {s.DoneItems} 个文件传输成功"
                    : "复制完成（存在失败项）",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var detail = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        AddResultLine(detail, "成功", $"{s.DoneItems} 项");
        AddResultLine(detail, "失败", $"{s.FailedItems} 项");
        AddResultLine(detail, "跳过", $"{s.SkippedItems} 项");
        AddResultLine(detail, "传输量", $"{DeviceInfo.FormatBytes(s.CopiedBytes)} / {DeviceInfo.FormatBytes(s.TotalBytes)}");
        AddResultLine(detail, "耗时", FormatDuration(s.Elapsed.TotalSeconds));
        AddResultLine(detail, "平均速度", $"{DeviceInfo.FormatBytes(avg)}/s");
        AddResultLine(detail, "速度峰值", $"{DeviceInfo.FormatBytes((long)s.PeakSpeed)}/s");
        panel.Children.Add(detail);

        if (XamlRoot == null) return;

        var dialog = new ContentDialog
        {
            Title = s.IsCancelled ? "传输已中断" : (success ? "传输完成" : "传输完成（有失败）"),
            Content = panel,
            CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }

    private static void AddResultLine(StackPanel panel, string key, string value)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80, GridUnitType.Auto) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var keyBlock = new TextBlock { Text = key, Foreground = GrayBrush(), VerticalAlignment = VerticalAlignment.Center };
        var valueBlock = new TextBlock { Text = value, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(keyBlock);
        grid.Children.Add(valueBlock);
        panel.Children.Add(grid);
    }

    private static SolidColorBrush? _grayBrush;
    private static SolidColorBrush GrayBrush()
    {
        _grayBrush ??= new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9C, 0xA5, 0xB4));
        return _grayBrush;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetRunning(bool running)
    {
        StartBtn.IsEnabled = !running;
        CancelBtn.IsEnabled = running;
        PickFilesBtn.IsEnabled = !running;
        PickFolderBtn.IsEnabled = !running;
        ClearBtn.IsEnabled = !running;
        DeviceCombo.IsEnabled = !running;
        RefreshDevicesBtn.IsEnabled = !running;
        if (running) { DropHint.Text = "正在复制…"; }
        else { DropHint.Text = "将文件或文件夹拖放到此处，或从左侧添加"; }
        UpdateStartEnabled();
    }

    // ------------------------------------------------------------------
    // 进度刷新（定时器，仅 UI 线程）
    // ------------------------------------------------------------------
    private void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        foreach (var row in _rows) row.Sync();

        var s = _stats;
        double speed = s.IsRunning ? s.ComputeSpeed() : 0;

        double progress = s.Progress;
        OverallProgress.Value = progress * 100;
        PercentText.Text = $"{progress * 100:0.0}%";
        SpeedText.Text = DeviceInfo.FormatBytes((long)speed) + "/s";
        PeakSpeedText.Text = DeviceInfo.FormatBytes((long)s.PeakSpeed) + "/s";

        string state = s.IsRunning ? "进行中" : "已停止";
        StatsText.Text = $"{state} · {s.DoneItems}/{s.TotalItems} 完成 · " +
                         $"{s.FailedItems} 失败 · {s.SkippedItems} 跳过 · " +
                         $"{DeviceInfo.FormatBytes(s.CopiedBytes)} / {DeviceInfo.FormatBytes(s.TotalBytes)}";

        if (s.IsRunning && s.CopiedBytes > 0)
        {
            double elapsed = (DateTime.UtcNow - s.StartTime).TotalSeconds;
            double rate = s.CopiedBytes / Math.Max(1e-6, elapsed);
            double remainSec = (s.TotalBytes - s.CopiedBytes) / Math.Max(1e-6, rate);
            EtaText.Text = $"剩余 {FormatDuration(remainSec)}";
        }
        else
        {
            EtaText.Text = "";
        }
    }

    private static string FormatDuration(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "--";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : ts.TotalMinutes >= 1
                ? $"{ts.Minutes}:{ts.Seconds:00}"
                : $"{ts.Seconds} 秒";
    }

    private void UpdateCount()
    {
        ItemCountText.Text = $"{_rows.Count} 个文件 · 共 {DeviceInfo.FormatBytes(_items.Values.Sum(i => i.Size))}";
        EmptyPanel.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStartEnabled();
    }

    private void UpdateStartEnabled()
    {
        if (_stats.IsRunning) { StartBtn.IsEnabled = false; return; }

        bool sourceReady = SourceFor(_direction).Kind switch
        {
            "localAdd" => _rows.Count > 0,
            _ => !string.IsNullOrEmpty(_mtpSourceOid),
        };

        bool targetReady = TargetFor(_direction).Kind switch
        {
            "localDir" => !string.IsNullOrEmpty(_localTargetDir),
            "device" => _direction == TransferDirection.LocalToMtp
                        ? true                                   // 设备根允许
                        : !string.IsNullOrEmpty(_mtpTargetOid),
            _ => false,
        };

        StartBtn.IsEnabled = sourceReady && targetReady;
    }

    private void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        NoticeBar.Severity = severity;
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }
}
