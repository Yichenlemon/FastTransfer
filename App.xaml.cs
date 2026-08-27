using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;

namespace FastTransfer;

public partial class App : Application
{
    public static Window? MainWindowInstance { get; private set; }

    /// <summary>设备页选择的目标设备，传输页加载时消费。</summary>
    public static DeviceInfo? PendingDevice { get; set; }

    public App()
    {
        InitializeComponent();

        // 全局未捕获异常处理：记录日志，防止未捕获的 XAML/CLR 异常直接闪退
        UnhandledException += (_, e) =>
        {
            AppLog.Error("App", e.Exception, "XAML 未处理异常");
            e.Handled = true; // 阻止闪退，尽量保持应用运行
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
        // 启动即初始化 SQLite 数据库并迁移旧 JSON 数据（幂等，仅执行一次）
        try { DatabaseService.Current.EnsureMigrated(); }
        catch (Exception ex) { AppLog.Error("Database", ex, "启动数据库迁移失败"); }

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
    }

    /// <summary>把自定义主题枚举映射为 WinUI 主题并应用到主窗口。</summary>
    public static void ApplyTheme()
    {
        if (MainWindowInstance?.Content is not FrameworkElement fe) return;
        var s = AppSettings.Current;
        fe.RequestedTheme = s.UseSystemTheme ? ElementTheme.Default
            : s.Theme switch
            {
                AppTheme.Light => ElementTheme.Light,
                AppTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
    }
}
