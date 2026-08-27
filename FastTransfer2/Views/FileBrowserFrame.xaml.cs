using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Providers;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace FastTransfer.Views;

/// <summary>本机双栏文件管理器（可作为多标签页内容承载）：每栏各自 地址栏/向上/后退/前进/刷新/书签/最近/粘贴，
/// 主区多选 ListView，右键动态配置菜单、底部状态栏、跨栏拖拽复制。
/// 全部操作用 System.IO 真实实现（\\?\ 长路径）；链接显示用 LinkClassifier 识别（符号链接/交接点/硬链接）。</summary>
public sealed partial class FileBrowserFrame : UserControl
{
    private readonly TextBox[] _addr = new TextBox[2];
    private readonly TextBox[] _filter = new TextBox[2];
    private readonly ListView[] _lst = new ListView[2];
    private readonly TextBlock[] _status = new TextBlock[2];
    private readonly ProgressRing[] _busy = new ProgressRing[2];
    /// <summary>每栏导航取消令牌源：新导航开始时取消前一次正在进行的 LoadDirectoryAsync。</summary>
    private readonly CancellationTokenSource[] _cts = new CancellationTokenSource[2];
    private readonly Button[] _book = new Button[2];
    private readonly Button[] _recent = new Button[2];

    /// <summary>每栏操作工具栏按钮引用，用于状态联动（选中才启用）。</summary>
    private sealed class ActionButtonSet { public Button Delete = null!; public Button Send = null!; public Button Zip = null!; public Button Unzip = null!; public Button Props = null!; public Button Export = null!; }
    private readonly ActionButtonSet[] _actionBtns = new ActionButtonSet[2];
    private readonly ObservableCollection<PaneItem>[] _items = new ObservableCollection<PaneItem>[2];
    // 过滤用：_fullItems 保存完整列表，_items 是绑定到 ListView 的可见列表
    private readonly List<PaneItem>[] _fullItems = new List<PaneItem>[2];
    private readonly string[] _cur = new string[2];
    private readonly List<string>[] _hist = new List<string>[2];
    private readonly int[] _cursor = new int[2];

    // 排序状态：每栏当前的排序列与方向
    private readonly string?[] _sortCol = new string?[2];
    private readonly bool[] _sortAsc = new bool[2];
    // 排序字段对应的所有 FontIcon（左右栏各 4 个），用于更新排序指示器
    private FontIcon?[][] _sortIcons = new FontIcon?[2][];

    // 是否显示隐藏文件（默认 false）
    private bool _showHidden;

    // 列宽拖拽状态：null = 未在拖拽
    private ColumnResizeState? _resizing;
    private sealed class ColumnResizeState
    {
        public int Pane;          // 0=左栏，1=右栏
        public int SplitIndex;   // 哪个分隔线（0=Name-Size之间，1=Size-Type之间，2=Type-Date之间）
        public double StartX;    // 起始指针位置
        public ColumnDefinition? LeftCol;  // 左侧列定义
        public ColumnDefinition? RightCol; // 右侧列定义（固定宽度列需要调整）
        public double StartLeftWidth;      // 起始宽度
        public double StartRightWidth;
    }

    // 双栏通道：null = 本机(System.IO)；App 到设备后置为对应 ITransferProvider（§设计文档 4.1 本机+设备 双栏）。
    private readonly ITransferProvider?[] _prov = new ITransferProvider?[2];
    private int _dragSrcPane = -1;   // 拖拽发起栏

    // 内部剪贴板（复制/剪切 → 粘贴 用），含 isCut 语义与来源栏（判断是否来自设备）
    private sealed class ClipState { public List<string> Paths = new(); public bool IsCut; public int SrcPane = -1; }
    private ClipState? _clip;

    // 右键命中的栏与条目（动态菜单通过 _activePane/_activeItem 解析上下文，不依赖菜单项 DataContext）
    private int _activePane;
    private PaneItem? _activeItem;

    // 侧栏数据（快速访问 / 收藏夹 / 最近使用 / 设备）
    private readonly ObservableCollection<SideItem> _quick = new();
    private readonly ObservableCollection<SideItem> _bookmarks = new();
    private readonly ObservableCollection<SideItem> _recents = new();
    private readonly ObservableCollection<SideItem> _devices = new();

    // 动态右键菜单（每个 ListView 一份，配置来自 MenuConfigService.Load("pane")，Opening 时重建）
    private readonly MenuFlyout[] _menu = new MenuFlyout[2];

    // 侧栏目标状态：点击快速访问/设备时优先落到“本机”那栏
    private int _sideTargetPane = 0;

    /// <summary>当前栏是否为设备通道（非本机 System.IO）。</summary>
    private bool IsRemote(int p) => p >= 0 && p < 2 && _prov[p] != null;

    /// <summary>当前活动目录名（左栏优先），供宿主 TabView 显示标签头。变更时触发 <see cref="TitleChanged"/>。</summary>
    public string FrameTitle { get; private set; } = "文件管理器";
    /// <summary>标签标题（当前目录名）变化事件。</summary>
    public event Action? TitleChanged;

    private bool _booted;               // 是否已完成首次导航（防止切换/重挂载时重置路径）
    private string? _pendingL, _pendingR; // 会话还原的待导航路径（在 Loaded 后才真正跳转）

    /// <summary>当前左右栏路径（供会话还原持久化）。</summary>
    public (string Left, string Right) CurrentPaths => (_cur[0], _cur[1]);

    /// <summary>会话还原：记录待导航路径。已初始化则立即跳转；未初始化则等 Loaded 统一处理，避免覆盖进度。</summary>
    public void RestorePaths(string left, string right)
    {
        _pendingL = NormalizePending(left);
        _pendingR = NormalizePending(right);
        if (_booted) ApplyPending();
    }

    private static string? NormalizePending(string? p)
        => string.IsNullOrWhiteSpace(p) ? null : p.Trim();

    private void ApplyPending()
    {
        bool first = true;
        if (!string.IsNullOrEmpty(_pendingL)) { NavigateTo(0, _pendingL); first = false; }
        if (!string.IsNullOrEmpty(_pendingR) && !string.Equals(_pendingR, _pendingL, StringComparison.Ordinal))
            NavigateTo(1, _pendingR);
        else if (first) NavigateTo(1, _cur[0]);
        _pendingL = _pendingR = null;
    }

    public FileBrowserFrame()
    {
        InitializeComponent();
        _addr[0] = AddrL; _addr[1] = AddrR;
        _filter[0] = FilterL; _filter[1] = FilterR;
        _lst[0] = ListL; _lst[1] = ListR;
        _status[0] = StatusL; _status[1] = StatusR;
        _busy[0] = BusyL; _busy[1] = BusyR;
        _cts[0] = new CancellationTokenSource(); _cts[1] = new CancellationTokenSource();
        _book[0] = BookmarkL; _book[1] = BookmarkR;
        _recent[0] = RecentL; _recent[1] = RecentR;

        // 绑定操作按钮集合用于状态联动
        _actionBtns[0] = new ActionButtonSet { Delete = DelL, Send = SendL, Zip = ZipL, Unzip = UnzipL, Props = PropsL, Export = ExportL };
        _actionBtns[1] = new ActionButtonSet { Delete = DelR, Send = SendR, Zip = ZipR, Unzip = UnzipR, Props = PropsR, Export = ExportR };

        // 初始禁用所有操作按钮（因为还没有选中项）
        foreach (var ab in _actionBtns)
        {
            ab.Delete.IsEnabled = false;
            ab.Send.IsEnabled = false;
            ab.Zip.IsEnabled = false;
            ab.Unzip.IsEnabled = false;
            ab.Props.IsEnabled = false;
            ab.Export.IsEnabled = false;
        }

        // 添加键盘快捷键：Ctrl+C/Ctrl+X/Ctrl+V/Delete/F2/Enter
        var accelC = new KeyboardAccelerator { Key = VirtualKey.C, Modifiers = VirtualKeyModifiers.Control };
        accelC.Invoked += (_, _) => { int p = GetCurrentPane(); CopyCut((null, p), isCut: false); };
        var accelX = new KeyboardAccelerator { Key = VirtualKey.X, Modifiers = VirtualKeyModifiers.Control };
        accelX.Invoked += (_, _) => { int p = GetCurrentPane(); CopyCut((null, p), isCut: true); };
        var accelV = new KeyboardAccelerator { Key = VirtualKey.V, Modifiers = VirtualKeyModifiers.Control };
        accelV.Invoked += (_, _) => { int p = GetCurrentPane(); Paste(p); };
        var accelDel = new KeyboardAccelerator { Key = VirtualKey.Delete };
        accelDel.Invoked += (_, _) => { int p = GetCurrentPane(); _ = DeleteAsync(p); };
        var accelF2 = new KeyboardAccelerator { Key = VirtualKey.F2 };
        accelF2.Invoked += (_, _) => { StartRenameOnSelected(); };
        var accelEnter = new KeyboardAccelerator { Key = VirtualKey.Enter };
        accelEnter.Invoked += (_, _) => { OpenSelectedItem(); };
        var accelSelectAll = new KeyboardAccelerator { Key = VirtualKey.A, Modifiers = VirtualKeyModifiers.Control };
        accelSelectAll.Invoked += (_, _) => { SelectAll(); };
        KeyboardAccelerators.Add(accelC);
        KeyboardAccelerators.Add(accelX);
        KeyboardAccelerators.Add(accelV);
        KeyboardAccelerators.Add(accelDel);
        KeyboardAccelerators.Add(accelF2);
        KeyboardAccelerators.Add(accelEnter);
        KeyboardAccelerators.Add(accelSelectAll);

        // 尊重"减少动效"设置：开启时移除列表入场过渡（Fluent 可访问性规范）。原生 EntranceThemeTransition
        // 由 XAML ItemContainerTransitions 提供；此处按需覆盖即可。
        bool reduceMotion = AppSettings.Current.ReduceMotion;
        for (int p = 0; p < 2; p++)
        {
            _items[p] = new ObservableCollection<PaneItem>();
            _fullItems[p] = new List<PaneItem>();
            _lst[p].ItemsSource = _items[p];
            if (reduceMotion) _lst[p].ItemContainerTransitions = null;
            int idx = p;
            _lst[p].SelectionChanged += (_, _) => { try { UpdateStatus(idx); } catch { } };
            _cur[p] = string.Empty;
            _hist[p] = new List<string>();
            _cursor[p] = -1;

            _menu[p] = new MenuFlyout();
            _lst[p].ContextFlyout = _menu[p];
            int cap = p;
            _menu[p].Opening += (_, _) =>
            {
                try { _activePane = cap; RebuildPaneMenu(_menu[cap]); }
                catch { /* 重建失败忽略 */ }
            };
            // ContainerContentChanging：新项可见时自动应用列宽
            _lst[p].ContainerContentChanging += (_, args) =>
            {
                if (args.InRecycleQueue) return;
                // 在 item 加载后异步应用宽度
                var item = args.ItemContainer as ListViewItem;
                if (item == null) return;
                double sw = cap == 0 ? CD_SizeL.ActualWidth : CD_SizeR.ActualWidth;
                double tw = cap == 0 ? CD_TypeL.ActualWidth : CD_TypeR.ActualWidth;
                double dw = cap == 0 ? CD_DateL.ActualWidth : CD_DateR.ActualWidth;
                if (sw <= 0) sw = 84; if (tw <= 0) tw = 110; if (dw <= 0) dw = 150;
                ApplyWidthsToContainer(item, sw, tw, dw);
            };
        }

        // 排序指示器引用（左右栏各 4 个 FontIcon，顺序固定：Name, Size, Type, Modified）
        _sortIcons[0] = new[] { SortIconNameL, SortIconSizeL, SortIconTypeL, SortIconDateL };
        _sortIcons[1] = new[] { SortIconNameR, SortIconSizeR, SortIconTypeR, SortIconDateR };
        _showHidden = false; // 默认不显示

        // 侧栏集合绑定
        QuickList.ItemsSource = _quick;
        BookmarksList.ItemsSource = _bookmarks;
        RecentList.ItemsSource = _recents;
        DeviceList.ItemsSource = _devices;
        DeviceService.Current.DevicesChanged += OnDevicesChanged;

        Loaded += (_, _) =>
        {
            try
            {
                BuildQuickAccess();
                LoadBookmarksRecents();
                _ = LoadDevicesSideAsync();

                if (_booted)
                {
                    // 重挂载/切换回来：只刷新当前路径，绝不重置为根目录
                    _ = RefreshPaneAsync(0);
                    if (!string.Equals(_cur[0], _cur[1], StringComparison.Ordinal)) _ = RefreshPaneAsync(1);
                    return;
                }
                _booted = true;

                if (_pendingL != null || _pendingR != null)
                {
                    ApplyPending();   // 会话还原：跳转保存在会话中的路径
                    return;
                }

                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(home)) home = @"C:\";
                var left = Path.Combine(home, "Desktop");
                var right = Path.Combine(home, "Documents");
                if (!Directory.Exists(RenameEngine.Pre(left))) left = home;
                if (!Directory.Exists(RenameEngine.Pre(right))) right = home;
                NavigateTo(0, left);
                if (!string.Equals(left, right, StringComparison.Ordinal)) NavigateTo(1, right);
                else NavigateTo(1, home);
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };
        Unloaded += (_, _) =>
        {
            try { DeviceService.Current.DevicesChanged -= OnDevicesChanged; }
            catch { }
        };
    }

