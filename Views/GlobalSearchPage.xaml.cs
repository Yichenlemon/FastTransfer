using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;

namespace FastTransfer.Views;

public sealed partial class GlobalSearchPage : Page
{
    private sealed class FilterOption
    {
        public string Label = "";
        public string Value = "";
        public FilterOption(string label, string value) { Label = label; Value = value; }
    }

    private readonly ObservableCollection<ResultVm> _results = new();
    private string _query = "";
    private string _typeFilter = "all";
    private long _minSize;
    private DateTime _minTime = DateTime.MinValue;
    private string? _deviceId;
    private readonly System.Threading.CancellationTokenSource _debounceCts = new();

    // 排序状态
    private string _sortCol = "";    // "Name", "Size", "Modified"
    private bool _sortAsc = true;
    private FontIcon?[] _sortIcons = null!;

    public GlobalSearchPage()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
        _sortIcons = new[] { SortIconName, SortIconSize, SortIconModified };
        TypeCombo.Items.Add(new ComboBoxItem { Content = "全部", Tag = "all" });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "文件", Tag = "file" });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "目录", Tag = "dir" });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "可执行(exe)", Tag = ".exe" });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "文档(doc/docx/pdf)", Tag = "docs" });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "图片", Tag = "img" });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "视频/音频", Tag = "media" });
        TypeCombo.SelectedIndex = 0;

        SizeCombo.Items.Add(new ComboBoxItem { Content = "大小:全部", Tag = "0" });
        SizeCombo.Items.Add(new ComboBoxItem { Content = "> 1 MB", Tag = "1048576" });
        SizeCombo.Items.Add(new ComboBoxItem { Content = "> 10 MB", Tag = "10485760" });
        SizeCombo.Items.Add(new ComboBoxItem { Content = "> 100 MB", Tag = "104857600" });
        SizeCombo.Items.Add(new ComboBoxItem { Content = "> 1 GB", Tag = "1073741824" });
        SizeCombo.SelectedIndex = 0;

        TimeCombo.Items.Add(new ComboBoxItem { Content = "时间:全部", Tag = "0" });
        TimeCombo.Items.Add(new ComboBoxItem { Content = "今天", Tag = "1" });
        TimeCombo.Items.Add(new ComboBoxItem { Content = "近 7 天", Tag = "7" });
        TimeCombo.Items.Add(new ComboBoxItem { Content = "近 30 天", Tag = "30" });
        TimeCombo.Items.Add(new ComboBoxItem { Content = "近 1 年", Tag = "365" });
        TimeCombo.SelectedIndex = 0;

        SearchIndexService.Current.StateChanged += o =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                Busy.IsActive = o.Running;
                CountText.Text = o.Running ? $"索引中…{o.Scanned:N0} 项 / {FileEntry.HumanizeBytes(o.TotalBytes)}" : $"已索引 {o.Scanned:N0} 项 / {FileEntry.HumanizeBytes(o.TotalBytes)}";
                // 更新进度条：实时显示扫描项数（非 indeterminate，展示实际进展）
                if (o.Running)
                {
                    ProgressPanel.Visibility = Visibility.Visible;
                    ScanProgress.IsIndeterminate = false;
                    // 每 1000 项为一段，让进度条有视觉移动感
                    double pct = (o.Scanned % 1000) / 10.0;
                    ScanProgress.Value = pct;
                    // 显示当前扫描根目录 + 文件数
                    ScanProgressText.Text = $"{o.Scanned:N0} 项 | {FileEntry.HumanizeBytes(o.TotalBytes)}";
                    ScanRootText.Text = o.Root ?? "准备中…";
                }
                else
                {
                    ProgressPanel.Visibility = Visibility.Collapsed;
                }
                if (!string.IsNullOrEmpty(o.LastError)) ShowError(o.LastError);
            });
        };

        Loaded += (_, _) =>
        {
            try
            {
                PopulateDeviceCombo();
                CountText.Text = $"已索引 {DatabaseService.Current.CountIndex()} 项";
                UpdateBusyUi();
                Refresh();
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };

        // 设备列表变化时刷新 ComboBox
        DeviceService.Current.DevicesChanged += () =>
        {
            DispatcherQueue.TryEnqueue(PopulateDeviceCombo);
        };
    }

    private static void InitPicker(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    private void OnPickRoots(object sender, RoutedEventArgs e)
    {
        try
        {
            var roots = LoadRoots();
            if (roots.Count == 0) return;
            // 建立/重建：清空索引全量扫描
            _ = SearchIndexService.Current.RebuildAsync(roots);
            UpdateBusyUi();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnResume(object sender, RoutedEventArgs e)
    {
        try
        {
            var roots = LoadRoots();
            if (roots.Count == 0) return;
            // 继续：跳过已完成根，续扫剩余（INSERT-OR-IGNORE 去重，不丢失进度）
            _ = SearchIndexService.Current.ResumeAsync(roots);
            UpdateBusyUi();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        try { SearchIndexService.Current.Cancel(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnClearIndex(object sender, RoutedEventArgs e)
    {
        try
        {
            DatabaseService.Current.ClearSearchIndex();
            DatabaseService.Current.SetSetting("IndexCompletedRoots", "");
            _results.Clear();
            CountText.Text = "已清空索引";
            SearchIndexService.Current.ResetProgress();
            UpdateBusyUi();
            AppLog.Info("Search", "索引已清空");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static List<string> LoadRoots()
    {
        var roots = new List<string>();
        var saved = DatabaseService.Current.GetSetting("IndexRoots");
        if (!string.IsNullOrWhiteSpace(saved))
            foreach (var r in saved.Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (!roots.Contains(r, StringComparer.OrdinalIgnoreCase)) roots.Add(r);
        return roots;
    }

    private void UpdateBusyUi()
    {
        bool running = SearchIndexService.Current.IsRunning;
        Busy.IsActive = running;
        CancelBtn.IsEnabled = running;
        ContinueBtn.IsEnabled = !running && !string.IsNullOrWhiteSpace(DatabaseService.Current.GetSetting("IndexRoots"));
    }

    private void OnQueryChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _query = sender.Text?.Trim() ?? "";
        Refresh();
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        _typeFilter = (TypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _minSize = long.TryParse((SizeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var s) ? s : 0;
        var days = int.TryParse((TimeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var d) ? d : 0;
        _minTime = days > 0 ? DateTime.Now.AddDays(-days) : DateTime.MinValue;
        Refresh();
    }

    private void PopulateDeviceCombo()
    {
        var selected = DeviceCombo.SelectedItem is ComboBoxItem cbi ? cbi.Tag?.ToString() : null;
        DeviceCombo.Items.Clear();
        DeviceCombo.Items.Add(new ComboBoxItem { Content = "所有设备", Tag = "" });
        foreach (var d in DeviceService.Current.Devices)
        {
            DeviceCombo.Items.Add(new ComboBoxItem { Content = d.DisplayName, Tag = d.Id });
        }
        // 恢复之前的选择
        for (int i = 0; i < DeviceCombo.Items.Count; i++)
        {
            if (DeviceCombo.Items[i] is ComboBoxItem item && item.Tag?.ToString() == selected)
            {
                DeviceCombo.SelectedIndex = i;
                return;
            }
        }
        DeviceCombo.SelectedIndex = 0;
    }

    private void OnDeviceFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        _deviceId = (DeviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (string.IsNullOrEmpty(_deviceId)) _deviceId = null;
        Refresh();
    }

    private void Refresh()
    {
        _results.Clear();
        IReadOnlyList<(string Path, long Size, DateTime Modified, string Type, string? Hash)> rows;
        try
        {
            // 大小/时间过滤器下推到 SQL；类型因需按扩展名细分，仍由 SQL 预过滤 Type + 内存精查扩展名。
            rows = DatabaseService.Current.QueryIndex(_query, _minSize, _minTime, null, 8000, _deviceId);
        }
        catch { return; }

        foreach (var row in rows.Where(r => MatchesType(r)))
        {
            _results.Add(new ResultVm
            {
                Path = row.Path,
                Name = System.IO.Path.GetFileName(row.Path),
                SizeBytes = row.Size,
                SizeText = FileEntry.HumanizeBytes(row.Size),
                Modified = row.Modified,
                ModifiedText = row.Modified == default ? "-" : row.Modified.ToString("yyyy-MM-dd HH:mm"),
                IsDirectory = false
            });
        }
        ResultList.ScrollIntoView(_results.Count > 0 ? _results[0] : null);
        CountText.Text = $"{_results.Count} 个结果";
    }

    private bool MatchesType((string Path, long Size, DateTime Modified, string Type, string? Hash) r)
    {
        string ext = System.IO.Path.GetExtension(r.Path)?.ToLowerInvariant() ?? "";
        return _typeFilter switch
        {
            "all" => true,
            "file" => true,
            "dir" => false,
            ".exe" => ext == ".exe",
            "docs" => ext is ".doc" or ".docx" or ".pdf" or ".txt" or ".md",
            "img" => ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg",
            "media" => ext is ".mp4" or ".mkv" or ".avi" or ".mov" or ".mp3" or ".wav" or ".flac",
            _ => true
        };
    }

    private void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        try
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not ResultVm vm) return;
            OpenLocation(vm.Path);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnItemClick(object sender, ItemClickEventArgs e) { /* 单击选中即可 */ }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 无额外动作；选中项用于右键/复制
    }

    private void OpenLocation(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError($"打开所在位置失败: {ex.Message}"); }
    }

    private void ShowError(string msg)
    {
        PageInfo.Severity = InfoBarSeverity.Error;
        PageInfo.Message = msg;
        PageInfo.IsOpen = true;
    }

    #region 排序

    private void OnHeaderTapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            if (sender is not Grid g || g.Tag is not string col) return;
            // 切换方向
            if (_sortCol == col)
                _sortAsc = !_sortAsc;
            else
            {
                _sortCol = col;
                _sortAsc = true;
            }
            UpdateSortIcons();
            ApplySort();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void UpdateSortIcons()
    {
        for (int i = 0; i < _sortIcons.Length; i++)
        {
            if (_sortIcons[i] == null) continue;
            _sortIcons[i]!.Visibility = Visibility.Collapsed;
        }
        FontIcon? target = _sortCol switch
        {
            "Name" => SortIconName,
            "Size" => SortIconSize,
            "Modified" => SortIconModified,
            _ => null
        };
        if (target != null)
        {
            target.Glyph = _sortAsc ? "\uE74A" : "\uE74B";
            target.Visibility = Visibility.Visible;
        }
    }

    private void ApplySort()
    {
        if (_results.Count == 0) return;
        var sorted = _sortCol switch
        {
            "Name" => _sortAsc
                ? _results.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList()
                : _results.OrderByDescending(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            "Size" => _sortAsc
                ? _results.OrderBy(r => r.SizeBytes).ToList()
                : _results.OrderByDescending(r => r.SizeBytes).ToList(),
            "Modified" => _sortAsc
                ? _results.OrderBy(r => r.Modified).ToList()
                : _results.OrderByDescending(r => r.Modified).ToList(),
            _ => _results.ToList()
        };
        _results.Clear();
        foreach (var r in sorted) _results.Add(r);
    }

    #endregion

    #region 右键菜单

    private void OnOpenFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var sel = ResultList.SelectedItems.OfType<ResultVm>().FirstOrDefault();
            if (sel != null && !string.IsNullOrEmpty(sel.Path))
            {
                if (System.IO.File.Exists(sel.Path))
                {
                    Process.Start(new ProcessStartInfo(sel.Path) { UseShellExecute = true });
                }
                else if (System.IO.Directory.Exists(sel.Path))
                {
                    Process.Start("explorer.exe", sel.Path);
                }
            }
        }
        catch (Exception ex) { ShowError($"打开文件失败: {ex.Message}"); }
    }

    private void OnOpenWithClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var sel = ResultList.SelectedItems.OfType<ResultVm>().FirstOrDefault();
            if (sel != null && !string.IsNullOrEmpty(sel.Path) && System.IO.File.Exists(sel.Path))
            {
                Process.Start(new ProcessStartInfo("openwith.exe", $"\"{sel.Path}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex) { ShowError($"打开方式失败: {ex.Message}"); }
    }

    private void OnCutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = ResultList.SelectedItems.OfType<ResultVm>().Select(r => r.Path).ToList();
            if (paths.Count == 0) return;
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(string.Join(Environment.NewLine, paths));
            // 标记为剪切操作（通过自定义格式，标准 DataPackage 不支持直接标记剪切）
            dp.Properties.Title = "FastTransferCut";
            dp.Properties.Description = "剪切操作";
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            ShowInfo($"已剪切 {paths.Count} 个文件到剪贴板");
        }
        catch (Exception ex) { ShowError($"剪切失败: {ex.Message}"); }
    }

    private void OnDeleteFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var selected = ResultList.SelectedItems.OfType<ResultVm>().ToList();
            if (selected.Count == 0) return;

            var msg = selected.Count == 1
                ? $"确定要删除「{selected[0].Name}」吗？\n此操作将文件移至回收站。"
                : $"确定要删除选中的 {selected.Count} 个文件吗？\n此操作将文件移至回收站。";

            var dialog = new ContentDialog
            {
                Title = "确认删除",
                Content = msg,
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };
            _ = DeleteWithConfirmAsync(dialog, selected);
        }
        catch (Exception ex) { ShowError($"删除文件失败: {ex.Message}"); }
    }

    private async Task DeleteWithConfirmAsync(ContentDialog dialog, List<ResultVm> items)
    {
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        int ok = 0, fail = 0;
        foreach (var vm in items)
        {
            try
            {
                if (System.IO.File.Exists(vm.Path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        vm.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    ok++;
                }
                else if (System.IO.Directory.Exists(vm.Path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                        vm.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    ok++;
                }
            }
            catch { fail++; }
        }

        if (ok > 0)
        {
            // 从结果列表移除已删除项
            foreach (var vm in items.Where(i => ok > 0))
                _results.Remove(vm);
            CountText.Text = $"{_results.Count} 个结果";
            ShowInfo($"已删除 {ok} 个文件{(fail > 0 ? $"，{fail} 个失败" : "")}");
        }
        else
        {
            ShowError($"删除失败（{fail} 个文件）");
        }
    }

    private void OnPropertiesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var sel = ResultList.SelectedItems.OfType<ResultVm>().FirstOrDefault();
            if (sel == null) return;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"文件名: {sel.Name}");
            sb.AppendLine($"路径: {sel.Path}");
            sb.AppendLine($"大小: {sel.SizeText} ({sel.SizeBytes:N0} 字节)");
            sb.AppendLine($"修改时间: {sel.ModifiedText}");
            sb.AppendLine($"类型: {(sel.IsDirectory ? "目录" : "文件")}");

            if (System.IO.File.Exists(sel.Path))
            {
                var fi = new System.IO.FileInfo(sel.Path);
                try
                {
                    sb.AppendLine($"创建时间: {fi.CreationTime:yyyy-MM-dd HH:mm}");
                    if (fi.Attributes != System.IO.FileAttributes.Normal)
                        sb.AppendLine($"属性: {fi.Attributes}");
                }
                catch { }
            }

            var dlg = new ContentDialog
            {
                Title = "属性",
                Content = sb.ToString().TrimEnd(),
                CloseButtonText = "关闭",
                XamlRoot = this.XamlRoot
            };
            _ = dlg.ShowAsync();
        }
        catch (Exception ex) { ShowError($"获取属性失败: {ex.Message}"); }
    }

    private void ShowInfo(string msg)
    {
        PageInfo.Severity = InfoBarSeverity.Success;
        PageInfo.Message = msg;
        PageInfo.IsOpen = true;
    }

    private void OnOpenLocationClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var sel = ResultList.SelectedItems.OfType<ResultVm>().FirstOrDefault();
            if (sel != null) OpenLocation(sel.Path);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = string.Join(Environment.NewLine,
                ResultList.SelectedItems.OfType<ResultVm>().Select(r => r.Path));
            if (!string.IsNullOrEmpty(paths))
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(paths);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnCopyNameClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var names = string.Join(Environment.NewLine,
                ResultList.SelectedItems.OfType<ResultVm>().Select(r => r.Name));
            if (!string.IsNullOrEmpty(names))
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(names);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var lines = ResultList.SelectedItems.OfType<ResultVm>()
                .Select(r => $"{r.Path}\t{r.SizeText}\t{r.ModifiedText}");
            var text = string.Join(Environment.NewLine, lines);
            if (!string.IsNullOrEmpty(text))
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        try { ResultList.SelectAll(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion
}

/// <summary>全局搜索结果行（顶层类，供 XAML x:DataType 编译绑定引用）。</summary>
public sealed class ResultVm
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public long SizeBytes { get; init; }
    public required string SizeText { get; init; }
    public DateTime Modified { get; init; }
    public required string ModifiedText { get; init; }
    public required bool IsDirectory { get; init; }
    public string Glyph => IsDirectory ? "\uE8B7" : "\uE8A5";
}