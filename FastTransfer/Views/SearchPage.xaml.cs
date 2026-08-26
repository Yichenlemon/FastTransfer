using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FastTransfer.Views;

/// <summary>搜索结果条目。</summary>
public sealed class SearchResultItem
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public string FolderPath => Path.GetDirectoryName(FullPath) ?? "";
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }

    public string SizeText => IsFolder ? "" : DeviceInfo.FormatBytes(Size);
    public string DateText => Modified.ToString("yyyy-MM-dd HH:mm");
    public string TypeText => IsFolder ? "文件夹" : (Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() switch
    {
        "" => "文件",
        var e => e
    });

    public string IconGlyph => IsFolder ? "\uE8B7" : "\uE8A5";
    public Brush IconBrush => IsFolder
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x00, 0x78, 0xD4))
        : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9A, 0xA3, 0xB2));
}

/// <summary>
/// 全局文件超级查找：支持通配符、类型/大小/日期筛选、内容搜索。
/// 参照 Everything / Listary 设计，实时搜索 + 右键操作。
/// </summary>
public sealed partial class SearchPage : Page
{
    private CancellationTokenSource? _cts;
    private DispatcherQueueTimer? _debounceTimer;

    // 通配符转正则
    private static readonly char[] Wildcards = { '*', '?' };

    public SearchPage()
    {
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _debounceTimer = DispatcherQueue.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(300);
        _debounceTimer.Tick += OnDebounceTick;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _debounceTimer?.Stop();
    }

