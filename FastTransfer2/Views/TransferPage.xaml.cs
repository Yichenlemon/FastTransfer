using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace FastTransfer.Views;

/// <summary>传输队列页：方向选择、添加来源/目标、实时队列、历史、完成报告。所有事件皆 try-catch + InfoBar 报错。</summary>
public sealed partial class TransferPage : Page
{
    private readonly ObservableCollection<TransferItemVm> _items = new();
    private readonly ObservableCollection<HistoryRowVm> _history = new();
    private readonly HashSet<string> _startedHere = new();

    public TransferPage()
    {
        InitializeComponent();
        TransferList.ItemsSource = _items;
        HistoryList.ItemsSource = _history;
        SourceChannelBox.SelectedIndex = 0;
        TargetChannelBox.SelectedIndex = 0;

        TransferEngine.Current.ProgressChanged += OnProgress;
        TransferEngine.Current.TaskStatusChanged += OnStatus;
        Loaded += (_, _) => RefreshHistory();
    }

    private void OnProgress(Models.TransferTask t)
    {
        // 引擎可能在后台线程触发，切到 UI 线程。
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                var vm = _items.FirstOrDefault(x => x.Task.Id == t.Id);
                vm?.Refresh();
            }
            catch (Exception ex) { ShowError(ex.Message); }
        });
    }

    private void OnStatus(Models.TransferTask t)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var vm = _items.FirstOrDefault(x => x.Task.Id == t.Id);
                vm?.Refresh();
                if (_startedHere.Contains(t.Id) &&
                    t.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Canceled)
                {
                    _startedHere.Remove(t.Id);
                    if (t.Status != TransferStatus.Canceled) await ShowReportAsync(t);
                }
                if (t.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Canceled)
                    RefreshHistory();
            }
            catch (Exception ex) { ShowError(ex.Message); }
        });
    }

    #region 添加任务

    private static DeviceTransport TransportOf(int idx) => idx switch { 1 => DeviceTransport.Adb, 2 => DeviceTransport.Mtp, _ => DeviceTransport.Local };

    private static TransferDirection DirectionOf(DeviceTransport s, DeviceTransport d)
    {
        if (s == DeviceTransport.Local && d == DeviceTransport.Local) return TransferDirection.LocalToLocal;
        if (s == DeviceTransport.Local) return TransferDirection.LocalToDevice;
        if (d == DeviceTransport.Local) return TransferDirection.DeviceToLocal;
        return TransferDirection.DeviceToDevice;
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        try
        {
            var src = SourceBox.Text.Trim();
            var tgt = TargetBox.Text.Trim();
            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(tgt))
            {
                ShowError("来源与目标路径都不能为空。");
                return;
            }
            var srcT = TransportOf(SourceChannelBox.SelectedIndex);
            var dstT = TransportOf(TargetChannelBox.SelectedIndex);
            var task = new Models.TransferTask
            {
                Source = src,
                Target = tgt,
                Operation = OpToggle.IsOn ? TransferOperation.Move : TransferOperation.Copy,
                Direction = DirectionOf(srcT, dstT),
                Provider = $"{srcT}:{dstT}"
            };
            var vm = new TransferItemVm(task);
            _items.Add(vm);
            _startedHere.Add(task.Id);
            _ = TransferEngine.Current.StartAsync(task);
            TransferInfo.Severity = InfoBarSeverity.Success;
            TransferInfo.Title = "已加入传输";
            TransferInfo.Message = $"{src} → {tgt}";
            TransferInfo.IsOpen = true;
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnRunClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is TransferItemVm vm)
                _ = TransferEngine.Current.StartAsync(vm.Task);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is TransferItemVm vm)
                TransferEngine.Current.Pause(vm.Task.Id);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is TransferItemVm vm)
                TransferEngine.Current.Cancel(vm.Task.Id);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnHistoryAdopt(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is not HistoryRowVm h) return;
            SourceBox.Text = h.Source;
            TargetBox.Text = h.Target;
            ApplyChannels(h.DeviceChannel);
            TransferInfo.Severity = InfoBarSeverity.Informational;
            TransferInfo.Title = "已载入历史任务";
            TransferInfo.Message = "可调整后点击“加入传输”。";
            TransferInfo.IsOpen = true;
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void ApplyChannels(string? channelSpec)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(channelSpec)) return;
            var p = channelSpec.Split(':');
            if (p.Length >= 2)
                AssignChannel(SourceChannelBox, p[0]);
            if (p.Length >= 1)
                AssignChannel(TargetChannelBox, p.Length >= 2 ? p[1] : p[0]);
        }
        catch { /* 解析失败保持默认 */ }
    }

    private static void AssignChannel(ComboBox box, string name)
    {
        var idx = name.Trim().ToLowerInvariant() switch
        {
            "adb" => 1,
            "mtp" => 2,
            _ => 0
        };
        if (box.Items.Count > idx) box.SelectedIndex = idx;
    }

    #endregion

    #region 浏览

    private async void OnSourceFolder(object sender, RoutedEventArgs e)
    {
        try { var p = await PickFolderAsync(); if (p != null) SourceBox.Text = p; }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private async void OnSourceFile(object sender, RoutedEventArgs e)
    {
        try { var p = await PickFileAsync(); if (p != null) SourceBox.Text = p; }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private async void OnTargetFolder(object sender, RoutedEventArgs e)
    {
        try { var p = await PickFolderAsync(); if (p != null) TargetBox.Text = p; }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private async void OnTargetFile(object sender, RoutedEventArgs e)
    {
        try { var p = await PickFileAsync(); if (p != null) TargetBox.Text = p; }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitWindow(picker);
        var f = await picker.PickSingleFolderAsync();
        return f?.Path;
    }

    private static async Task<string?> PickFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        InitWindow(picker);
        var f = await picker.PickSingleFileAsync();
        return f?.Path;
    }

    private static void InitWindow(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    #endregion

    #region 历史与完成报告

    private void RefreshHistory()
    {
        try
        {
            _history.Clear();
            foreach (var h in DatabaseService.Current.QueryTransferHistory(limit: 60))
            {
                _history.Add(new HistoryRowVm(
                    h.Id, h.Source, h.Target, h.Status, h.Bytes, h.Count, h.StartedAt, h.DurationMs, h.DeviceId));
            }
        }
        catch (Exception ex) { AppLog.Error("TransferPage", ex, "刷新传输历史失败"); }
    }

    private async Task ShowReportAsync(Models.TransferTask t)
    {
        try
        {
            var failures = string.IsNullOrWhiteSpace(t.Error) ? "无" : t.Error;
            var text = $"文件数: {t.FileCount}\n总字节: {Models.FileEntry.HumanizeBytes(t.TransferredBytes)}\n" +
                       $"峰值速度: {Models.FileEntry.HumanizeBytes(t.PeakSpeedBps)}/s\n" +
                       $"状态: {t.Status}\n失败清单: {failures}";
            var dlg = new ContentDialog
            {
                Title = "传输完成",
                Content = text,
                CloseButtonText = "确定",
                XamlRoot = XamlRoot
            };
            await dlg.ShowAsync();
        }
        catch (Exception ex) { AppLog.Error("TransferPage", ex, "显示完成报告失败"); }
    }

    private void ShowError(string msg)
    {
        AppLog.Error("TransferPage", "操作失败: " + msg);
        TransferInfo.Severity = InfoBarSeverity.Error;
        TransferInfo.Title = "操作失败";
        TransferInfo.Message = msg;
        TransferInfo.IsOpen = true;
    }

    #endregion
}

/// <summary>队列项视图模型。</summary>
public sealed class TransferItemVm : INotifyPropertyChanged
{
    public Models.TransferTask Task { get; }

    public TransferItemVm(Models.TransferTask task) { Task = task; }

    public string Id => Task.Id;
    public string NameText { get { try { return System.IO.Path.GetFileName(Task.Source.TrimEnd('/', '\\')); } catch { return Task.Source; } } }
    public string SubText => $"{Task.Source}  →  {Task.Target}";
    public string StatusText => Task.Status.ToString();
    public double Progress => Task.Progress < 0 ? 0 : Task.Progress;
    public bool IsIndeterminate => Task.TotalBytes <= 0;
    public bool IsRunning => Task.Status == TransferStatus.Running;
    public bool CanStart => Task.Status is TransferStatus.Queued or TransferStatus.Paused or TransferStatus.Failed;
    public string StartLabel => Task.Status switch { TransferStatus.Paused => "继续", TransferStatus.Failed => "重试", _ => "开始" };
    public Visibility RunVisibility => CanStart ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CtrlVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public string TransferredHuman => $"{Models.FileEntry.HumanizeBytes(Task.TransferredBytes)} / {Models.FileEntry.HumanizeBytes(Task.TotalBytes)}";
    public string SpeedHuman => Task.SpeedBps > 0 ? $"速度 {Models.FileEntry.HumanizeBytes(Task.SpeedBps)}/s" : string.Empty;
    public string PeakHuman => Task.PeakSpeedBps > 0 ? $"峰值 {Models.FileEntry.HumanizeBytes(Task.PeakSpeedBps)}/s" : string.Empty;

    public void Refresh()
    {
        Raise(nameof(Progress)); Raise(nameof(IsIndeterminate)); Raise(nameof(IsRunning));
        Raise(nameof(StatusText)); Raise(nameof(StartLabel)); Raise(nameof(RunVisibility)); Raise(nameof(CtrlVisibility));
        Raise(nameof(TransferredHuman)); Raise(nameof(SpeedHuman)); Raise(nameof(PeakHuman)); Raise(nameof(SubText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>历史行视图模型。</summary>
public sealed class HistoryRowVm
{
    public string Source { get; }
    public string Target { get; }
    public string? DeviceChannel { get; }
    public string PathText { get; }
    public string MetaText { get; }

    public HistoryRowVm(string id, string source, string target, string status,
        long bytes, long count, DateTime startedAt, long durationMs, string? deviceChannel)
    {
        Source = source;
        Target = target;
        DeviceChannel = deviceChannel;
        PathText = $"{source}  →  {target}";
        MetaText = $"{status} · {Models.FileEntry.HumanizeBytes(bytes)} · {count} 项 · {startedAt:yyyy-MM-dd HH:mm}  · 耗时 {durationMs / 1000.0:0.#}s";
    }
}