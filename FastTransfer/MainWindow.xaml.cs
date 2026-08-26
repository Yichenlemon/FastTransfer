using FastTransfer.Services;
using FastTransfer.Views;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace FastTransfer;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // 现代 Windows 界面：Mica 材质 + 主题
        SystemBackdrop = new MicaBackdrop();
        RootGrid.RequestedTheme = GetInitialTheme();

        // 默认窗口尺寸（约 1240 x 800）
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            appWindow.Resize(new SizeInt32(1240, 820));
        }
        catch { }

        // 初始化导航：根据设置直接跳转到目标页，避免重复触发 SelectionChanged
        InitNavigation();
    }

    private void InitNavigation()
    {
        if (AppSettings.Current.UseFileManager)
        {
            Nav.SelectedItem = FileManagerNav;
            ContentFrame.Navigate(typeof(FileManagerPage));
        }
        else
        {
            Nav.SelectedItem = TransferNav;
            ContentFrame.Navigate(typeof(TransferPage));
        }
    }

    private static ElementTheme GetInitialTheme()
    {
        var s = AppSettings.Current;
        if (s.UseSystemTheme) return ElementTheme.Default;
        return s.Theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    /// <summary>切换到“传输”页（设备页选择目标设备后调用）。</summary>
    public void NavigateToTransfer()
    {
        if (Nav.SelectedItem is NavigationViewItem { Tag: "transfer" })
        {
            if (ContentFrame.CurrentSourcePageType != typeof(TransferPage))
                ContentFrame.Navigate(typeof(TransferPage));
        }
        else
        {
            Nav.SelectedItem = TransferNav;
        }
    }

    /// <summary>依据 UI 形态设置导航到首页（文件管理器 or 队列式传输）。设置保存后调用。</summary>
    public void ApplyUiMode()
    {
        if (AppSettings.Current.UseFileManager)
        {
            Nav.SelectedItem = FileManagerNav;
            ContentFrame.Navigate(typeof(FileManagerPage));
        }
        else
        {
            Nav.SelectedItem = TransferNav;
            ContentFrame.Navigate(typeof(TransferPage));
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is not string tag) return;
        Type page = tag switch
        {
            "transfer" => typeof(TransferPage),
            "devices" => typeof(DevicesPage),
            "settings" => typeof(SettingsPage),
            "filemanager" => typeof(FileManagerPage),
            "rename" => typeof(RenameToolPage),
            "automation" => typeof(AutomationPage),
            "search" => typeof(SearchPage),
            _ => AppSettings.Current.UseFileManager ? typeof(FileManagerPage) : typeof(TransferPage)
        };
        try
        {
            if (ContentFrame.CurrentSourcePageType != page)
                ContentFrame.Navigate(page);
        }
        catch (Exception ex)
        {
            AppLog.Error("Nav", ex, $"导航到 {page.Name} 失败");
        }
    }
}