    private void OnDevicesChanged() => DispatcherQueue.TryEnqueue(() => _ = RefreshDeviceSideAsync());

    #region 工具栏导航

    private void OnAddrKeyDown(object sender, KeyRoutedEventArgs e)
    {
        try
        {
            if (e.Key != VirtualKey.Enter) return;
            int p = PaneOf(sender);
            NavigateTo(p, _addr[p].Text.Trim());
            e.Handled = true;
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>过滤框文本变化：实时过滤当前目录显示，只保留名称包含关键词的文件。</summary>
    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            int p = PaneOf(sender);
            var filter = _filter[p].Text.Trim().ToLowerInvariant();
            // 重新应用过滤，_fullItems[p] 保存完整列表，_items[p] 显示过滤后结果
            ApplyFilter(p, filter);
        }
        catch { /* 过滤过程出错忽略，不影响主流程 */ }
    }

    private void OnUp(object sender, RoutedEventArgs e)
    {
        try
        {
            int p = PaneOf(sender);
            var parent = ParentOf(p, _cur[p]);
            if (string.IsNullOrEmpty(parent)) { ShowError("已到根目录。"); return; }
            NavigateTo(p, parent);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        try
        {
            int p = PaneOf(sender);
            if (_cursor[p] <= 0) return;
            _cursor[p]--;
            _ = LoadDirectoryAsync(p, _hist[p][_cursor[p]]);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnForward(object sender, RoutedEventArgs e)
    {
        try
        {
            int p = PaneOf(sender);
            if (_cursor[p] >= _hist[p].Count - 1) return;
            _cursor[p]++;
            _ = LoadDirectoryAsync(p, _hist[p][_cursor[p]]);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        try { _ = RefreshPaneAsync(PaneOf(sender)); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>任意栏发生路径导航后触发（供宿主 TabView 会话持久化）。</summary>
    public event Action? FramePathChanged;

    private void NavigateTo(int p, string dir)
    {
        dir = dir.Trim();
        // 远程路径不检查 Directory.Exists（用 Provider 实时）
        if (!IsRemote(p) && !Directory.Exists(RenameEngine.Pre(dir)))
        {
            ShowError($"目录不存在: {dir}");
            return;
        }
        var h = _hist[p];
        int keep = Math.Min(h.Count, _cursor[p] + 1);
        if (h.Count > keep) h.RemoveRange(keep, h.Count - keep);
        h.Add(dir);
        _cursor[p] = h.Count - 1;
        _sideTargetPane = p;
        _ = LoadDirectoryAsync(p, dir);
        FramePathChanged?.Invoke();
    }

    /// <summary>取父路径（本机用 Path.GetDirectoryName，远程用 / 分割）。</summary>
    private static string? ParentOf(int p, string cur)
    {
        cur = cur.TrimEnd('/', '\\');
        // 远程统一按 / 分割
        if (cur == "/" || cur.Length <= 3) return null;
        int i = cur.LastIndexOfAny(new[] { '/', '\\' });
        if (i <= 0) return "/";
        return cur[..i];
    }

    private async Task LoadDirectoryAsync(int p, string dir)
    {
        // 取消前一次正在进行的导航，允许新导航覆盖
        _cts[p].Cancel();
        _cts[p].Dispose();
        _cts[p] = new CancellationTokenSource();
        var token = _cts[p].Token;
        _busy[p].IsActive = true;
        try
        {
            if (token.IsCancellationRequested) return;
            List<FileEntry> entries;
            if (IsRemote(p))
            {
                var prov = _prov[p]!;
                var raw = await prov.ListDirectoryAsync(dir, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                entries = raw.ToList();
            }
            else
            {
                entries = await Task.Run(() => ListDir(dir, _showHidden), token);
            }
            token.ThrowIfCancellationRequested();
            _cur[p] = dir;
            UpdateFrameTitle(p);
            _addr[p].Text = dir;
            // 保存完整列表到 _fullItems 用于过滤，清空显示列表，然后应用当前过滤
            _fullItems[p].Clear();
            _fullItems[p].AddRange(entries.Select(e => new PaneItem(e)));
            var filter = _filter[p].Text.Trim().ToLowerInvariant();
            ApplyFilter(p, filter);
            UpdateStatus(p);
            try { DatabaseService.Current.TouchRecent(dir, null); } catch { /* 最近记录失败不致命 */ }
        }
        catch (OperationCanceledException)
        {
            // 被新导航取消，静默忽略（不显示错误）
            AppLog.Info("FileManager", $"导航被取消: {dir}");
        }
        catch (Exception ex)
        {
            AppLog.Error("FileManager", ex, $"加载目录失败: {dir}");
            ShowError($"无法读取 {dir}: {ex.Message}");
        }
        finally
        {
            _busy[p].IsActive = false;
        }
    }

    private async Task RefreshPaneAsync(int p) => await LoadDirectoryAsync(p, _cur[p]);

    private static string Pre(string path) => RenameEngine.Pre(path);

    /// <summary>本机真实列举（\\?\ 前缀 + 异步），目录与文件分离排序；并识别符号链接/交接点/硬链接。</summary>
    private static List<FileEntry> ListDir(string dir, bool showHidden = false)
    {
        var root = new DirectoryInfo(Pre(dir));
        var dirs = new List<FileEntry>();
        var files = new List<FileEntry>();
        foreach (var fsi in root.EnumerateFileSystemInfos())
        {
            try
            {
                if (fsi is DirectoryInfo di)
                {
                    bool hidden = di.Attributes.HasFlag(FileAttributes.Hidden);
                    if (!showHidden && hidden) continue;
                    dirs.Add(WithLink(new FileEntry
                    {
                        IsDirectory = true,
                        Name = di.Name,
                        Path = di.FullName.TrimStart('\\', '?'),
                        Modified = di.LastWriteTime,
                        IsHidden = hidden,
                        IsReadOnly = di.Attributes.HasFlag(FileAttributes.ReadOnly)
                    }));
                }
                else if (fsi is FileInfo fi)
                {
                    bool hidden = fi.Attributes.HasFlag(FileAttributes.Hidden);
                    if (!showHidden && hidden) continue;
                    files.Add(WithLink(new FileEntry
                    {
                        IsDirectory = false,
                        Name = fi.Name,
                        Path = fi.FullName.TrimStart('\\', '?'),
                        SizeBytes = fi.Length,
                        Modified = fi.LastWriteTime,
                        IsHidden = hidden,
                        IsReadOnly = fi.Attributes.HasFlag(FileAttributes.ReadOnly)
                    }));
                }
            }
            catch { /* 单个条目失败跳过 */ }
        }
        var list = dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Concat(files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return list;
    }

    /// <summary>用 LinkClassifier 识别链接并回填到条目（GetKind 对孤儿/无权限路径已安全返回 None）。</summary>
    private static FileEntry WithLink(FileEntry e)
    {
        try
        {
            var kind = LinkClassifier.GetKind(e.Path, out var target);
            if (kind != LinkKind.None)
            {
                e.Kind = kind;
                e.LinkTarget = target;
                e.IsLink = true;
            }
        }
        catch { /* 链接识别失败不阻断列举 */ }
        return e;
    }

    /// <summary>列表项 stagger 渐入由 ListView.ItemContainerTransitions(EntranceThemeTransition) 原生提供（GPU、自带级联、支持减少动效）。</summary>

    private void UpdateFrameTitle(int p)
    {
        if (p < 0 || p >= _cur.Length) return;
        var dir = _cur[p];
        var name = string.IsNullOrWhiteSpace(dir) ? "文件管理器" : dir.TrimEnd('/', '\\');
        int i = name.LastIndexOfAny(new[] { '/', '\\' });
        if (i >= 0) name = name[(i + 1)..];
        if (string.IsNullOrWhiteSpace(name)) name = dir.TrimEnd('/', '\\');
        if (!string.Equals(FrameTitle, name, StringComparison.Ordinal))
        {
            FrameTitle = name;
            TitleChanged?.Invoke();
        }
    }

    #endregion

    #region 侧栏（快速访问 / 收藏 / 最近 / 设备）

    private void BuildQuickAccess()
    {
        _quick.Clear();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var names = new (string Label, string Path)[]
        {
            ("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("下载", Path.Combine(profile, "Downloads")),
            ("图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("音乐", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
            ("视频", Path.Combine(profile, "Videos")),
            ("C盘", "C:\\")
        };
        foreach (var (label, p) in names)
        {
            if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(Pre(p))) continue;
            _quick.Add(new SideItem { Icon = "\uE8B7", Title = label, Subtitle = p, Path = p });
        }
    }

    private void LoadBookmarksRecents()
    {
        try
        {
            _bookmarks.Clear();
            foreach (var (path, name) in DatabaseService.Current.GetBookmarks())
                _bookmarks.Add(new SideItem
                {
                    Icon = "\uE8A4",
                    Title = string.IsNullOrWhiteSpace(name) ? path : name,
                    Subtitle = path, Path = path
                });
        }
        catch (Exception ex) { AppLog.Warn("FileManager", $"加载书签失败: {ex.Message}"); }

        try
        {
            _recents.Clear();
            foreach (var (path, _) in DatabaseService.Current.GetRecent(limit: 12))
                _recents.Add(new SideItem
                {
                    Icon = "\uE81C",
                    Title = path.TrimEnd('\\', '/'),
                    Subtitle = RecentSub(path), Path = path
                });
        }
        catch (Exception ex) { AppLog.Warn("FileManager", $"加载最近失败: {ex.Message}"); }
    }

    private static string RecentSub(string path)
    {
        var d = Directory.GetParent(path.TrimEnd('\\', '/'));
        return d?.FullName ?? "最近使用";
    }

    private async Task LoadDevicesSideAsync()
    {
        try { await DeviceService.Current.RefreshAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Error("FileManager", ex, "侧栏刷新设备失败"); }
        await RefreshDeviceSideAsync();
    }

    /// <summary>重建设备侧栏。必须在 UI 线程修改绑定集合；若调用线程非 UI 则自动投递到 UI 线程，杜绝 RPC_E_WRONG_THREAD。</summary>
    private Task RefreshDeviceSideAsync()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => _ = RefreshDeviceSideAsync());
            return Task.CompletedTask;
        }
        try
        {
            _devices.Clear();
            foreach (var d in DeviceService.Current.Devices)
            {
                string cap = d is { TotalBytes: > 0 } ? $"{d.FreeHuman} / {d.TotalHuman}" : "容量未知";
                _devices.Add(new SideItem
                {
                    Icon = d.Transport == DeviceTransport.Adb ? "\uE774" : "\uE8A5",
                    Title = d.DisplayName,
                    Subtitle = $"{d.TransportLabel} · {cap}",
                    Path = string.IsNullOrWhiteSpace(d.RootPath) ? "/" : d.RootPath,
                    IsDevice = true,
                    Device = d
                });
            }
        }
        catch (Exception ex) { AppLog.Error("FileManager", ex, "刷新设备侧栏失败"); }
        return Task.CompletedTask;
    }

    private void OnSideRefresh(object sender, RoutedEventArgs e)
    {
        try
        {
            BuildQuickAccess();
            LoadBookmarksRecents();
            _ = LoadDevicesSideAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnSideItemClick(object sender, ItemClickEventArgs e)
    {
        try
        {
            var clicked = e.ClickedItem;
            AppLog.Info("FileManager", $"侧栏点击: type={clicked?.GetType().Name}, value={clicked}");
            if (clicked is not SideItem si)
            {
                AppLog.Warn("FileManager", $"侧栏点击非 SideItem 对象: {clicked?.GetType().FullName ?? "null"}");
                return;
            }
            AppLog.Info("FileManager", $"侧栏点击: title={si.Title}, path={si.Path}, isDevice={si.IsDevice}");
            if (si.IsDevice)
            {
                if (si.Device == null) { AppLog.Warn("FileManager", "设备 SideItem 缺少 Device 对象"); return; }
                OpenDevice(_sideTargetPane, si.Device);
                return;
            }
            // 设备侧栏栏位：优先使用第一个本机栏
            int pane = IsRemote(_sideTargetPane) ? FirstLocalPane() : _sideTargetPane;
            if (pane < 0) pane = 0;
            _sideTargetPane = pane;
            // 路径为空时回退到主目录
            if (string.IsNullOrWhiteSpace(si.Path))
            {
                AppLog.Warn("FileManager", "侧栏路径为空，回退到主目录");
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home) && Directory.Exists(RenameEngine.Pre(home)))
                {
                    NavigateTo(pane, home);
                    return;
                }
                NavigateTo(pane, @"C:\");
                return;
            }
            // 路径不存在时回退到用户主目录
            if (!IsRemote(pane) && !Directory.Exists(RenameEngine.Pre(si.Path)))
            {
                AppLog.Warn("FileManager", $"侧栏路径不存在，回退到主目录: {si.Path}");
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home) && Directory.Exists(RenameEngine.Pre(home)))
                {
                    NavigateTo(pane, home);
                    return;
                }
                // 主目录也不存在则回退到 C:\
                NavigateTo(pane, @"C:\");
                return;
            }
            NavigateTo(pane, si.Path);
        }
        catch (Exception ex)
        {
            AppLog.Error("FileManager", ex, $"侧栏点击失败: {(e.ClickedItem as SideItem)?.Path}");
            ShowError(ex.Message);
        }
    }

    private int FirstLocalPane() => IsRemote(0) ? (IsRemote(1) ? -1 : 1) : 0;

    /// <summary>在指定栏挂接到某设备通道并浏览其根目录。换 Provider 不改引擎、不改 UI 逻辑（§2.1 Provider 抽象）。</summary>
    private void OpenDevice(int pane, Device device)
    {
        try
        {
            if (pane < 0) return;
            string root = string.IsNullOrWhiteSpace(device.RootPath) ? "/" : device.RootPath.TrimEnd('/');
            _prov[pane] = device.Transport switch
            {
                DeviceTransport.Mtp => WpdProvider.Instance,
                DeviceTransport.Adb => string.IsNullOrWhiteSpace(device.Serial) ? new AdbProvider() : new AdbProvider(device.Serial),
                _ => null
            };
            _sideTargetPane = pane;
            NavigateTo(pane, root);
        }
        catch (Exception ex) { ShowError($"打开设备失败: {ex.Message}"); }
    }

    private void OnRemoveBookmarkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is not SideItem si) return;
            DatabaseService.Current.RemoveBookmark(si.Path);
            _bookmarks.Remove(si);
            SetBanner(InfoBarSeverity.Success, "书签已删除", si.Title);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion

    #region 书签 / 最近

    private void OnBookmarkMenu(object sender, RoutedEventArgs e)
    {
        try
        {
            int p = PaneOf(sender);
            if (sender is not FrameworkElement anchor) return;
            var m = new MenuFlyout();
            var bm = DatabaseService.Current.GetBookmarks();
            if (bm.Count == 0)
            {
                m.Items.Add(new MenuFlyoutItem { Text = "（暂无书签：右键“设为书签”）", IsEnabled = false });
            }
            foreach (var (path, name) in bm)
            {
                var it = new MenuFlyoutItem { Text = string.IsNullOrWhiteSpace(name) ? path : name, Tag = path };
                it.Click += (_, _) => { try { NavigateTo(p, it.Tag?.ToString() ?? ""); } catch (Exception ex) { ShowError(ex.Message); } };
                m.Items.Add(it);
            }
            m.ShowAt(anchor);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnRecentMenu(object sender, RoutedEventArgs e)
    {
        try
        {
            int p = PaneOf(sender);
            if (sender is not FrameworkElement anchor) return;
            var m = new MenuFlyout();
            var rec = DatabaseService.Current.GetRecent(limit: 20);
            if (rec.Count == 0)
            {
                m.Items.Add(new MenuFlyoutItem { Text = "（暂无最近使用）", IsEnabled = false });
            }
            foreach (var (path, _) in rec)
            {
                var it = new MenuFlyoutItem { Text = path, Tag = path };
                it.Click += (_, _) => { try { NavigateTo(p, it.Tag?.ToString() ?? ""); } catch (Exception ex) { ShowError(ex.Message); } };
                m.Items.Add(it);
            }
            m.ShowAt(anchor);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion

    #region 导出与分析

    private enum ExportFormat { Csv, Json, Md, Xlsx }

    private static ExportRow ToExportRow(PaneItem it) => new()
    {
        Name = it.Name,
        Path = it.FullPath,
        IsDirectory = it.IsDirectory,
        Size = it.IsDirectory ? 0 : it.SizeBytes,
        Modified = it.Entry.Modified
    };

    private (List<ExportRow> Rows, int Pane) BuildExportRows(object sender)
    {
        var (item, pane) = Resolve(sender);
        if (pane < 0) return (new List<ExportRow>(), -1);
        var rows = new List<ExportRow>();
        if (item != null && _lst[pane].SelectedItems.Count > 0)
        {
            foreach (var x in _lst[pane].SelectedItems)
                if (x is PaneItem p) rows.Add(ToExportRow(p));
        }
        else
        {
            foreach (var x in _items[pane]) rows.Add(ToExportRow(x));
        }
        return (rows, pane);
    }

    private static string ExportFileType(ExportFormat fmt) => fmt switch
    {
        ExportFormat.Csv => ".csv",
        ExportFormat.Json => ".json",
        ExportFormat.Md => ".md",
        _ => ".xlsx"
    };

    private static string ExportTypeLabel(ExportFormat fmt) => fmt switch
    {
        ExportFormat.Csv => "CSV (UTF-8 BOM)",
        ExportFormat.Json => "JSON",
        ExportFormat.Md => "Markdown",
        _ => "带筛选的 Excel (.xlsx)"
    };

    private void OnExportListClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (rows, pane) = BuildExportRows(sender);
            if (pane < 0) return;
            if (rows.Count == 0) { ShowError("当前没有可导出的条目。"); return; }
            _ = PickAndExportAsync(pane, rows, rows[0].IsDirectory ? "文件夹列表" : "文件列表", ExportFormat.Xlsx);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnExportTreeCsvClick(object sender, RoutedEventArgs e) => _ = ExportTreeAsync(sender, ExportFormat.Csv, "文件树");
    private void OnExportTreeJsonClick(object sender, RoutedEventArgs e) => _ = ExportTreeAsync(sender, ExportFormat.Json, "文件树");
    private void OnExportTreeMdClick(object sender, RoutedEventArgs e) => _ = ExportTreeAsync(sender, ExportFormat.Md, "文件树");
    private void OnExportTreeXlsxClick(object sender, RoutedEventArgs e) => _ = ExportTreeAsync(sender, ExportFormat.Xlsx, "文件树");

    private async Task ExportTreeAsync(object sender, ExportFormat fmt, string defaultName)
    {
        try
        {
            var (_, pane) = Resolve(sender);
            if (pane < 0) return;
            string root = _cur[pane];
            _busy[pane].IsActive = true;
            var rows = await Task.Run(() =>
            {
                var list = new List<ExportRow>();
                CollectTree(root, list, 0);
                return list;
            });
            _busy[pane].IsActive = false;
            await PickAndExportAsync(pane, rows, defaultName, fmt);
        }
        catch (Exception ex) { _busy[0].IsActive = false; _busy[1].IsActive = false; ShowError(ex.Message); }
    }

    private static void CollectTree(string dir, List<ExportRow> outRows, int depth)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Pre(dir)))
            {
                var fi = new FileInfo(Pre(f));
                outRows.Add(new ExportRow
                {
                    Name = fi.Name, Path = fi.FullName.TrimStart('\\', '?'), IsDirectory = false,
                    Size = fi.Length, Modified = fi.LastWriteTime
                });
            }
            foreach (var d in Directory.EnumerateDirectories(Pre(dir)))
            {
                var di = new DirectoryInfo(Pre(d));
                outRows.Add(new ExportRow
                {
                    Name = di.Name, Path = di.FullName.TrimStart('\\', '?'), IsDirectory = true,
                    Size = 0, Modified = di.LastWriteTime
                });
                CollectTree(d, outRows, depth + 1);
            }
        }
        catch { /* 权限不足的子树跳过 */ }
    }

    private static void InitSavePicker(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    private async Task PickAndExportAsync(int pane, List<ExportRow> rows, string defaultName, ExportFormat fmt)
    {
        if (rows.Count == 0) { ShowError("没有可导出的数据。"); return; }
        var save = new Windows.Storage.Pickers.FileSavePicker();
        save.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
        save.SuggestedFileName = defaultName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        save.DefaultFileExtension = ExportFileType(fmt);
        save.FileTypeChoices.Add(ExportTypeLabel(fmt), new List<string> { ExportFileType(fmt) });
        try { InitSavePicker(save); }
        catch (Exception ex) { ShowError("文件选择器初始化失败: " + ex.Message); return; }
        var file = await save.PickSaveFileAsync();
        if (file == null) return;
        _busy[pane].IsActive = true;
        try
        {
            await Task.Run(() =>
            {
                switch (fmt)
                {
                    case ExportFormat.Csv: ExportService.WriteCsv(file.Path, rows); break;
                    case ExportFormat.Json: ExportService.WriteJson(file.Path, rows); break;
                    case ExportFormat.Md: ExportService.WriteMarkdown(file.Path, rows); break;
                    case ExportFormat.Xlsx: ExportService.WriteXlsx(file.Path, rows); break;
                }
            });
            AppLog.Info("FileManager", $"导出 {fmt}：{rows.Count} 项 → {file.Path}");
            SetBanner(InfoBarSeverity.Success, "导出完成", $"已导出 {rows.Count} 项（{FileEntry.HumanizeBytes(rows.Sum(r => r.Size))}）。");
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.Path}\"") { UseShellExecute = true }); }
            catch { }
        }
        catch (Exception ex) { ShowError("导出失败: " + ex.Message); }
        finally { _busy[pane].IsActive = false; }
    }

    private void OnExportAnalysisClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (_, pane) = Resolve(sender);
            if (pane < 0) return;
            _busy[pane].IsActive = true;
            _ = Task.Run(() =>
            {
                // 复用 search_index 数据，不重复扫描
                var rows = DatabaseService.Current.QueryIndex(null, 5000);
                return rows.Select(r => (r.Path, r.Size)).ToList();
            }).ContinueWith(t =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    _busy[pane].IsActive = false;
                    if (t.IsFaulted) { ShowError("分析失败: " + t.Exception?.GetBaseException().Message); return; }
                    try
                    {
                        var list = t.Result;
                        if (list.Count == 0) { ShowError("数据库暂无索引数据，请先在“全局搜索”页建立索引。"); return; }
                        var byTop = ExportService.AggregateByTopDir(list);
                        var byType = ExportService.AggregateByType(list);
                        _ = PickAnalysisAsync(pane, list, byTop, byType);
                    }
                    catch (Exception ex) { ShowError("分析失败: " + ex.Message); }
                });
            }, TaskScheduler.Default);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task PickAnalysisAsync(int pane, List<(string Path, long Size)> all,
        List<(string Key, long Count, long Bytes)> byTop, List<(string Key, long Count, long Bytes)> byType)
    {
        if (all.Count == 0) return;
        var save = new Windows.Storage.Pickers.FileSavePicker();
        save.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
        save.SuggestedFileName = "存储分析_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        save.DefaultFileExtension = ".xlsx";
        save.FileTypeChoices.Add("存储分析 Excel (.xlsx)", new List<string> { ".xlsx" });
        try { InitSavePicker(save); }
        catch (Exception ex) { ShowError("文件选择器初始化失败: " + ex.Message); return; }
        var file = await save.PickSaveFileAsync();
        if (file == null) return;
        _busy[pane].IsActive = true;
        try
        {
            var exportRows = all.Select(x => new ExportRow
            {
                Name = System.IO.Path.GetFileName(x.Path),
                Path = x.Path, IsDirectory = false, Size = x.Size
            }).ToList();
            await Task.Run(() => ExportService.WriteAnalysisXlsx(file.Path, exportRows, byTop, byType));
            AppLog.Info("FileManager", $"导出存储分析 → {file.Path}");
            SetBanner(InfoBarSeverity.Success, "分析完成",
                $"共 {all.Count} 项 / {FileEntry.HumanizeBytes(all.Sum(x => x.Size))}。Excel 含原数据 + 按类型/目录汇总 + 柱状图。");
            try { Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true }); }
            catch { }
        }
        catch (Exception ex) { ShowError("导出分析失败: " + ex.Message); }
        finally { _busy[pane].IsActive = false; }
    }

    #endregion

    #region 右键菜单（动态构建，配置来自 MenuConfigService）

    /// <summary>解析右键命中的条目与所在栏，并按需把选中集调整为“仅该条目”。动态菜单项无 DataContext，回退到 _activeItem。</summary>
    private (PaneItem? Item, int Pane) Resolve(object sender)
    {
        var item = (sender as FrameworkElement)?.DataContext as PaneItem;
        if (item == null) item = _activeItem;
        int pane = -1;
        if (item != null)
        {
            pane = PaneOf(item);
            if (pane >= 0)
            {
                _activePane = pane;
                // 该条目已在选中集 → 作用整个选中集；否则选中它一个
                if (!_lst[pane].SelectedItems.Contains(item))
                {
                    _lst[pane].SelectedItems.Clear();
                    _lst[pane].SelectedItems.Add(item);
                }
            }
        }
        if (pane < 0) pane = _activePane;
        return (item, pane);
    }

    /// <summary>按 MenuConfigService.Load("pane") 整体重建一个右键菜单（分隔线/子菜单/普通项 → Command 分发）。</summary>
    private void RebuildPaneMenu(MenuFlyout m)
    {
        try
        {
            m.Items.Clear();
            var ctx = _activeItem;
            foreach (var cfg in MenuConfigService.Current.Load("pane"))
            {
                if (!cfg.Enabled) continue;
                if (cfg.Kind == "separator") { m.Items.Add(new MenuFlyoutSeparator()); continue; }
                if (cfg.Kind == "submenu")
                {
                    var sub = new MenuFlyoutSubItem { Text = cfg.Label, Icon = MakeIcon(cfg.Icon) };
                    PopulateSubmenu(sub, cfg);
                    m.Items.Add(sub);
                    continue;
                }
                var it = new MenuFlyoutItem { Text = cfg.Label, Icon = MakeIcon(cfg.Icon), DataContext = ctx };
                var cmd = cfg.Command;
                it.Click += (_, __) => DispatchMenuCommand(cmd, it);
                m.Items.Add(it);
            }
        }
        catch (Exception ex) { AppLog.Warn("FileManager", $"构建右键菜单失败: {ex.Message}"); }
    }

    /// <summary>为“导出”聚合子菜单填充其命令项（文件树子菜单含多种格式）。</summary>
    private void PopulateSubmenu(MenuFlyoutSubItem sub, MenuCommandConfig cfg)
    {
        if (cfg.Id != "pane.outexport") return;
        var ctx = _activeItem;
        sub.Items.Add(NewMenuItem("文件/文件夹列表", OnExportListClick, ctx));
        var tree = new MenuFlyoutSubItem { Text = "文件树(递归)" };
        tree.Items.Add(NewMenuItem("CSV (UTF-8 BOM)", OnExportTreeCsvClick, ctx));
        tree.Items.Add(NewMenuItem("带筛选的 Excel (.xlsx)", OnExportTreeXlsxClick, ctx));
        tree.Items.Add(NewMenuItem("JSON", OnExportTreeJsonClick, ctx));
        tree.Items.Add(NewMenuItem("Markdown", OnExportTreeMdClick, ctx));
        sub.Items.Add(tree);
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(NewMenuItem("存储分析(可视化 Excel + 图表)", OnExportAnalysisClick, ctx));
    }

    private static MenuFlyoutItem NewMenuItem(string text, RoutedEventHandler handler, PaneItem? ctx)
    {
        var it = new MenuFlyoutItem { Text = text, DataContext = ctx };
        it.Click += handler;
        return it;
    }

    private static IconElement? MakeIcon(string glyph)
    {
        if (string.IsNullOrWhiteSpace(glyph)) return null;
        try { return new FontIcon { Glyph = glyph }; }
        catch { return null; }
    }

    /// <summary>把动态菜单项的 Command 分发给对应处理函数。</summary>
    private void DispatchMenuCommand(string command, object sender)
    {
        try
        {
            switch (command)
            {
                case "open": Open(Resolve(sender)); break;
                case "open_system": OpenInSystem(Resolve(sender)); break;
                case "copy": CopyCut(Resolve(sender), isCut: false); break;
                case "cut": CopyCut(Resolve(sender), isCut: true); break;
                case "paste": Paste(Resolve(sender).Pane); break;
                case "delete": _ = DeleteAsync(Resolve(sender).Pane); break;
                case "send_other": DoSendToOther(Resolve(sender).Pane); break;
                case "compress": DoCompress(Resolve(sender).Pane); break;
                case "extract": DoExtract(Resolve(sender).Pane); break;
                case "set_workflow_source": OnSetWorkflowSourceClick(sender, null!); break;
                case "rename": BeginInlineRename(Resolve(sender)); break;
                case "new_folder": _ = NewFolderAsync(Resolve(sender).Pane); break;
                case "new_file": _ = NewFileAsync(Resolve(sender).Pane); break;
                case "bookmark": BookmarkCurrent(Resolve(sender).Pane); break;
                case "refresh": { var (_, p) = Resolve(sender); if (p >= 0) _ = RefreshPaneAsync(p); break; }
                case "properties": _ = PropertiesAsync(Resolve(sender)); break;
                case "copy_path": CopyPathToClipboard(Resolve(sender)); break;
                case "copy_name": CopyNameToClipboard(Resolve(sender)); break;
                case "open_new_tab": OpenInNewTab(Resolve(sender)); break;
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => Open(Resolve(sender));
    private void OnRefreshMenuClick(object sender, RoutedEventArgs e)
    {
        try { var (_, p) = Resolve(sender); if (p >= 0) _ = RefreshPaneAsync(p); }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private void OnCopyClick(object sender, RoutedEventArgs e) => CopyCut(Resolve(sender), isCut: false);
    private void OnCutClick(object sender, RoutedEventArgs e) => CopyCut(Resolve(sender), isCut: true);
    private void OnPasteClick(object sender, RoutedEventArgs e) => Paste(Resolve(sender).Pane);
    private void OnDeleteClick(object sender, RoutedEventArgs e) => _ = DeleteAsync(Resolve(sender).Pane);
    private void OnRenameClick(object sender, RoutedEventArgs e) => BeginInlineRename(Resolve(sender));
    private void OnNewFolderClick(object sender, RoutedEventArgs e) => _ = NewFolderAsync(Resolve(sender).Pane);
    private void OnBookmarkCurrentClick(object sender, RoutedEventArgs e) => BookmarkCurrent(Resolve(sender).Pane);
    private void OnOpenInSystemClick(object sender, RoutedEventArgs e) => OpenInSystem(Resolve(sender));
    private void OnPropertiesClick(object sender, RoutedEventArgs e) => _ = PropertiesAsync(Resolve(sender));
    private void OnSendToOtherClick(object sender, RoutedEventArgs e) => OnSendToOther(sender, e);
    private void OnCompressClick(object sender, RoutedEventArgs e) => OnCompress(sender, e);
    private void OnExtractClick(object sender, RoutedEventArgs e) => OnExtract(sender, e);

    /// <summary>工具栏“粘贴到此处”按钮：解析所属栏后粘贴剪贴板内容。</summary>
    private void OnPaste(object sender, RoutedEventArgs e)
    {
        try { Paste(PaneOf(sender)); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    // ---- 工具栏操作行（§4.1）：新建/删除/发送/压缩/解压/属性/导出 ----

    private void OnNewFolder(object sender, RoutedEventArgs e) => _ = NewFolderAsync(PaneOf(sender));
    private void OnDelete(object sender, RoutedEventArgs e) => _ = DeleteAsync(PaneOf(sender));
    private void OnProperties(object sender, RoutedEventArgs e) => _ = PropertiesAsync(Resolve(sender));

    /// <summary>工具栏“导出”按钮：对当前栏整列表发起保存（选中优先，否则整目录）。</summary>
    private void OnExportBarClick(object sender, RoutedEventArgs e)
    {
        try
        {
            int pane = PaneOf(sender);
            if (pane < 0) return;
            var items = _lst[pane].SelectedItems.Count > 0
                ? _lst[pane].SelectedItems.OfType<PaneItem>().Select(ToExportRow).ToList()
                : _items[pane].Select(ToExportRow).ToList();
            if (items.Count == 0) { ShowError("当前没有可导出的条目。"); return; }
            _ = PickAndExportAsync(pane, items, "文件列表", ExportFormat.Xlsx);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>把选中项复制到“另一栏”（跨通道走 Provider 统一流）。</summary>
    private void OnSendToOther(object sender, RoutedEventArgs e)
    {
        try { DoSendToOther(PaneOf(sender)); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void DoSendToOther(int pane)
    {
        if (pane < 0) return;
        int other = pane == 0 ? 1 : 0;
        var sel = SelectedPaths(pane);
        if (sel.Count == 0) { ShowError("未选择任何项目。"); return; }
        _ = TransferIntoAsync(other, sel, isCut: false, srcPane: pane);
    }

    /// <summary>压缩选中项（文件+目录递归）为 ZIP 到当前栏。</summary>
    private void OnCompress(object sender, RoutedEventArgs e)
    {
        try { DoCompress(PaneOf(sender)); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void DoCompress(int pane)
    {
        if (pane < 0) return;
        var paths = SelectedItems(pane).OfType<PaneItem>()
            .Where(x => x.FullPath != _cur[pane]).Select(x => x.FullPath).ToList();
        if (paths.Count == 0) { ShowError("未选择任何项目。"); return; }
        string zip = UniqueTarget(Path.Combine(_cur[pane],
            $"{DateTime.Now:yyyyMMdd_HHmmss}_压缩包.zip"));
        _busy[pane].IsActive = true;
        _ = Task.Run(() =>
        {
            using var fs = new FileStream(Pre(zip), FileMode.CreateNew);
            using var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
            foreach (var p in paths)
                AddToZip(za, p, LastSegment(p));
        }).ContinueWith(t =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _busy[pane].IsActive = false;
                if (t.IsFaulted) { ShowError("压缩失败: " + t.Exception?.GetBaseException().Message); return; }
                AppLog.Info("FileManager", $"压缩 {paths.Count} 项 → {zip}");
                _ = RefreshPaneAsync(pane);
                SetBanner(InfoBarSeverity.Success, "压缩完成", $"已压缩 {paths.Count} 项 → {zip}");
            });
        }, TaskScheduler.Default);
    }

    /// <summary>解压选中的 ZIP 到当前栏同名目录。</summary>
    private void OnExtract(object sender, RoutedEventArgs e)
    {
        try { DoExtract(PaneOf(sender)); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void DoExtract(int pane)
    {
        if (pane < 0) return;
        var zip = SelectedItems(pane).OfType<PaneItem>()
            .FirstOrDefault(x => !x.IsDirectory &&
                                 string.Equals(Path.GetExtension(x.FullPath), ".zip",
                                     StringComparison.OrdinalIgnoreCase));
        if (zip is null) { ShowError("当前未选中 ZIP 文件。"); return; }
        string dest = UniqueTarget(Path.Combine(_cur[pane],
            Path.GetFileNameWithoutExtension(zip.FullPath)));
        _busy[pane].IsActive = true;
        _ = Task.Run(() =>
        {
            Directory.CreateDirectory(Pre(dest));
            using var za = ZipFile.OpenRead(Pre(zip.FullPath));
            foreach (var ent in za.Entries)
                ExtractZipEntry(za, ent, dest);
        }).ContinueWith(t =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _busy[pane].IsActive = false;
                if (t.IsFaulted) { ShowError("解压失败: " + t.Exception?.GetBaseException().Message); return; }
                AppLog.Info("FileManager", $"解压 {zip.FullPath} → {dest}");
                _ = RefreshPaneAsync(pane);
                SetBanner(InfoBarSeverity.Success, "解压完成", zlibName(zip.FullPath) + " 已解压到当前目录。");
            });
        }, TaskScheduler.Default);
    }

    private static string zlibName(string p) => Path.GetFileName(p);

    /// <summary>递归把本地路径加入 zip 归档（相对前缀 archiveRoot）。</summary>
    private static void AddToZip(ZipArchive za, string path, string entryName)
    {
        if (Directory.Exists(Pre(path)))
        {
            foreach (var fs in new DirectoryInfo(Pre(path)).EnumerateFiles())
                _ = za.CreateEntryFromFile(Pre(fs.FullName),
                    (entryName.TrimEnd('/') + "/" + fs.Name).TrimStart('/'));
            foreach (var ds in new DirectoryInfo(Pre(path)).EnumerateDirectories())
                AddToZip(za, ds.FullName.TrimStart('\\', '?'), entryName.TrimEnd('/') + "/" + ds.Name);
        }
        else if (File.Exists(Pre(path)))
        {
            _ = za.CreateEntryFromFile(Pre(path), entryName.TrimStart('/'));
        }
    }

    /// <summary>安全解压单个 zip 条目（防路径穿越，冲突自动改名）。</summary>
    private static void ExtractZipEntry(ZipArchive za, ZipArchiveEntry ent, string dest)
    {
        string full = Path.Combine(dest, ent.FullName.Replace('/', Path.DirectorySeparatorChar));
        string root = new DirectoryInfo(dest).FullName;
        string target = new DirectoryInfo(full).FullName;
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"非法条目路径: {ent.FullName}");
        if (ent.FullName.EndsWith("/") || ent.FullName.EndsWith("\\"))
        {
            Directory.CreateDirectory(Pre(full));
            return;
        }
        Directory.CreateDirectory(Pre(Path.GetDirectoryName(full)!));
        using var es = ent.Open();
        using var fs = new FileStream(Pre(UniqueFile(full)), FileMode.CreateNew, FileAccess.Write);
        es.CopyTo(fs);
    }

    private static string UniqueFile(string full)
    {
        if (!File.Exists(Pre(full))) return full;
        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(full);
        string ext = Path.GetExtension(full);
        int k = 1;
        while (File.Exists(Pre(Path.Combine(dir, $"{stem} - {k}{ext}")))) k++;
        return Path.Combine(dir, $"{stem} - {k}{ext}");
    }

    /// <summary>右键“设为工作流源目录”：把当前栏目录传给工作流页并提示（宿主为 UserControl，不直接跳页）。</summary>
    private void OnSetWorkflowSourceClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var (item, pane) = Resolve(sender);
            if (pane < 0) return;
            string dir = item is { IsDirectory: true } ? item.FullPath : _cur[pane];
            WorkflowPage.PendingSourceDir = dir;
            SetBanner(InfoBarSeverity.Informational, "设为工作流源目录", dir);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Open((PaneItem? item, int pane) ctx)
    {
        try
        {
            var (item, pane) = ctx;
            if (item is null || pane < 0) return;
            if (item.IsDirectory) { NavigateTo(pane, item.FullPath); return; }
            if (IsRemote(pane)) { _ = OpenRemoteAsync(pane, item); return; }
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            AppLog.Info("FileManager", $"以默认程序打开 {item.FullPath}");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>设备文件：拉到本机临时目录后以默认程序打开（只读浏览，不落业务目录）。</summary>
    private async Task OpenRemoteAsync(int pane, PaneItem item)
    {
        try
        {
            var tmp = Path.Combine(AppPaths.TempDir, "open_" + Guid.NewGuid().ToString("N") + "_" + RenameEngine.Sanitize(item.Name));
            _busy[pane].IsActive = true;
            await Task.Run(async () =>
            {
                var prov = _prov[pane]!;
                using var rs = await prov.OpenReadAsync(item.FullPath, 0, CancellationToken.None).ConfigureAwait(false);
                using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
                await ChunkPump.CopyAsync(rs, fs, null, CancellationToken.None).ConfigureAwait(false);
            });
            _busy[pane].IsActive = false;
            try { Process.Start(new ProcessStartInfo(tmp) { UseShellExecute = true }); }
            catch (Exception ex) { ShowError($"已下载 {item.Name}，但打开失败: {ex.Message}\n{tmp}"); }
        }
        catch (Exception ex) { _busy[pane].IsActive = false; ShowError($"读取设备文件失败: {ex.Message}"); }
    }

    private void OpenInSystem((PaneItem? item, int pane) ctx)
    {
        try
        {
            var (item, pane) = ctx;
            string target = item is null ? _cur[pane] : item.FullPath;
            Process.Start(new ProcessStartInfo(@"explorer.exe") { Arguments = $"\"{target}\"", UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void CopyCut((PaneItem? item, int pane) ctx, bool isCut)
    {
        try
        {
            var (_, pane) = ctx;
            if (pane < 0) return;
            var sel = SelectedPaths(pane);
            if (sel.Count == 0) { ShowError("未选择任何项目。"); return; }
            _clip = new ClipState { Paths = sel, IsCut = isCut };
            SetBanner(InfoBarSeverity.Informational, "剪贴板", $"{_clip.Paths.Count} 项已进入剪贴板，可到另一栏粘贴。");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Paste(int pane)
    {
        try
        {
            if (pane < 0) return;
            if (_clip is null || _clip.Paths.Count == 0) { SetBanner(InfoBarSeverity.Informational, "剪贴板", "剪贴板为空。"); return; }
            _ = TransferIntoAsync(pane, _clip.Paths, _clip.IsCut);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task DeleteAsync(int pane)
    {
        try
        {
            if (pane < 0) return;
            var sel = SelectedItems(pane);
            if (sel.Count == 0) { ShowError("未选择任何项目。"); return; }
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "确认删除",
                Content = $"确定删除所选 {sel.Count} 项吗？此操作不可撤销。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消"
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            var paths = sel.Select(x => ((PaneItem)x).FullPath).ToList();
            _busy[pane].IsActive = true;
            int ok = 0; var errors = new List<string>();
            await Task.Run(() =>
            {
                foreach (var p in paths)
                {
                    try
                    {
                        if (Directory.Exists(Pre(p))) Directory.Delete(Pre(p), true);
                        else if (File.Exists(Pre(p))) File.Delete(Pre(p));
                        else continue;
                        ok++;
                    }
                    catch (Exception ex) { errors.Add($"{Path.GetFileName(p)}: {ex.Message}"); }
                }
            });
            _busy[pane].IsActive = false;
            AppLog.Info("FileManager", $"删除完成 {ok} 项于 {_cur[pane]}");
            await RefreshPaneAsync(pane);
            if (errors.Count > 0) SetBanner(InfoBarSeverity.Warning, "删除完成", $"成功 {ok}，失败 {errors.Count}。{(errors.Count > 0 ? $"\n{string.Join("\n", errors.Take(4))}" : "")}");
            else SetBanner(InfoBarSeverity.Success, "删除完成", $"已删除 {ok} 项。");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void BeginInlineRename((PaneItem? item, int pane) ctx)
    {
        try
        {
            var (item, pane) = ctx;
            if (item is null || pane < 0) return;
            item.BeginRename();
            DispatcherQueue.TryEnqueue(() =>
            {
                int idx = _items[pane].IndexOf(item);
                if (idx < 0) return;
                if (_lst[pane].ContainerFromIndex(idx) is ListViewItem lvi)
                {
                    var tb = FindDescendant<TextBox>(lvi);
                    if (tb != null)
                    {
                        tb.Focus(FocusState.Programmatic);
                        // 模仿 Windows Explorer：选中文件名主体（不含扩展名）
                        string name = item.Name;
                        int dot = name.LastIndexOf('.');
                        if (dot > 0 && !item.IsDirectory)
                            tb.Select(0, dot);
                        else
                            tb.SelectAll();
                    }
                }
            });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task NewFolderAsync(int pane)
    {
        try
        {
            if (pane < 0) return;
            var box = new TextBox { PlaceholderText = "新文件夹名称", Text = "新建文件夹" };
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "新建文件夹",
                Content = box,
                PrimaryButtonText = "创建",
                CloseButtonText = "取消"
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            string name = box.Text.Trim();
            if (string.IsNullOrEmpty(name)) { ShowError("名称不能为空。"); return; }
            var target = Path.Combine(_cur[pane], RenameEngine.Sanitize(name));
            Directory.CreateDirectory(Pre(target));
            AppLog.Info("FileManager", $"新建文件夹 {target}");
            await RefreshPaneAsync(pane);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void BookmarkCurrent(int pane)
    {
        try
        {
            if (pane < 0) return;
            var dir = _cur[pane].TrimEnd('\\');
            var name = Path.GetFileName(dir);
            DatabaseService.Current.AddBookmark(dir, string.IsNullOrEmpty(name) ? dir : name, null);
            SetBanner(InfoBarSeverity.Success, "已加入书签", dir);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task PropertiesAsync((PaneItem? item, int pane) ctx)
    {
        try
        {
            var (item, pane) = ctx;
            if (pane < 0) return;
            var (path, isDir) = item is null ? (_cur[pane], true) : (item.FullPath, item.IsDirectory);
            var (size, modified, count) = await Task.Run(() => Stat(path));
            var sb = new StringBuilder();
            sb.AppendLine("路径: " + path);
            if (isDir)
            {
                sb.AppendLine("类型: 文件夹");
                sb.AppendLine($"大小: {FileEntry.HumanizeBytes(size)}（{count} 个子项）");
            }
            else
            {
                sb.AppendLine("类型: " + (string.IsNullOrEmpty(Path.GetExtension(path)) ? "文件" : (Path.GetExtension(path).TrimStart('.') + " 文件")));
                sb.AppendLine($"大小: {FileEntry.HumanizeBytes(size)}（{size} 字节）");
            }
            sb.Append($"修改: {(modified == DateTime.MinValue ? "-" : modified.ToString("yyyy-MM-dd HH:mm:ss"))}");
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "属性",
                Content = new TextBlock { Text = sb.ToString(), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "确定"
            };
            await dlg.ShowAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static (long Size, DateTime Modified, int Count) Stat(string path)
    {
        if (Directory.Exists(Pre(path)))
        {
            long size = 0; int count = 0; DateTime? m = null;
            try
            {
                foreach (var fi in new DirectoryInfo(Pre(path)).EnumerateFileSystemInfos())
                {
                    count++;
                    try { if (fi is FileInfo f) size += f.Length; } catch { }
                    try { m = Max(m, fi.LastWriteTime); } catch { }
                }
            }
            catch { /* 统计尽力而为 */ }
            return (size, m ?? DateTime.MinValue, count);
        }
        var info = new FileInfo(Pre(path));
        return info.Exists ? (info.Length, info.LastWriteTime, 1) : (0, DateTime.MinValue, 0);
    }

    private static DateTime? Max(DateTime? a, DateTime b) => a is null || b > a ? b : a;

    #endregion

    #region 拖拽与复制/移动

    private void OnListDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        try
        {
            var paths = new List<string>();
            foreach (var o in e.Items) if (o is PaneItem p) paths.Add(p.FullPath);
            if (paths.Count == 0) return;
            _dragSrcPane = PaneOf(sender);
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            // 内部格式：供本 app 另一栏识别
            e.Data.SetData("filePaths", paths.ToArray());
            // 外部格式：从系统文件构造 StorageItems，支持拖到 Explorer/桌面
            try
            {
                var storageItems = new List<global::Windows.Storage.IStorageItem>();
                foreach (var p in paths)
                {
                    if (Directory.Exists(p))
                        storageItems.Add(global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(p).GetAwaiter().GetResult());
                    else if (File.Exists(p))
                        storageItems.Add(global::Windows.Storage.StorageFile.GetFileFromPathAsync(p).GetAwaiter().GetResult());
                }
                if (storageItems.Count > 0)
                    e.Data.SetStorageItems(storageItems);
            }
            catch { /* 外部格式设置失败不影响内部拖拽 */ }
        }
        catch (Exception ex) { AppLog.Warn("FileManager", $"启动拖拽失败: {ex.Message}"); }
    }

    private void OnListDragOver(object sender, DragEventArgs e)
    {
        // Accept internal drag (our own filePaths format) or external system files
        if (e.DataView.Contains("filePaths") || e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void OnListDrop(object sender, DragEventArgs e)
    {
        var d = e.GetDeferral();
        try
        {
            int pane = PaneOf(sender);
            List<string> paths = new();

            // Case 1: internal drag from our own listview
            if (e.DataView.Contains("filePaths"))
            {
                var o = await e.DataView.GetDataAsync("filePaths");
                if (o is string[] pArr && pArr.Length > 0)
                    paths.AddRange(pArr);
                int srcPane = _dragSrcPane == pane ? -1 : _dragSrcPane;
                await TransferIntoAsync(pane, paths, isCut: false, srcPane: srcPane);
            }
            // Case 2: external drag from File Explorer (system StorageItems)
            else if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                foreach (var item in items)
                {
                    if (!string.IsNullOrEmpty(item.Path))
                        paths.Add(item.Path);
                }
                if (paths.Count > 0)
                    await TransferIntoAsync(pane, paths, isCut: false, srcPane: -1);
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { d.Complete(); }
    }

    /// <summary>复制/移动到目标栏。本机→本机走 System.IO 快路径；任一方向含设备时走统一 Provider 流。
    /// srcPane&lt;0 表示源是本机(System.IO)。</summary>
    private async Task TransferIntoAsync(int pane, List<string> paths, bool isCut, int srcPane = -1)
    {
        if (pane < 0 || paths.Count == 0 || string.IsNullOrEmpty(_cur[pane])) return;
        bool srcRemote = srcPane >= 0 && IsRemote(srcPane);
        bool dstRemote = IsRemote(pane);

        if (!srcRemote && !dstRemote)
        {
            await TransferLocalIntoAsync(pane, paths, isCut);
            return;
        }

        _busy[pane].IsActive = true;
        var srcProv = srcRemote ? _prov[srcPane]! : null;
        var dstProv = dstRemote ? _prov[pane]! : LocalProvider.Instance;
        string dstBase = _cur[pane];
        string what = isCut ? "移动" : "复制";
        int ok = 0; var errors = new List<string>();
        foreach (var src in paths)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                string name = LastSegment(src);
                var (isDir, _) = srcProv == null
                    ? (Directory.Exists(Pre(src)), 0L)
                    : await srcProv.GetInfoAsync(src, CancellationToken.None).ConfigureAwait(false);
                string dst = await UniqueTargetProviderAsync(dstProv, dstBase, name).ConfigureAwait(false);
                await CopyEntryAsync(srcProv, src, isDir, dstProv, dst, isCut).ConfigureAwait(false);
                ok++;
            }
            catch (Exception ex) { errors.Add($"{LastSegment(src)}: {ex.Message}"); }
        }
        _busy[pane].IsActive = false;
        AppLog.Info("FileManager", $"{what} {ok} 项进 {dstBase}");
        await RefreshPaneAsync(pane);
        if (isCut && srcPane >= 0 && IsRemote(srcPane)) { try { await RefreshPaneAsync(srcPane); } catch { } }
        if (errors.Count > 0)
            SetBanner(InfoBarSeverity.Warning, what + "完成", $"成功 {ok}，失败 {errors.Count}。\n{string.Join("\n", errors.Take(4))}");
        else
            SetBanner(InfoBarSeverity.Success, what + "完成", $"已{what} {ok} 项到 {dstBase}。");
    }

    /// <summary>本机→本机 快路径（System.IO，冲突自动追加 “- 副本”）。</summary>
    private async Task TransferLocalIntoAsync(int pane, List<string> paths, bool isCut)
    {
        if (pane < 0 || paths.Count == 0 || string.IsNullOrEmpty(_cur[pane])) return;
        _busy[pane].IsActive = true;
        string destDir = _cur[pane];
        int ok = 0; var errors = new List<string>();
        await Task.Run(() =>
        {
            foreach (var src in paths)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(src)) continue;
                    string name = Path.GetFileName(src.TrimEnd('\\'));
                    if (string.IsNullOrEmpty(name)) name = src;
                    string dst = UniqueTarget(Path.Combine(destDir, name));
                    if (Directory.Exists(Pre(src))) CopyDir(src, dst);
                    else if (File.Exists(Pre(src))) CopyFile(src, dst);
                    else { errors.Add($"{name}: 源不存在"); continue; }
                    if (isCut)
                    {
                        if (Directory.Exists(Pre(src))) Directory.Delete(Pre(src), true);
                        else if (File.Exists(Pre(src))) File.Delete(Pre(src));
                    }
                    ok++;
                }
                catch (Exception ex) { errors.Add($"{Path.GetFileName(src)}: {ex.Message}"); }
            }
        });
        _busy[pane].IsActive = false;
        AppLog.Info("FileManager", $"{(isCut ? "移动" : "复制")} {ok} 项到 {destDir}");
        await RefreshPaneAsync(pane);
        if (errors.Count > 0)
            SetBanner(InfoBarSeverity.Warning, isCut ? "移动完成" : "复制完成", $"成功 {ok}，失败 {errors.Count}。\n{string.Join("\n", errors.Take(4))}");
        else
            SetBanner(InfoBarSeverity.Success, isCut ? "移动完成" : "复制完成", $"已{(isCut ? "移动" : "复制")} {ok} 项到 {destDir}。");
    }

    // ---- Provider 跨通道复制助手 ----

    private static string LastSegment(string path)
    {
        path = path.TrimEnd('/', '\\');
        int i = path.LastIndexOfAny(new[] { '/', '\\' });
        return i >= 0 ? path[(i + 1)..] : path;
    }

    private static string JoinPath(string basePath, string name)
        => basePath.TrimEnd('/', '\\') + "/" + name;

    /// <summary>在目标通道构造不冲突的路径（本机/远程按 Provider 判定存在性）。</summary>
    private static async Task<string> UniqueTargetProviderAsync(ITransferProvider? dstProv, string basePath, string name, bool isDir = false)
    {
        string full = JoinPath(basePath, name);
        var exists = dstProv == null
            ? Directory.Exists(Pre(full)) || File.Exists(Pre(full))
            : await dstProv.ExistsAsync(full, CancellationToken.None).ConfigureAwait(false);
        if (!exists) return full;
        string stem = name; string ext = string.Empty;
        int dot = name.LastIndexOf('.');
        if (!isDir && dot > 0) { stem = name[..dot]; ext = name[dot..]; }
        int k = 2;
        while (true)
        {
            var cand = JoinPath(basePath, $"{stem} - 副本 ({(k == 2 ? 2 : k)}){ext}");
            var cexists = dstProv == null
                ? Directory.Exists(Pre(cand)) || File.Exists(Pre(cand))
                : await dstProv.ExistsAsync(cand, CancellationToken.None).ConfigureAwait(false);
            k++;
            if (!cexists) return cand;
        }
    }

    /// <summary>递归复制一个条目（文件或目录树）。源/目标按 Provider 或本机统一处理。</summary>
    private static async Task CopyEntryAsync(ITransferProvider? srcP, string src, bool isDir, ITransferProvider? dstP, string dst, bool isMove)
    {
        var ct = CancellationToken.None;
        var reader = srcP ?? LocalProvider.Instance;
        var writer = dstP ?? LocalProvider.Instance;
        if (!isDir)
        {
            long total;
            using (var rs = await reader.OpenReadAsync(src, 0, ct).ConfigureAwait(false))
            {
                total = await writer.WriteFromStreamAsync(dst, rs, 0, null, ct).ConfigureAwait(false);
            }
            if (isMove)
            {
                if (dstP == null && File.Exists(Pre(src))) File.Delete(Pre(src));
                else if (dstP != null) await srcP!.DeleteAsync(src, false, ct).ConfigureAwait(false);
            }
            return;
        }

        await writer.CreateDirectoryAsync(dst, ct).ConfigureAwait(false);
        var children = await reader.ListDirectoryAsync(src, ct).ConfigureAwait(false);
        foreach (var ch in children)
        {
            await CopyEntryAsync(srcP, ch.Path, ch.IsDirectory, dstP, JoinPath(dst, ch.Name), isMove).ConfigureAwait(false);
        }
        if (isMove)
        {
            if (dstP == null && Directory.Exists(Pre(src))) Directory.Delete(Pre(src), true);
            else if (dstP != null) await srcP!.DeleteAsync(src, true, ct).ConfigureAwait(false);
        }
    }

    private static string UniqueTarget(string full)
    {
        if (!File.Exists(Pre(full)) && !Directory.Exists(Pre(full))) return full;
        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        string name = Path.GetFileName(full);
        int dot = name.LastIndexOf('.');
        string stem = dot > 0 ? name[..dot] : name;
        string ext = dot > 0 ? name[dot..] : "";
        int k = 2;
        while (true)
        {
            var cand = Path.Combine(dir, $"{stem} - 副本 ({(k == 2 ? 2 : k)}){ext}");
            k++;
            if (!File.Exists(Pre(cand)) && !Directory.Exists(Pre(cand))) return cand;
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(Pre(dst));
        foreach (var child in new DirectoryInfo(Pre(src)).EnumerateFileSystemInfos())
        {
            var s = Path.Combine(src, child.Name);
            var t = Path.Combine(dst, child.Name);
            if (child is DirectoryInfo) CopyDir(s, t);
            else if (child is FileInfo) File.Copy(Pre(s), Pre(t), overwrite: true);
        }
    }

    private static void CopyFile(string src, string dst)
    {
        var d = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(Pre(d));
        File.Copy(Pre(src), Pre(dst), overwrite: true);
    }

    #endregion

    #region 内联重命名

    private void OnRenameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        try
        {
            if (sender is not TextBox tb || tb.DataContext is not PaneItem item) return;
            if (e.Key == VirtualKey.Enter) { CommitRename(item); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { item.CancelRename(); e.Handled = true; }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnRenameLostFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is TextBox { DataContext: PaneItem item }) CommitRename(item);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void CommitRename(PaneItem item)
    {
        if (!item.IsRenaming) return;
        int pane = PaneOf(item);
        item.IsRenaming = false;
        try
        {
            string newName = item.EditName.Trim();
            if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, item.Name, StringComparison.Ordinal))
            {
                item.EditName = item.Name;
                return;
            }
            string safe = RenameEngine.Sanitize(newName);
            string dir = Path.GetDirectoryName(item.FullPath.TrimEnd('\\')) ?? _cur[pane];
            string newFull = Path.Combine(dir, safe);
            if (string.Equals(newFull, item.FullPath, StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(Pre(newFull)) || Directory.Exists(Pre(newFull)))
            {
                ShowError($"目标已存在: {safe}");
                item.EditName = item.Name;
                return;
            }
            bool isDir = Directory.Exists(Pre(item.FullPath));
            if (isDir) Directory.Move(Pre(item.FullPath), Pre(newFull));
            else File.Move(Pre(item.FullPath), Pre(newFull));
            AppLog.Info("FileManager", $"重命名 {item.FullPath} → {newFull}");
            await RefreshPaneAsync(pane < 0 ? 0 : pane);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            item.EditName = item.Name;
        }
    }

    #endregion

    #region 列表交互

    private void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        try
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not PaneItem item) return;
            int pane = PaneOf(item);
            if (item.IsDirectory) { NavigateTo(pane, item.FullPath); return; }
            if (IsRemote(pane)) { _ = OpenRemoteAsync(pane, item); return; }
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>根据过滤关键词刷新显示列表，关键词为空时显示全部。</summary>
    private void ApplyFilter(int p, string filter)
    {
        _items[p].Clear();
        if (string.IsNullOrEmpty(filter))
        {
            foreach (var pi in _fullItems[p]) _items[p].Add(pi);
        }
        else
        {
            // 按名称（不区分大小写）过滤
            foreach (var pi in _fullItems[p])
                if (pi.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    _items[p].Add(pi);
        }
        // 维护排序状态
        if (_sortCol[p] != null) ApplySort(p);
    }

    private void OnListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        try
        {
            _activePane = PaneOf(sender);
            _activeItem = (e.OriginalSource as FrameworkElement)?.DataContext as PaneItem;
        }
        catch { /* 记录活跃栏失败不致命 */ }
    }

    /// <summary>递归计算目录下所有文件总大小（含子目录）。</summary>
    private long CalculateDirectorySize(string dirPath)
    {
        long total = 0;
        try
        {
            // 先算当前目录文件
            foreach (var file in Directory.GetFiles(dirPath))
            {
                try { total += new FileInfo(file).Length; }
                catch { /* 权限等错误跳过 */ }
            }
            // 递归子目录
            foreach (var subDir in Directory.GetDirectories(dirPath))
            {
                try { total += CalculateDirectorySize(subDir); }
                catch { /* 权限等错误跳过 */ }
            }
        }
        catch { /* 根目录访问错误等跳过 */ }
        return total;
    }

    private void UpdateStatus(int p)
    {
        long total = 0; int n = 0; int d = 0;
        int selCount = 0;
        foreach (var x in _lst[p].SelectedItems)
        {
            if (x is PaneItem pi)
            {
                selCount++;
                if (!pi.IsDirectory)
                {
                    total += pi.SizeBytes;
                    n++;
                }
                else
                {
                    // 文件夹：递归计算内部总大小
                    long dirSize = CalculateDirectorySize(pi.FullPath);
                    total += dirSize;
                    d++;
                }
            }
        }
        int count = _items[p].Count;

        // 状态栏文字
        if (count == 0)
            _status[p].Text = "此文件夹为空";
        else if (selCount == 0)
            _status[p].Text = $"共 {count} 项";
        else
        {
            var sb = new System.Text.StringBuilder($"共 {count} 项 | 选中 {selCount} 项");
            if (total > 0)
                sb.Append($"，所选总计 {FileEntry.HumanizeBytes(total)}");
            _status[p].Text = sb.ToString();
        }

        // 工具栏按钮状态联动（无选中项时禁用操作按钮）
        var btnSets = _actionBtns[p];
        btnSets.Delete.IsEnabled = selCount > 0;
        btnSets.Send.IsEnabled = selCount > 0;
        btnSets.Zip.IsEnabled = selCount > 0;
        btnSets.Unzip.IsEnabled = selCount > 0;
        btnSets.Props.IsEnabled = selCount > 0;
        btnSets.Export.IsEnabled = selCount > 0;
    }

    private List<string> SelectedPaths(int p)
    {
        var r = new List<string>();
        foreach (var o in SelectedItems(p)) r.Add(((PaneItem)o).FullPath);
        return r;
    }

    private List<object> SelectedItems(int p)
    {
        var r = new List<object>();
        foreach (var o in _lst[p].SelectedItems) r.Add(o);
        return r;
    }

    #endregion

    #region 辅助

    // 排序列名到索引映射（与 _sortIcons 数组顺序一致）
    private static readonly Dictionary<string, int> SortColIndex = new()
    {
        ["Name"] = 0, ["Size"] = 1, ["Type"] = 2, ["Modified"] = 3
    };

    private void OnHeaderTapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            if (sender is not TextBlock tb) return;
            int p = PaneOf(tb);
            string col = (tb.Tag as string) ?? "Name";
            bool asc = _sortCol[p] == col ? !_sortAsc[p] : true;
            _sortCol[p] = col;
            _sortAsc[p] = asc;
            UpdateSortIcons(p);
            ApplySort(p);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnHeaderPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is TextBlock tb) tb.Foreground = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
    }

    private void OnHeaderPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is TextBlock tb) tb.Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorPrimaryBrush"];
    }

    #region 列宽拖拽调整

    private void OnSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            var border = (Border)sender;
            var tag = (border.Tag as string)?.Split(',');
            if (tag == null || tag.Length < 3) return;
            int splitIdx = int.Parse(tag[0]);
            // 从列名后缀判断栏位（CD_NameL → 左栏，CD_NameR → 右栏）
            int pane = tag[1].EndsWith("L") ? 0 : 1;
            var leftCol = (ColumnDefinition?)FindName(tag[1]);
            var rightCol = (ColumnDefinition?)FindName(tag[2]);
            if (leftCol == null || rightCol == null) return;

            _resizing = new ColumnResizeState
            {
                Pane = pane,
                SplitIndex = splitIdx,
                StartX = e.GetCurrentPoint(border).Position.X,
                LeftCol = leftCol,
                RightCol = rightCol,
                StartLeftWidth = leftCol.Width.IsStar ? leftCol.ActualWidth : leftCol.Width.Value,
                StartRightWidth = rightCol.Width.IsStar ? rightCol.ActualWidth : rightCol.Width.Value,
            };
            border.CapturePointer(e.Pointer);
        }
        catch { /* 忽略异常 */ }
    }

    private void OnSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_resizing == null) return;
        try
        {
            var border = (Border)sender;
            double delta = e.GetCurrentPoint(border).Position.X - _resizing.StartX;
            double newLeft = Math.Max(40, _resizing.StartLeftWidth + delta);
            double newRight = Math.Max(40, _resizing.StartRightWidth - delta);

            // 左列固定宽度（或 star 转为 pixel）
            if (_resizing.SplitIndex == 0)
            {
                // Name-Size 之间：Name 保持 star，调整 Size
                if (_resizing.RightCol != null)
                    _resizing.RightCol.Width = new GridLength(newRight, GridUnitType.Pixel);
            }
            else
            {
                if (_resizing.LeftCol != null)
                    _resizing.LeftCol.Width = new GridLength(newLeft, GridUnitType.Pixel);
            }
        }
        catch { /* 忽略异常 */ }
    }

    private void OnSplitterReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_resizing == null) return;
        try
        {
            var border = (Border)sender;
            border.ReleasePointerCapture(e.Pointer);
            // 同步宽度到 ListView 列表项
            SyncColumnWidths(_resizing.Pane);
        }
        catch { /* 忽略异常 */ }
        finally { _resizing = null; }
    }

    /// <summary>把表头列宽同步到 ListView 列表项的 Grid 列定义中。</summary>
    private void SyncColumnWidths(int pane)
    {
        var lv = _lst[pane];
        double sw = pane == 0 ? CD_SizeL.ActualWidth : CD_SizeR.ActualWidth;
        double tw = pane == 0 ? CD_TypeL.ActualWidth : CD_TypeR.ActualWidth;
        double dw = pane == 0 ? CD_DateL.ActualWidth : CD_DateR.ActualWidth;
        if (sw <= 0) sw = 84;
        if (tw <= 0) tw = 110;
        if (dw <= 0) dw = 150;
        for (int i = 0; i < lv.Items.Count; i++)
        {
            var container = lv.ContainerFromIndex(i) as ListViewItem;
            if (container == null) continue;
            ApplyWidthsToContainer(container, sw, tw, dw);
        }
    }

    private static void ApplyWidthsToContainer(ListViewItem container, double sw, double tw, double dw)
    {
        var grid = FindDescendant<Grid>(container);
        if (grid == null || grid.ColumnDefinitions.Count < 4) return;
        grid.ColumnDefinitions[1].Width = new GridLength(sw, GridUnitType.Pixel);
        grid.ColumnDefinitions[2].Width = new GridLength(tw, GridUnitType.Pixel);
        grid.ColumnDefinitions[3].Width = new GridLength(dw, GridUnitType.Pixel);
    }

    #endregion

    /// <summary>更新排序指示器图标（E74A 上箭头 = 升序，E74B 下箭头 = 降序）。</summary>
    private void UpdateSortIcons(int p)
    {
        var icons = _sortIcons[p];
        for (int i = 0; i < icons.Length; i++)
        {
            if (icons[i] is FontIcon fi) fi.Visibility = Visibility.Collapsed;
        }
        if (_sortCol[p] == null || !SortColIndex.TryGetValue(_sortCol[p]!, out int idx)) return;
        if (idx >= 0 && idx < icons.Length && icons[idx] is FontIcon icon)
        {
            icon.Glyph = _sortAsc[p] ? "\uE74A" : "\uE74B"; // 升序/降序箭头
            icon.Visibility = Visibility.Visible;
        }
    }

    /// <summary>对当前栏列表按排序列/方向就地排序，保留目录在前。</summary>
    private void ApplySort(int p)
    {
        string col = _sortCol[p] ?? "Name";
        bool asc = _sortAsc[p];
        var items = _items[p];
        if (items.Count == 0) return;

        // 分别排序目录和文件，按排序列+方向排序
        var dirItems = items.Where(x => x.IsDirectory).ToList();
        var fileItems = items.Where(x => !x.IsDirectory).ToList();

        Comparison<PaneItem> dirComp = (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        Comparison<PaneItem> fileComp = col switch
        {
            "Size" => (a, b) => a.SizeBytes.CompareTo(b.SizeBytes),
            "Modified" => (a, b) => a.Entry.Modified.CompareTo(b.Entry.Modified),
            "Type" => (a, b) => string.Compare(a.TypeText ?? "", b.TypeText ?? "", StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => string.Compare(a.Name ?? "", b.Name ?? "", StringComparison.OrdinalIgnoreCase)
        };
        if (!asc) { var f = fileComp; fileComp = (a, b) => -f(a, b); }

        dirItems.Sort(dirComp);
        fileItems.Sort(fileComp);

        items.Clear();
        foreach (var d in dirItems) items.Add(d);
        foreach (var f in fileItems) items.Add(f);
    }

    private void ShowError(string msg)
    {
        AppLog.Error("FileManager", "操作失败: " + msg);
        PageInfo.Severity = InfoBarSeverity.Error;
        PageInfo.Title = "操作失败";
        PageInfo.Message = msg;
        PageInfo.IsOpen = true;
    }

    private void SetBanner(InfoBarSeverity sev, string title, string msg)
    {
        PageInfo.Severity = sev;
        PageInfo.Title = title;
        PageInfo.Message = msg;
        PageInfo.IsOpen = true;
    }

    private static int PaneOf(TextBlock tb) => tb.Name.EndsWith("L") ? 0 : 1;

    private int PaneOf(object control)
    {
        if (ReferenceEquals(control, ListL)) return 0;
        if (ReferenceEquals(control, ListR)) return 1;
        if (control is FrameworkElement fe)
        {
            if (fe.Name.EndsWith("L")) return 0;
            if (fe.Name.EndsWith("R")) return 1;
        }
        return -1;
    }

    private int PaneOf(PaneItem item)
    {
        if (_items[0].Contains(item)) return 0;
        if (_items[1].Contains(item)) return 1;
        return -1;
    }

    /// <summary>找到当前有焦点的栏（选中>活动>左）并调用对应操作。</summary>
    private int GetCurrentPane()
    {
        if (_lst[0].SelectedItems.Count > 0) return 0;
        if (_lst[1].SelectedItems.Count > 0) return 1;
        if (FocusManager.GetFocusedElement() is DependencyObject fe)
        {
            if (ListL == fe || IsDescendantOf(ListL, fe)) return 0;
            if (ListR == fe || IsDescendantOf(ListR, fe)) return 1;
        }
        return 0;
    }

    private static bool IsDescendantOf(DependencyObject parent, DependencyObject child)
    {
        while (child != null)
        {
            if (child == parent) return true;
            child = VisualTreeHelper.GetParent(child);
        }
        return false;
    }

    private void GetCurrentPaneAndInvoke(Action<object, RoutedEventArgs> handler)
    {
        int p = GetCurrentPane();
        if (p < 0) return;
        handler(null!, new RoutedEventArgs());
    }

    /// <summary>F2 快捷键：对选中项开始原位重命名（仅单个选中有效）。</summary>
    private void StartRenameOnSelected()
    {
        try
        {
            int p = GetCurrentPane();
            if (p < 0) return;
            var selected = _lst[p].SelectedItems.OfType<PaneItem>().ToList();
            if (selected.Count != 1)
            {
                ShowError("请只选中一个文件/文件夹后按 F2 重命名。");
                return;
            }
            var item = selected[0];
            // 先取消正在进行的重命名
            foreach (var i in _items[p])
                if (i.IsRenaming) { i.CancelRename(); }
            // 开始新重命名
            item.IsRenaming = true;
            item.EditName = item.Name;
            // 滚动到视图中以确保可见
            _lst[p].ScrollIntoView(item);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>Enter 快捷键：打开选中的第一个项目（目录导航/文件打开）。</summary>
    private void OpenSelectedItem()
    {
        try
        {
            int p = GetCurrentPane();
            if (p < 0) return;
            var selected = _lst[p].SelectedItems.OfType<PaneItem>().FirstOrDefault();
            if (selected == null) return;
            if (selected.IsDirectory)
            {
                NavigateTo(p, selected.FullPath);
            }
            else
            {
                // 文件用系统默认程序打开
                try { Process.Start(new ProcessStartInfo(selected.FullPath) { UseShellExecute = true }); }
                catch (Exception ex) { ShowError($"无法打开文件: {ex.Message}"); }
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>隐藏文件切换开关：刷新当前栏列表。</summary>
    private void OnShowHiddenToggled(object sender, RoutedEventArgs e)
    {
        try
        {
            _showHidden = (sender is ToggleSwitch ts && ts.IsOn);
            // 同步两栏状态
            ShowHiddenToggle.IsOn = _showHidden;
            ShowHiddenToggleR.IsOn = _showHidden;
            _ = RefreshPaneAsync(0);
            if (!string.Equals(_cur[0], _cur[1], StringComparison.Ordinal)) _ = RefreshPaneAsync(1);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>Ctrl+A：全选当前栏所有项目。</summary>
    private void SelectAll()
    {
        try
        {
            int p = GetCurrentPane();
            if (p < 0) return;
            _lst[p].SelectAll();
            UpdateStatus(p);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>复制选中项完整路径到系统剪贴板。</summary>
    private void CopyPathToClipboard((PaneItem? item, int pane) ctx)
    {
        try
        {
            int p = ctx.pane;
            if (p < 0) return;
            var paths = SelectedPaths(p);
            if (paths.Count == 0) { paths.Add(_cur[p]); }
            var pkg = new DataPackage();
            pkg.SetText(string.Join(Environment.NewLine, paths));
            Clipboard.SetContent(pkg);
            SetBanner(InfoBarSeverity.Success, "已复制", $"已复制 {paths.Count} 个路径到剪贴板。");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>复制选中项文件名到系统剪贴板。</summary>
    private void CopyNameToClipboard((PaneItem? item, int pane) ctx)
    {
        try
        {
            var (item, pane) = ctx;
            if (pane < 0) return;
            if (item == null) { ShowError("未选择任何项目。"); return; }
            var names = SelectedItems(pane).OfType<PaneItem>().Select(x => x.Name).ToList();
            if (names.Count == 0) { ShowError("未选择任何项目。"); return; }
            var pkg = new DataPackage();
            pkg.SetText(string.Join(Environment.NewLine, names));
            Clipboard.SetContent(pkg);
            SetBanner(InfoBarSeverity.Success, "已复制", $"已复制 {names.Count} 个文件名到剪贴板。");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>在新建标签页中打开选中目录（或当前栏目录）。</summary>
    private void OpenInNewTab((PaneItem? item, int pane) ctx)
    {
        try
        {
            var (item, pane) = ctx;
            if (pane < 0) return;
            string dir = item is { IsDirectory: true } ? item.FullPath : _cur[pane];
            // 寻找宿主 FileManagerPage 并调用 AddTab
            var parent = FindParent<FileManagerPage>(XamlRoot.Content);
            if (parent is FileManagerPage fmp) { fmp.AddTabWithPath(dir); }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T t) return t;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    /// <summary>新建文本文件（默认名"新建文本文档.txt"，冲突自动改名）。</summary>
    private async Task NewFileAsync(int pane)
    {
        try
        {
            if (pane < 0) return;
            string name = "新建文本文档.txt";
            string path = Path.Combine(_cur[pane], name);
            if (File.Exists(Pre(path)))
            {
                int k = 2;
                while (File.Exists(Pre(Path.Combine(_cur[pane], $"新建文本文档 ({k}).txt")))) k++;
                path = Path.Combine(_cur[pane], $"新建文本文档 ({k}).txt");
            }
            await Task.Run(() => { File.WriteAllText(Pre(path), string.Empty); });
            await RefreshPaneAsync(pane);
            // 自动进入重命名
            var item = _items[pane].FirstOrDefault(x => x.FullPath == path.TrimStart('\\', '?'));
            if (item != null) { BeginInlineRename((item, pane)); }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    internal static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            var r = FindDescendant<T>(c);
            if (r != null) return r;
        }
        return null;
    }

    #endregion
}

/// <summary>Bool → Visibility 转换器，用于内联重命名显示。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility.Visible;
}

/// <summary>文件列表行视图模型（含内联重命名状态与链接展示）。</summary>
public sealed class PaneItem : INotifyPropertyChanged
{
    public PaneItem(FileEntry e) { Entry = e; _edit = e.Name; }

    public FileEntry Entry { get; }
    public string FullPath => Entry.Path;
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;
    public long SizeBytes => Entry.SizeBytes;
    public string SizeText => Entry.IsDirectory ? string.Empty : Entry.SizeHuman;

    /// <summary>链接种类（本机识别结果；非链接 None）。</summary>
    public LinkKind Kind => Entry.Kind;
    /// <summary>链接目标（可能为 null → 孤儿链接）。</summary>
    public string? LinkTarget => Entry.LinkTarget;

    /// <summary>类型列：链接项显示“符号链接 → 目标”（截断 ~40 字符），否则常规类型。</summary>
    public string TypeText
    {
        get
        {
            if (Kind != LinkKind.None)
                return Truncate(LinkClassifier.Describe(Kind, LinkTarget, Entry.IsDirectory ? "文件夹" : "文件"), 40);
            return Entry.IsDirectory ? "文件夹"
                : string.IsNullOrEmpty(Entry.Ext) ? "文件" : Entry.Ext.ToUpperInvariant() + " 文件";
        }
    }

    /// <summary>行 ToolTip：非链接显示完整路径；链接项显示完整描述（含目标）。</summary>
    public string ToolTipText
    {
        get
        {
            if (Kind == LinkKind.None) return FullPath;
            return Kind switch
            {
                LinkKind.Symlink => $"符号链接 → {LinkTarget ?? "(目标不存在)"}",
                LinkKind.Junction => $"目录交接点 → {LinkTarget ?? "(目标不存在)"}",
                LinkKind.HardLink => $"硬链接（{FullPath}）",
                _ => FullPath
            };
        }
    }

    /// <summary>行图标：链接项用快捷方式图标，否则按目录/文件。</summary>
    public string IconGlyph => Kind != LinkKind.None ? "\uE71B" : (Entry.IsDirectory ? "\uE8B7" : "\uE8A5");

    public string ModifiedText => Entry.Modified == default ? string.Empty : Entry.Modified.ToString("yyyy-MM-dd HH:mm");

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private bool _renaming;
    public bool IsRenaming
    {
        get => _renaming;
        set { if (_renaming != value) { _renaming = value; Raise(nameof(IsRenaming)); } }
    }

    private string _edit;
    public string EditName
    {
        get => _edit;
        set { if (!string.Equals(_edit, value, StringComparison.Ordinal)) { _edit = value; Raise(nameof(EditName)); } }
    }

    public void BeginRename() { EditName = Name; IsRenaming = true; }
    public void CancelRename() { IsRenaming = false; EditName = Name; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}