using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FastTransfer.Views;

/// <summary>
/// 文件管理器宿主页：把左侧导航 + 双栏主体抽取为 FileBrowserFrame UserControl，
/// 本页作为多标签 TabView 容器（默认一标签，可新建/关闭；标签头显示当前目录名）。
/// 支持 Ctrl+W 关闭当前标签；标签会话（每标签左右路径）持久化到 SQLite，重启自动还原。
/// </summary>
public sealed partial class FileManagerPage : Page
{
    private const string SessionKey = "fm_tabs_v1";

    public FileManagerPage()
    {
        InitializeComponent();
        // Ctrl+W：关闭当前标签（Fluent 桌面惯例）
        var acc = new KeyboardAccelerator
        {
            Key = VirtualKey.W,
            Modifiers = VirtualKeyModifiers.Control,
        };
        acc.Invoked += (_, _) => { CloseSelectedTab(); };
        KeyboardAccelerators.Add(acc);

        RestoreSession();
        if (Tabs.TabItems.Count == 0) AddTab();
    }

    /// <summary>新建一个标签（内容为独立 FileBrowserFrame，标题绑定当前目录名）。</summary>
    private FileBrowserFrame AddTab()
    {
        var frame = new FileBrowserFrame();
        var header = new TextBlock { Text = frame.FrameTitle, TextTrimming = TextTrimming.CharacterEllipsis };
        frame.TitleChanged += () => header.Text = frame.FrameTitle;
        frame.FramePathChanged += PersistSession;
        var tab = new TabViewItem { Header = header, Content = frame };
        // 右键菜单
        tab.ContextFlyout = (MenuFlyout)Resources["TabContextMenu"];
        Tabs.TabItems.Add(tab);
        Tabs.SelectedItem = tab;
        return frame;
    }

    private void OnNewTabButton(object sender, RoutedEventArgs e) { AddTab(); PersistSession(); }
    private void OnAddTabClick(TabView sender, object args) { AddTab(); PersistSession(); }

    /// <summary>供 FileBrowserFrame 调用：在新建标签页中打开指定路径。</summary>
    public void AddTabWithPath(string path)
    {
        var frame = AddTab();
        frame.RestorePaths(path, path);
        PersistSession();
    }

    private void CloseSelectedTab()
    {
        if (Tabs.SelectedItem is TabViewItem tab) CloseTab(tab);
    }

    private void OnTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args) => CloseTab(args.Tab);

    private void CloseTab(TabViewItem tab)
    {
        if (tab.Content is FileBrowserFrame f) f.FramePathChanged -= PersistSession;
        Tabs.TabItems.Remove(tab);
        if (Tabs.TabItems.Count == 0 && IsLoaded) AddTab();   // 保留至少一个标签
        PersistSession();
    }

    /// <summary>关闭除当前标签外的所有标签。</summary>
    private void OnCloseOtherTabs(object sender, RoutedEventArgs e)
    {
        var sel = Tabs.SelectedItem as TabViewItem;
        var toClose = Tabs.TabItems.Where(t => t is TabViewItem tvi && tvi != sel).Cast<TabViewItem>().ToList();
        foreach (var t in toClose) CloseTab(t);
    }

    /// <summary>关闭全部标签并新建一个默认标签。</summary>
    private void OnCloseAllTabs(object sender, RoutedEventArgs e)
    {
        var all = Tabs.TabItems.Cast<TabViewItem>().ToList();
        foreach (var t in all) CloseTab(t);
    }

    /// <summary>把每个标签的左右路径序列化为 JSON 落库（会话存档）。</summary>
    private void PersistSession()
    {
        try
        {
            var list = new List<TabSession>();
            foreach (var t in Tabs.TabItems)
                if (t is TabViewItem { Content: FileBrowserFrame f })
                    list.Add(new TabSession { Left = f.CurrentPaths.Left, Right = f.CurrentPaths.Right });
            DatabaseService.Current.SetSetting(SessionKey, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) { AppLog.Warn("FileManager", $"保存标签会话失败: {ex.Message}"); }
    }

    /// <summary>从 SQLite 读取上次会话并重建标签；存档缺失时保持空（由调用方补默认标签）。</summary>
    private void RestoreSession()
    {
        try
        {
            var raw = DatabaseService.Current.GetSetting(SessionKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            var list = JsonSerializer.Deserialize<List<TabSession>>(raw) ?? new List<TabSession>();
            foreach (var s in list)
            {
                var frame = new FileBrowserFrame();
                var header = new TextBlock { Text = frame.FrameTitle, TextTrimming = TextTrimming.CharacterEllipsis };
                frame.TitleChanged += () => header.Text = frame.FrameTitle;
                frame.FramePathChanged += PersistSession;
                var tab = new TabViewItem { Header = header, Content = frame };
                tab.ContextFlyout = (MenuFlyout)Resources["TabContextMenu"];
                Tabs.TabItems.Add(tab);
                frame.RestorePaths(s.Left ?? string.Empty, s.Right ?? string.Empty);
            }
            if (Tabs.TabItems.Count > 0) Tabs.SelectedItem = Tabs.TabItems[0];
        }
        catch (Exception ex) { AppLog.Warn("FileManager", $"还原标签会话失败: {ex.Message}"); }
    }

    private sealed class TabSession
    {
        [JsonPropertyName("l")] public string? Left { get; set; }
        [JsonPropertyName("r")] public string? Right { get; set; }
    }
}