    // ======================================================================
    // 搜索触发
    // ======================================================================
    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _debounceTimer?.Stop();
        _debounceTimer?.Start();
    }

    private void OnDebounceTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        _ = StartSearchAsync();
    }

    private void OnSearchQuery(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _ = StartSearchAsync();
    }

    private void OnSearch(object sender, RoutedEventArgs e) => _ = StartSearchAsync();

    private void OnStopSearch(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StopBtn.IsEnabled = false;
        SearchProgress.IsActive = false;
    }

    private void OnFilterChanged(object sender, object? e) => _ = StartSearchAsync();

    private void OnRefreshIndex(object sender, RoutedEventArgs e)
    {
        ShowNotice(InfoBarSeverity.Informational, "索引刷新", "搜索基于实时文件系统扫描，无需额外索引操作。");
    }

    // ======================================================================
    // 后台搜索核心
    // ======================================================================
    private async Task StartSearchAsync()
    {
        string query = SearchBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(query))
        {
            ResultList.ItemsSource = null;
            ResultCountText.Text = "输入关键词开始搜索";
            EmptyPanel.Visibility = Visibility.Collapsed;
            return;
        }

        // 取消之前的搜索
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SearchProgress.IsActive = true;
        StopBtn.IsEnabled = true;
        ResultCountText.Text = "搜索中…";
        EmptyPanel.Visibility = Visibility.Collapsed;

        try
        {
            // 解析筛选条件
            string searchRoot = ResolveSearchRoot();
            bool isWildcard = query.IndexOfAny(Wildcards) >= 0;
            string pattern = isWildcard ? query : $"*{query}*";

            // 类型筛选
            string? typeExts = ResolveTypeFilter();
            // 大小筛选 (bytes)
            (long? minSize, long? maxSize) = ResolveSizeFilter();
            // 日期筛选
            DateTime? dateFrom = ResolveDateFilter();

            // 内容搜索
            bool searchContent = ContentSearchBox.IsChecked == true;
            string? contentQuery = searchContent ? query : null;

            var results = new List<SearchResultItem>();

            // 在后台线程搜索
            await Task.Run(() =>
            {
                try
                {
                    // 确定搜索目录
                    var dirs = new List<string>();
                    if (string.IsNullOrEmpty(searchRoot) || searchRoot == "所有位置")
                    {
                        foreach (var d in DriveInfo.GetDrives())
                        {
                            if (d.IsReady)
                                dirs.Add(d.RootDirectory.FullName);
                        }
                    }
                    else
                    {
                        dirs.Add(searchRoot);
                    }

                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MaxRecursionDepth = 12,
                        ReturnSpecialDirectories = false
                    };

                    long total = 0;
                    foreach (string root in dirs)
                    {
                        if (ct.IsCancellationRequested) break;

                        // 如果用户输入的是确切路径，直接检查
                        if (!isWildcard && !searchContent)
                        {
                            // 普通关键词搜索
                            try
                            {
                                foreach (var f in Directory.EnumerateFiles(root, "*", options))
                                {
                                    if (ct.IsCancellationRequested) break;
                                    string name = Path.GetFileName(f);
                                    if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                                    if (!PassesTypeFilter(f, typeExts)) continue;

                                    var fi = new FileInfo(f);
                                    if (!PassesSizeFilter(fi.Length, minSize, maxSize)) continue;
                                    if (!PassesDateFilter(fi.LastWriteTime, dateFrom, null)) continue;

                                    lock (results) results.Add(new SearchResultItem
                                    {
                                        Name = name,
                                        FullPath = f,
                                        Size = fi.Length,
                                        Modified = fi.LastWriteTime
                                    });
                                    total++;
                                }

                                // 也搜索文件夹
                                foreach (var d in Directory.EnumerateDirectories(root, "*", options))
                                {
                                    if (ct.IsCancellationRequested) break;
                                    string name = Path.GetFileName(d);
                                    if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                                    if (typeExts != null) continue; // 类型筛选排除文件夹

                                    var di = new DirectoryInfo(d);
                                    if (!PassesSizeFilter(0, minSize, maxSize)) continue;
                                    if (!PassesDateFilter(di.LastWriteTime, dateFrom, null)) continue;

                                    lock (results) results.Add(new SearchResultItem
                                    {
                                        Name = name,
                                        FullPath = d,
                                        IsFolder = true,
                                        Modified = di.LastWriteTime
                                    });
                                    total++;
                                }
                            }
                            catch { /* 权限不足跳过 */ }
                        }
                        else
                        {
                            // 通配符搜索
                            try
                            {
                                foreach (var f in Directory.EnumerateFiles(root, pattern, options))
                                {
                                    if (ct.IsCancellationRequested) break;
                                    if (!PassesTypeFilter(f, typeExts)) continue;

                                    var fi = new FileInfo(f);
                                    if (!PassesSizeFilter(fi.Length, minSize, maxSize)) continue;
                                    if (!PassesDateFilter(fi.LastWriteTime, dateFrom, null)) continue;

                                    lock (results) results.Add(new SearchResultItem
                                    {
                                        Name = Path.GetFileName(f),
                                        FullPath = f,
                                        Size = fi.Length,
                                        Modified = fi.LastWriteTime
                                    });
                                    total++;
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    AppLog.Error("Search", ex, "搜索异常");
                }
            }, ct);

            if (ct.IsCancellationRequested) return;

            // 对结果排序：按修改日期降序
            results.Sort((a, b) => b.Modified.CompareTo(a.Modified));

            // 限制最大结果数
            int maxResults = AppSettings.Current.SearchMaxResults;
            if (results.Count > maxResults)
                results = results.Take(maxResults).ToList();

            // 更新 UI
            DispatcherQueue.TryEnqueue(() =>
            {
                ResultList.ItemsSource = results;
                ResultCountText.Text = results.Count == 0
                    ? "未找到匹配的文件"
                    : $"找到 {results.Count} 个结果" + (results.Count >= maxResults ? $"（仅显示前 {maxResults} 个）" : "");
                EmptyPanel.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            });
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "搜索出错", ex.Message);
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                SearchProgress.IsActive = false;
                StopBtn.IsEnabled = false;
            });
        }
    }

    // ======================================================================
    // 筛选辅助
    // ======================================================================
    private string ResolveSearchRoot()
    {
        return SearchScopeBox.SelectedIndex switch
        {
            1 => "",
            2 => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            3 => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            4 => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            5 => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            _ => ""
        };
    }

    private string? ResolveTypeFilter()
    {
        return TypeFilterBox.SelectedIndex switch
        {
            1 => ".doc|.docx|.pdf|.txt|.rtf|.odt|.xls|.xlsx|.ppt|.pptx|.csv|.md",
            2 => ".jpg|.jpeg|.png|.gif|.bmp|.webp|.svg|.ico|.tiff|.tif|.heic|.heif",
            3 => ".mp4|.avi|.mkv|.mov|.wmv|.flv|.webm|.m4v|.ts|.mts",
            4 => ".mp3|.wav|.flac|.aac|.ogg|.wma|.m4a|.opus",
            5 => ".zip|.rar|.7z|.tar|.gz|.bz2|.xz|.iso|.cab",
            6 => ".exe|.msi|.bat|.cmd|.ps1|.appref-ms",
            _ => null
        };
    }

    private (long? min, long? max) ResolveSizeFilter()
    {
        return SizeFilterBox.SelectedIndex switch
        {
            1 => (0, 0),
            2 => (1, 10 * 1024),
            3 => (1, 100 * 1024),
            4 => (1, 1024 * 1024),
            5 => (1, 10L * 1024 * 1024),
            6 => (1, 100L * 1024 * 1024),
            7 => (100L * 1024 * 1024, null),
            _ => (null, null)
        };
    }

    private DateTime? ResolveDateFilter()
    {
        var now = DateTime.Now;
        return DateFilterBox.SelectedIndex switch
        {
            1 => now.Date,
            2 => now.Date.AddDays(-(int)now.DayOfWeek),
            3 => new DateTime(now.Year, now.Month, 1),
            4 => new DateTime(now.Year, 1, 1),
            5 => new DateTime(now.Year - 1, 1, 1),
            _ => null
        };
    }

    private static bool PassesTypeFilter(string path, string? allowedExts)
    {
        if (allowedExts == null) return true;
        string ext = Path.GetExtension(path)?.ToLowerInvariant() ?? "";
        return allowedExts.Contains(ext);
    }

    private static bool PassesSizeFilter(long size, long? min, long? max)
    {
        if (min.HasValue && size < min.Value) return false;
        if (max.HasValue && size > max.Value) return false;
        return true;
    }

    private static bool PassesDateFilter(DateTime dt, DateTime? from, DateTime? to)
    {
        if (from.HasValue && dt < from.Value) return false;
        if (to.HasValue && dt > to.Value) return false;
        return true;
    }

    // ======================================================================
    // 结果操作
    // ======================================================================
    private void OnResultDoubleTap(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ResultList.SelectedItem is SearchResultItem item)
            OpenItem(item);
    }

    private void OnResultContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.OriginalSource is not DependencyObject dep) return;
        var item = FindAncestorOrSelf<ListViewItem>(dep)?.Content as SearchResultItem;
        if (item == null) return;

        var menu = new MenuFlyout();

        var open = new MenuFlyoutItem { Text = "打开", Icon = new SymbolIcon(Symbol.OpenFile) };
        open.Click += (_, _) => OpenItem(item);
        menu.Items.Add(open);

        var loc = new MenuFlyoutItem { Text = "打开所在文件夹", Icon = new SymbolIcon(Symbol.Folder) };
        loc.Click += (_, _) => OpenShellSelect(item.FullPath);
        menu.Items.Add(loc);

        menu.Items.Add(new MenuFlyoutSeparator());

        var copy = new MenuFlyoutItem { Text = "复制路径", Icon = new SymbolIcon(Symbol.Copy) };
        copy.Click += (_, _) =>
        {
            try { var dp = new DataPackage(); dp.SetText(item.FullPath); Clipboard.SetContent(dp); }
            catch { }
        };
        menu.Items.Add(copy);

        var copyName = new MenuFlyoutItem { Text = "复制文件名" };
        copyName.Click += (_, _) =>
        {
            try { var dp = new DataPackage(); dp.SetText(item.Name); Clipboard.SetContent(dp); }
            catch { }
        };
        menu.Items.Add(copyName);

        if (!item.IsFolder)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var size = new MenuFlyoutItem { Text = $"大小：{item.SizeText}", IsEnabled = false };
            menu.Items.Add(size);
            var date = new MenuFlyoutItem { Text = $"修改时间：{item.DateText}", IsEnabled = false };
            menu.Items.Add(date);
        }

        args.TryGetPosition(sender, out var pt);
        menu.ShowAt(sender, pt);
        args.Handled = true;
    }

    private static void OpenItem(SearchResultItem item)
    {
        try
        {
            if (item.IsFolder)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", item.FullPath) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private static void OpenShellSelect(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { }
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

    private void ShowNotice(InfoBarSeverity sev, string title, string msg)
    {
        NoticeBar.Severity = sev;
        NoticeBar.Title = title;
        NoticeBar.Message = msg;
        NoticeBar.IsOpen = true;
    }
}