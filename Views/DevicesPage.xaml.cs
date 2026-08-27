using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace FastTransfer.Views;

/// <summary>
/// 设备管理页：真实列出 ADB / MTP 设备（DeviceService 枚举），改名存库、标记传输方式，
/// 点选设备将其交给全局 DeviceService.SelectedDevice，并可经 AdbProvider 真实 push 本地文件到设备。
/// 所有事件 try-catch + InfoBar。
/// </summary>
public sealed partial class DevicesPage : Page
{
    /// <summary>供 x:Bind 读取设置（MTP 开关）。</summary>
    public Services.AppSettings AppSettingsCurrent { get; } = Services.AppSettings.Current;

    private readonly ObservableCollection<DeviceVm> _vms = new();
    private DeviceVm? _selected;
    private bool _busy;

    public DevicesPage()
    {
        InitializeComponent();
        DeviceList.ItemsSource = _vms;
        BuildTransportOptions();

        DeviceService.Current.DevicesChanged += OnDevicesChanged;
        Loaded += OnLoaded;
        Unloaded += (_, _) => DeviceService.Current.DevicesChanged -= OnDevicesChanged;
    }

    private void BuildTransportOptions()
    {
        TransportBox.Items.Clear();
        foreach (DeviceTransport t in Enum.GetValues<DeviceTransport>())
        {
            if (t == DeviceTransport.Local) continue; // 本机除外
            TransportBox.Items.Add(new ComboBoxItem { Content = LabelOf(t), Tag = t });
        }
        TransportBox.SelectedIndex = 0;
    }

    private static string LabelOf(DeviceTransport t) => t switch
    {
        DeviceTransport.Adb => "ADB",
        DeviceTransport.Mtp => "MTP",
        DeviceTransport.Network => "网络",
        _ => t.ToString()
    };

