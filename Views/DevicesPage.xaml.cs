using System.Collections.Generic;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FastTransfer.Views;

/// <summary>设备页：枚举可移动磁盘与 MTP 设备，选择后跳转传输页。</summary>
public sealed partial class DevicesPage : Page
{
    private readonly DeviceService _deviceService = new();
    private readonly List<DeviceInfo> _devices = new();
    private DeviceInfo? _selected;

    public DevicesPage()
    {
        InitializeComponent();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        RefreshBtn.IsEnabled = false;
        try
        {
            var list = await Task.Run(() => _deviceService.GetDevices());
            _devices.Clear();
            _devices.AddRange(list);
            DeviceList.ItemsSource = null;
            DeviceList.ItemsSource = _devices;
            EmptyPanel.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _selected = null;
            SelectBtn.IsEnabled = false;
        }
        finally
        {
            RefreshBtn.IsEnabled = true;
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = DeviceList.SelectedItem as DeviceInfo;
        SelectBtn.IsEnabled = _selected != null;
    }

    private void OnSelect(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        App.PendingDevice = _selected;
        if (App.MainWindowInstance is MainWindow mw) mw.NavigateToTransfer();
    }
}
