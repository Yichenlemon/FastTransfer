using System;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FastTransfer;

public partial class App : Application
{
    public static Window? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();

        // 统一日志底座（Serilog 落盘）
        AppLog.Init();
        AppLog.Info("App", "FastTransfer 2.0 启动");

        // 四层全局异常（§3.5），杜绝未捕获闪退
        UnhandledException += (_, e) =>
        {
            AppLog.Error("App", e.Exception, "XAML 未处理异常");
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                AppLog.Error("App", ex, "CLR 未处理异常");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("App", e.Exception, "Task 未处理异常");
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // 数据层建库建表（幂等）
            DatabaseService.Current.Init();
            // 启动即播种右键菜单配置（否则依赖首次右键/进设置页才落库）
            MenuConfigService.Current.EnsureSeeded();
        }
        catch (Exception ex)
        {
            AppLog.Error("Database", ex, "启动数据库初始化失败");
        }

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
    }

    /// <summary>把设置主题应用到主窗口根元素。</summary>
    public static void ApplyTheme()
    {
        if (MainWindowInstance?.Content is not FrameworkElement fe) return;
        fe.RequestedTheme = MapTheme(AppSettings.Current);
    }

    public static ElementTheme MapTheme(AppSettings s)
    {
        return s.UseSystemTheme ? ElementTheme.Default
            : s.Theme switch
            {
                AppTheme.Light => ElementTheme.Light,
                AppTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
    }
}