    private void OnLoaded(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    private void OnDevicesChanged() => DispatcherQueue.TryEnqueue(() => _ = ReloadListAsync());

    private async Task RefreshAsync()
    {
        try
        {
            RefreshBtn.IsEnabled = false;
            await DeviceService.Current.RefreshAsync();
            await ReloadListAsync();
            ShowRefreshResult();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { RefreshBtn.IsEnabled = true; }
    }

    private Task ReloadListAsync()
    {
        try
        {
            var keepSerial = _selected?.Device.Serial;
            _vms.Clear();
            foreach (var d in DeviceService.Current.Devices)
                _vms.Add(new DeviceVm(d));
            _selected = null;

            if (!string.IsNullOrEmpty(keepSerial))
            {
                var keep = _vms.FirstOrDefault(x => x.Device.Serial == keepSerial);
                if (keep != null) DeviceList.SelectedItem = keep;
            }
            if (_selected == null && _vms.Count > 0) DeviceList.SelectedItem = _vms[0];
            if (_vms.Count == 0) ClearDetails();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        return Task.CompletedTask;
    }

    private void ShowRefreshResult()
    {
        if (!DeviceService.Current.AdbAvailable)
        {
            DeviceInfo.Severity = InfoBarSeverity.Error;
            DeviceInfo.Title = "ADB 不可用";
            DeviceInfo.Message = DeviceService.Current.AdbError;
            DeviceInfo.IsOpen = true;
        }
        else if (_vms.Count == 0)
        {
            DeviceInfo.Severity = InfoBarSeverity.Informational;
            DeviceInfo.Title = "未检测到设备";
            DeviceInfo.Message = "请确认 adb 平台工具已安装、设备开启 USB 调试或已启用 MTP。";
            DeviceInfo.IsOpen = true;
        }
        else
        {
            DeviceInfo.Severity = InfoBarSeverity.Success;
            DeviceInfo.Title = "已刷新";
            DeviceInfo.Message = $"共 {_vms.Count} 台设备。";
            DeviceInfo.IsOpen = true;
        }
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    private void OnMtpToggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy) return;
            _busy = true;
            AppSettings.Current.EnableMtp = MtpSwitch.IsOn;
            _busy = false;
            _ = RefreshAsync();
        }
        catch (Exception ex) { _busy = false; ShowError(ex.Message); }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            _selected = DeviceList.SelectedItem as DeviceVm;
            if (_selected == null) { ClearDetails(); return; }

            var d = _selected.Device;
            DeviceService.SelectedDevice = d; // 交给传输页等全局消费

            DetailTitleText.Text = d.DisplayName;
            SerialText.Text = "序列号: " + (string.IsNullOrWhiteSpace(d.Serial) ? "—" : d.Serial);
            ChannelText.Text = "传输方式: " + d.TransportLabel;
            CapacityText.Text = d.TotalBytes <= 0
                ? "容量: 未知（未读取到）"
                : $"容量: 可用 {d.FreeHuman} / 共 {d.TotalHuman}";
            RootPathText.Text = "根路径: " + (string.IsNullOrWhiteSpace(d.RootPath) ? "未知" : d.RootPath);
            StatusDetailText.Text = "状态: " + StatusOf(d);
            AliasBox.Text = d.Alias;

            SelectTransport(d.Transport);
            SendBtn.IsEnabled = d.Transport == DeviceTransport.Adb && d.IsConnected && d.IsAuthorized && !string.IsNullOrWhiteSpace(d.Serial);

            DetailPanel.Visibility = Visibility.Visible;
            NoSelectionText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static string StatusOf(Device d)
        => !d.IsConnected ? "未连接" : d.IsAuthorized ? "已连接 · 已授权" : "已连接 · 未授权";

    private void SelectTransport(DeviceTransport t)
    {
        for (int i = 0; i < TransportBox.Items.Count; i++)
        {
            if (TransportBox.Items[i] is ComboBoxItem it && it.Tag is DeviceTransport tag && tag == t)
            { TransportBox.SelectedIndex = i; return; }
        }
        TransportBox.SelectedIndex = -1;
    }

    private void ClearDetails()
    {
        DeviceService.SelectedDevice = null;
        _selected = null;
        DetailPanel.Visibility = Visibility.Collapsed;
        NoSelectionText.Visibility = Visibility.Visible;
        DetailTitleText.Text = "未选择设备";
    }

    private void OnTransportChanged(object sender, SelectionChangedEventArgs e) { /* 由保存按钮统一应用 */ }

    private void OnSaveAlias(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selected == null) return;
            _selected.Device.Alias = AliasBox.Text.Trim();
            PersistSelected();
            _selected.Raise(nameof(DeviceVm.DisplayName));
            DetailTitleText.Text = _selected.DisplayName;
            ShowInfo("已保存别名", $"当前显示为 {_selected.DisplayName}");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnSaveTransport(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selected == null) return;
            if (TransportBox.SelectedItem is not ComboBoxItem it || it.Tag is not DeviceTransport t)
                { ShowInfo("未选择传输方式", "请从下拉框选择一种传输方式后保存。"); return; }
            if (t == DeviceTransport.Local) { ShowError("本机不能作为设备的传输方式。"); return; }

            _selected.Device.Transport = t;
            PersistSelected();
            _selected.Raise(nameof(DeviceVm.TransportLabel));
            ShowInfo("已保存传输方式", $"{_selected.DisplayName} → {t}");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void PersistSelected()
    {
        if (_selected == null) return;
        DatabaseService.Current.UpsertDevice(_selected.Device);
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selected == null) return;
            if (_selected.Device.Transport != DeviceTransport.Adb)
                { ShowError("仅 ADB 设备支持直接发送。"); return; }

            var picker = new FileOpenPicker { ViewMode = PickerViewMode.List };
            picker.FileTypeFilter.Add("*");
            InitWindow(picker);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            SendBtn.IsEnabled = false;
            DeviceInfo.Severity = InfoBarSeverity.Informational;
            DeviceInfo.Title = "正在发送";
            DeviceInfo.Message = $"正在 push {file.Name} …";
            DeviceInfo.IsOpen = true;

            var target = await DeviceService.Current.SendLocalFileToDeviceAsync(_selected.Device, file.Path, CancellationToken.None);

            DeviceInfo.Severity = InfoBarSeverity.Success;
            DeviceInfo.Title = "发送完成";
            DeviceInfo.Message = $"已送达: {target}";
            DeviceInfo.IsOpen = true;
        }
        catch (Exception ex) { ShowError("发送失败: " + ex.Message); }
        finally { if (_selected != null) SendBtn.IsEnabled = _selected.Device.Transport == DeviceTransport.Adb; }
    }

    private static void InitWindow(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    private void ShowInfo(string title, string msg)
    {
        DeviceInfo.Severity = InfoBarSeverity.Informational;
        DeviceInfo.Title = title;
        DeviceInfo.Message = msg;
        DeviceInfo.IsOpen = true;
    }

    private void ShowError(string msg)
    {
        AppLog.Error("DevicesPage", "操作失败: " + msg);
        DeviceInfo.Severity = InfoBarSeverity.Error;
        DeviceInfo.Title = "操作失败";
        DeviceInfo.Message = msg;
        DeviceInfo.IsOpen = true;
    }
}

/// <summary>设备列表项 + 详情绑定的视图模型。</summary>
public sealed class DeviceVm : INotifyPropertyChanged
{
    public Device Device { get; }
    public DeviceVm(Device device) => Device = device;

    public string DisplayName => Device.DisplayName;
    public string TransportLabel => Device.TransportLabel;
    public string SubText => string.IsNullOrWhiteSpace(Device.RootPath)
        ? $"容量未知 · {Device.Serial}"
        : $"{Device.FreeHuman} 可用 / {Device.TotalHuman}";
    public string StatusText => !Device.IsConnected ? "未连接" : Device.IsAuthorized ? "已连接 · 已授权" : "已连接 · 未授权";

    public void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public event PropertyChangedEventHandler? PropertyChanged;
}