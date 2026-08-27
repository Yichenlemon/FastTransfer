using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace FastTransfer.Views;

/// <summary>
/// 工作流编辑器（§3.1/§3.3）：左侧节点模板可添加列表，右侧节点卡片流（增删/上下移动/展开子节点/勾选启用），
/// 顶部 新建/保存/加载/删除/运行/暂停/继续/单步/试运行，底部运行日志实时高亮每节点。
/// UI 全部用标准 WinUI 控件与 ThemeResource，无渐变紫。
/// </summary>
public sealed partial class WorkflowPage : Page
{
    public ObservableCollection<RunLogItem> LogItems { get; } = new();

    // ---- 模板 ----
    private static readonly NodeTypeOption[] TemplateTypes = Enum.GetValues<NodeType>()
        .Select(t => new NodeTypeOption(t, FriendlyName(t))).ToArray();

    // ---- 编辑数据 ----
    private readonly List<Node> _rootNodes = new();
    private string _currentWorkflowId = "";
    private readonly Dictionary<string, Border> _cardBorder = new();
    private readonly Dictionary<string, TextBlock> _cardResult = new();
    private Border? _activeHighlight;
    private bool _running;
    private bool _suppressLoad;
    private int _version = 1;

    /// <summary>文件管理器"设为工作流源目录"传递的待建源目录（§2.3 打通：文件管理→工作流）。</summary>
    public static string? PendingSourceDir;

    public WorkflowPage()
    {
        InitializeComponent();
        TemplateList.ItemsSource = TemplateTypes;
        OnNew(null!, null!);
        RefreshLoadBox();
        if (!string.IsNullOrWhiteSpace(PendingSourceDir))
        {
            SrcHint.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
            SrcHint.Text = $"已从文件管理器设为源目录：{PendingSourceDir}";
        }
    }

    // ================================ 模型 <-> UI ================================

    private static string FriendlyName(NodeType t) => t switch
    {
        NodeType.Start => "开始",
        NodeType.End => "结束",
        NodeType.Action => "动作",
        NodeType.Condition => "条件",
        NodeType.Loop => "循环",
        NodeType.Transfer => "传输",
        NodeType.Sync => "同步",
        NodeType.Rename => "重命名",
        NodeType.Organize => "归档整理",
        NodeType.Backup => "备份",
        NodeType.Archive => "压缩",
        NodeType.Verify => "校验",
        NodeType.Wait => "等待",
        NodeType.Notify => "通知",
        NodeType.Report => "生成清单",
        NodeType.InstallApk => "安装APK",
        NodeType.Screenshot => "截图",
        NodeType.RunShell => "执行命令",
        NodeType.Open => "打开",
        NodeType.Assign => "赋值",
        NodeType.Clipboard => "剪贴板",
        NodeType.Retry => "重试",
        NodeType.Stop => "停止",
        _ => t.ToString()
    };

    private static bool SupportsChildren(NodeType t)
        => t is NodeType.Condition or NodeType.Loop or NodeType.Retry;

    /// <summary>根据节点类型重建其参数编辑区，并回填当前值。</summary>
    private void RebuildParams(Node node, StackPanel strip)
    {
        strip.Children.Clear();
        foreach (var def in ParamsFor(node.Type))
        {
            object ctrl = def.Kind switch
            {
                ParamKind.Dropdown => BuildDropdownParam(node, def, strip),
                ParamKind.Bool => BuildBoolParam(node, def, strip),
                _ => BuildTextParam(node, def, strip)
            };
            strip.Children.Add(ctrl as UIElement);
        }
    }

    private FrameworkElement BuildTextParam(Node node, ParamDef def, StackPanel strip)
    {
        var box = new TextBox
        {
            Header = def.Label,
            PlaceholderText = def.Label,
            Text = node.Params.GetValueOrDefault(def.Key) ?? string.Empty
        };
        box.TextChanged += (_, _) => node.Params[def.Key] = box.Text;
        return box;
    }

    private FrameworkElement BuildBoolParam(Node node, ParamDef def, StackPanel strip)
    {
        var tgl = new ToggleSwitch { Header = def.Label };
        tgl.IsOn = string.Equals(node.Params.GetValueOrDefault(def.Key), "true", StringComparison.OrdinalIgnoreCase);
        tgl.Toggled += (_, _) => node.Params[def.Key] = tgl.IsOn ? "true" : "false";
        return tgl;
    }

    private FrameworkElement BuildDropdownParam(Node node, ParamDef def, StackPanel strip)
    {
        var cmb = new ComboBox { Header = def.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var o in def.Options)
            cmb.Items.Add(new TextBlock { Text = o });
        string cur = node.Params.GetValueOrDefault(def.Key) ?? def.Options.FirstOrDefault() ?? string.Empty;
        int idx = Math.Max(0, Array.IndexOf(def.Options, cur));
        if (idx < cmb.Items.Count) cmb.SelectedIndex = idx;
        cmb.SelectionChanged += (_, _) =>
        {
            if (cmb.SelectedIndex >= 0 && cmb.SelectedIndex < def.Options.Length)
                node.Params[def.Key] = def.Options[cmb.SelectedIndex];
        };
        return cmb;
    }

    private void RenderNodes()
    {
        _cardBorder.Clear();
        _cardResult.Clear();
        NodePanel.Children.Clear();
        foreach (var n in _rootNodes)
            NodePanel.Children.Add(RenderCard(n, null));
    }

    private Border RenderCard(Node node, Node? parent)
    {
        var card = new Border
        {
            Style = GetStyle("Card"),
            Padding = new Thickness(8)
        };
        _cardBorder[node.Id] = card;

        var root = new StackPanel { Spacing = 6 };
        card.Child = root;

        // 顶部行：启用 | 类型 | 名称 | 断点 | 按钮
        var top = BuildTopRow(node, parent);
        root.Children.Add(top);

        // 参数区
        var paramsStrip = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        var expandBtn = new Button
        {
            Content = "参数",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        var expandRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        expandRow.Children.Add(expandBtn);
        bool paramsVisible = node.Params.TryGetValue("__params", out var pv) && pv == "1";
        paramsStrip.Visibility = paramsVisible ? Visibility.Visible : Visibility.Collapsed;
        expandBtn.Click += (_, _) =>
        {
            bool show = paramsStrip.Visibility != Visibility.Visible;
            paramsStrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            node.Params["__params"] = show ? "1" : "0";
        };
        root.Children.Add(expandRow);
        RebuildParams(node, paramsStrip);
        root.Children.Add(paramsStrip);

        // 结果行（运行后显示）
        var result = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetBrush("TextFillColorSecondaryBrush")
        };
        _cardResult[node.Id] = result;
        root.Children.Add(result);

        // 子节点（Condition/Loop/Retry）
        bool supports = SupportsChildren(node.Type);
        var childrenPanel = new StackPanel { Spacing = 6, Margin = new Thickness(20, 0, 0, 0) };
        bool expanded = node.Params.TryGetValue("__expanded", out var ex) && ex == "1";
        var childToggle = new Button
        {
            Content = supports ? (expanded ? "▾ 收起子节点" : "▸ 展开子节点") : "子节点",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        childToggle.Visibility = supports ? Visibility.Visible : Visibility.Collapsed;
        childToggle.Click += (_, _) =>
        {
            bool newExp = !expanded;
            node.Params["__expanded"] = newExp ? "1" : "0";
            RenderNodes();
        };
        root.Children.Add(childToggle);

        if (supports)
        {
            childrenPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            if (expanded)
            {
                var addChild = new Button
                {
                    Content = "＋ 子节点",
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                addChild.Click += (_, _) =>
                {
                    var c = new Node { Type = NodeType.Action, Name = "子动作" };
                    node.Children.Add(c);
                    RenderNodes();
                };
                childrenPanel.Children.Add(addChild);

                foreach (var child in node.Children)
                    childrenPanel.Children.Add(RenderCard(child, node));
            }
            root.Children.Add(childrenPanel);
        }

        return card;
    }

    private FrameworkElement BuildTopRow(Node node, Node? parent)
    {
        var grid = new Grid();
        for (int i = 0; i < 9; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

        var enabled = new CheckBox
        {
            IsChecked = IsEnabledNode(node),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(enabled, "启用/停用此节点");
        enabled.Checked += (_, _) => { node.Params["__enabled"] = "true"; };
        enabled.Unchecked += (_, _) => { node.Params["__enabled"] = "false"; };
        Grid.SetColumn(enabled, 0);
        grid.Children.Add(enabled);

        var typeBox = new ComboBox
        {
            Width = 120,
            ItemsSource = TemplateTypes,
            DisplayMemberPath = "Label",
            VerticalAlignment = VerticalAlignment.Center
        };
        typeBox.SelectedItem = TemplateTypes.FirstOrDefault(t => t.Type == node.Type);
        typeBox.SelectionChanged += (_, _) =>
        {
            if (typeBox.SelectedItem is NodeTypeOption opt && opt.Type != node.Type)
            {
                node.Type = opt.Type;
                node.Params.Clear();
                RenderNodes();
            }
        };
        Grid.SetColumn(typeBox, 1);
        grid.Children.Add(typeBox);

        var nameBox = new TextBox
        {
            Width = 150,
            Text = node.Name,
            PlaceholderText = "节点名",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0)
        };
        nameBox.TextChanged += (_, _) => node.Name = nameBox.Text;
        Grid.SetColumn(nameBox, 2);
        grid.Children.Add(nameBox);

        var bp = new CheckBox
        {
            IsChecked = WorkflowEngine.Current.Breakpoints.Contains(node.Id),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(bp, "设置/取消断点（运行到此处暂停）");
        bp.Checked += (_, _) => WorkflowEngine.Current.SetBreakpoint(node.Id, true);
        bp.Unchecked += (_, _) => WorkflowEngine.Current.SetBreakpoint(node.Id, false);
        Grid.SetColumn(bp, 3);
        grid.Children.Add(bp);

        // 动作按钮
        var cols = new[]
        {
            MiniButton("▲", () => MoveNode(node, parent, -1)),
            MiniButton("▼", () => MoveNode(node, parent, +1)),
            MiniButton("删除", () => DeleteNode(node, parent)),
        };
        var childBtn = new Button
        {
            Content = "＋子",
            FontSize = 12,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(childBtn, "添加子节点(Condition/Loop/Retry)");
        childBtn.Click += (_, _) =>
        {
            if (SupportsChildren(node.Type))
            {
                node.Children.Add(new Node { Type = NodeType.Action, Name = "子动作" });
                node.Params["__expanded"] = "1";
                RenderNodes();
            }
        };

        int col = 4;
        foreach (var b in cols)
        {
            Grid.SetColumn(b, col++);
            grid.Children.Add(b);
        }
        Grid.SetColumn(childBtn, col);
        grid.Children.Add(childBtn);

        return grid;
    }

    private static Button MiniButton(string text, Action act)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        b.Click += (_, _) => act();
        return b;
    }

    /// <summary>按资源键取主题样式；取不到时返回 null（使用默认外观）。</summary>
    private static Style? GetStyle(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Style s)
                return s;
        }
        catch { /* 回退 */ }
        return null;
    }

    /// <summary>按资源键取主题画笔；取不到时回退为中性灰，避免崩溃。</summary>
    private static Brush GetBrush(string key)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b)
                return b;
        }
        catch { /* 回退 */ }
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    private static bool IsEnabledNode(Node n)
        => !(n.Params.TryGetValue("__enabled", out var e) && e == "false");

    private List<Node> Siblings(Node? parent) => parent == null ? _rootNodes : parent.Children;

    private void MoveNode(Node node, Node? parent, int delta)
    {
        var list = Siblings(parent);
        int i = list.IndexOf(node);
        int j = i + delta;
        if (i >= 0 && j >= 0 && j < list.Count)
        {
            list.RemoveAt(i);
            list.Insert(j, node);
            RenderNodes();
        }
    }

    private void DeleteNode(Node node, Node? parent)
    {
        Siblings(parent).Remove(node);
        RenderNodes();
    }

    // ================================ 触发配置 ================================

    private Trigger ReadTrigger()
    {
        var t = new Trigger();
        switch (TriggerBox.SelectedIndex)
        {
            case 1:
                t.Type = TriggerType.Schedule;
                t.Cron = TriggerCronBox.Text ?? string.Empty;
                break;
            case 2:
                t.Type = TriggerType.FileChanged;
                t.Path = TriggerPathBox.Text ?? string.Empty;
                break;
            case 3:
                t.Type = TriggerType.DeviceInserted;
                break;
            case 4:
                t.Type = TriggerType.Polling;
                t.Path = TriggerPathBox.Text ?? string.Empty;
                if (!double.IsNaN(TriggerIntervalBox.Value)) t.IntervalSeconds = (int)Math.Max(1, TriggerIntervalBox.Value);
                break;
            default:
                t.Type = TriggerType.Manual;
                break;
        }
        return t;
    }

    private void ApplyTrigger(Trigger t)
    {
        TriggerBox.SelectedIndex = t.Type switch
        {
            TriggerType.Schedule => 1,
            TriggerType.FileChanged => 2,
            TriggerType.DeviceInserted => 3,
            TriggerType.Polling => 4,
            _ => 0
        };
        TriggerCronBox.Text = t.Cron ?? string.Empty;
        TriggerPathBox.Text = t.Path ?? string.Empty;
        if (t.IntervalSeconds > 0) TriggerIntervalBox.Value = t.IntervalSeconds;
        SyncTriggerUI();
    }

    private void SyncTriggerUI()
    {
        // 控件可能尚未 InitializeComponent 完成即被事件触发，逐个空值防护（杜绝 NullReferenceException）。
        if (TriggerBox == null || TriggerCronBox == null || TriggerPathBox == null || TriggerIntervalBox == null)
            return;
        bool schedule = TriggerBox.SelectedIndex == 1;
        bool pathNeeded = TriggerBox.SelectedIndex == 2 || TriggerBox.SelectedIndex == 4;
        bool polling = TriggerBox.SelectedIndex == 4;
        TriggerCronBox.Visibility = schedule ? Visibility.Visible : Visibility.Collapsed;
        TriggerPathBox.Visibility = pathNeeded ? Visibility.Visible : Visibility.Collapsed;
        TriggerIntervalBox.Visibility = polling ? Visibility.Visible : Visibility.Collapsed;
    }

    // ================================ 运行 ================================

    private Workflow BuildWorkflow()
    {
        return new Workflow
        {
            Id = string.IsNullOrWhiteSpace(_currentWorkflowId) ? Guid.NewGuid().ToString() : _currentWorkflowId,
            Name = string.IsNullOrWhiteSpace(WfNameBox.Text?.Trim()) ? "未命名工作流" : WfNameBox.Text.Trim(),
            Trigger = ReadTrigger(),
            Nodes = _rootNodes,
            Version = Math.Max(1, _version),
            State = "draft",
            Tags = new List<string>()
        };
    }

    private void RegisterEngineEvents()
    {
        var e = WorkflowEngine.Current;
        e.NodeEntered -= OnEngineNodeEntered;
        e.NodeEntered += OnEngineNodeEntered;
        e.NodeCompleted -= OnEngineNodeCompleted;
        e.NodeCompleted += OnEngineNodeCompleted;
        e.RunFinished -= OnEngineRunFinished;
        e.RunFinished += OnEngineRunFinished;
    }

    private void RunCore(bool trial)
    {
        try
        {
            if (_running)
            {
                ShowInfo(InfoBarSeverity.Informational, "已在运行", "请先停止或等待本次运行结束。");
                return;
            }
            if (_rootNodes.Count == 0)
            {
                ShowInfo(InfoBarSeverity.Warning, "工作流为空", "请先添加节点。");
                return;
            }
            var wf = BuildWorkflow();
            LogItems.Clear();
            _activeHighlight = null;
            _running = true;
            UpdateRunButtons();
            RegisterEngineEvents();
            AddLog($"开始 {(trial ? "试运行" : "运行")}：{wf.Name}");
            AppLog.Info("Workflow", $"{(trial ? "试运行" : "运行")}开始: {wf.Name}");
            _ = WorkflowEngine.Current.RunAsync(wf, trial).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _running = false;
            UpdateRunButtons();
            AppLog.Error("WorkflowPage", ex, "启动运行失败");
            ShowInfo(InfoBarSeverity.Error, "启动失败", ex.Message);
        }
    }

    private void OnEngineNodeEntered(string nodeId)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (_activeHighlight != null && _activeHighlight != (_cardBorder.TryGetValue(nodeId, out var _) ? _cardBorder[nodeId] : null))
                {
                    _activeHighlight.BorderBrush = null;
                    _activeHighlight.BorderThickness = new Thickness(1);
                }
                if (_cardBorder.TryGetValue(nodeId, out var card))
                {
                    card.BorderBrush = GetBrush("AccentFillColorDefaultBrush");
                    card.BorderThickness = new Thickness(2);
                    _activeHighlight = card;
                    ScrollIntoView(card);
                }
            }
            catch { /* 仅高亮，不影响运行 */ }
        });
    }

    private void OnEngineNodeCompleted(Models.NodeResult res)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (_cardResult.TryGetValue(res.NodeId, out var tb))
                {
                    tb.Text = $"{(res.Success ? "✓" : "✗")} {res.Message} | 影响{res.AffectedCount}项/{res.AffectedBytes}字节 | {res.ElapsedMs}ms";
                    tb.Foreground = GetBrush(res.Success ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
                }
                AddLog($"{(res.Success ? "✓" : "✗")} {res.NodeType}: {res.Message}");
            }
            catch { /* 仅更新 UI */ }
        });
    }

    private void OnEngineRunFinished(WorkflowRunReport report)
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                _running = false;
                UpdateRunButtons();
                AddLog($"运行结束：状态={report.Status}，{report.Summary}");
                ShowInfo(report.Status == "Completed"
                        ? InfoBarSeverity.Success
                        : (report.Status == "Canceled"
                            ? InfoBarSeverity.Warning
                            : InfoBarSeverity.Error),
                    "运行完成", report.Status + "，" + report.Summary);
            }
            catch { /* 忽略 */ }
        });
    }

    private void ScrollIntoView(Border card)
    {
        try
        {
            var pt = card.TransformToVisual(NodeScroll).TransformPoint(new Point(0, 0));
            double? y = pt.Y;
            NodeScroll.ChangeView(null, y, null, true);
        }
        catch { /* 滚动失败则跳过 */ }
    }

    private void UpdateRunButtons()
    {
        RunBtn.IsEnabled = !_running;
        TrialBtn.IsEnabled = !_running;
        PauseBtn.IsEnabled = _running;
        StepBtn.IsEnabled = _running && !WorkflowEngine.Current.IsPaused;
        StopBtn.IsEnabled = _running;
    }

    private void AddLog(string text)
    {
        LogItems.Add(new RunLogItem(text));
        while (LogItems.Count > 400) LogItems.RemoveAt(0);
    }

    private void ShowInfo(InfoBarSeverity sev, string title, string msg)
    {
        WfInfo.Severity = sev;
        WfInfo.Title = title;
        WfInfo.Message = msg;
        WfInfo.IsOpen = true;
    }

    // ================================ 事件处理器 ================================

    private void OnNew(object sender, RoutedEventArgs e)
    {
        try
        {
            _rootNodes.Clear();
            _currentWorkflowId = "";
            _version = 1;
            WfNameBox.Text = "";
            TriggerBox.SelectedIndex = 0;
            SyncTriggerUI();
            LogItems.Clear();
            RenderNodes();
            ShowInfo(InfoBarSeverity.Informational, "已新建", "从左侧选择类型开始搭建工作流。");
        }
        catch (Exception ex)
        {
            AppLog.Error("WorkflowPage", ex, "新建工作流失败");
            ShowInfo(InfoBarSeverity.Error, "新建失败", ex.Message);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            var wf = BuildWorkflow();
            if (string.IsNullOrWhiteSpace(wf.Name) || wf.Name == "未命名工作流")
                throw new InvalidOperationException("请先填写工作流名称。");
            DatabaseService.Current.SaveWorkflow(wf);
            _currentWorkflowId = wf.Id;
            RefreshLoadBox();
            ShowInfo(InfoBarSeverity.Success, "已保存", wf.Name);
            AppLog.Info("WorkflowPage", $"已保存工作流 {wf.Name}");
        }
        catch (Exception ex)
        {
            AppLog.Error("WorkflowPage", ex, "保存失败");
            ShowInfo(InfoBarSeverity.Error, "保存失败", ex.Message);
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        try
        {
            if (LoadBox.SelectedItem is Workflow w)
            {
                DatabaseService.Current.DeleteWorkflow(w.Id);
                if (w.Id == _currentWorkflowId) OnNew(null!, null!);
                RefreshLoadBox();
                ShowInfo(InfoBarSeverity.Informational, "已删除", w.Name);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, "请选择", "在『选择要加载的工作流』下拉中选择要删除的项。");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("WorkflowPage", ex, "删除失败");
            ShowInfo(InfoBarSeverity.Error, "删除失败", ex.Message);
        }
    }

    private void RefreshLoadBox()
    {
        _suppressLoad = true;
        try
        {
            var ws = DatabaseService.Current.LoadWorkflows();
            LoadBox.Items.Clear();
            foreach (var w in ws)
                LoadBox.Items.Add(w);
        }
        catch (Exception ex)
        {
            AppLog.Error("WorkflowPage", ex, "加载工作流列表失败");
        }
        finally
        {
            _suppressLoad = false;
        }
    }

    private void OnLoadSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLoad) return;
        try
        {
            if (LoadBox.SelectedItem is Workflow w)
                LoadWorkflow(w);
        }
        catch (Exception ex)
        {
            AppLog.Error("WorkflowPage", ex, "加载工作流失败");
            ShowInfo(InfoBarSeverity.Error, "加载失败", ex.Message);
        }
    }

    private void LoadWorkflow(Workflow w)
    {
        _rootNodes.Clear();
        _rootNodes.AddRange(w.Nodes);
        _currentWorkflowId = w.Id;
        _version = w.Version;
        WfNameBox.Text = w.Name;
        ApplyTrigger(w.Trigger);
        LogItems.Clear();
        RenderNodes();
        AddLog($"已加载工作流：{w.Name}");
    }

    private void OnTriggerChanged(object sender, SelectionChangedEventArgs e)
    {
        try { SyncTriggerUI(); }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "触发配置更新失败"); }
    }

    private void OnAddFromTemplate(object sender, RoutedEventArgs e)
    {
        try { AddFromTemplate(); }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "添加节点失败"); ShowInfo(InfoBarSeverity.Error, "添加失败", ex.Message); }
    }

    private void OnTemplateDoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        try { AddFromTemplate(); }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "添加节点失败"); ShowInfo(InfoBarSeverity.Error, "添加失败", ex.Message); }
    }

    private void AddFromTemplate()
    {
        if (TemplateList.SelectedItem is NodeTypeOption opt)
        {
            var node = new Node { Type = opt.Type, Name = opt.Label };
            _rootNodes.Add(node);
            RenderNodes();
        }
    }

    private void OnAddRoot(object sender, RoutedEventArgs e)
    {
        try
        {
            var node = new Node { Type = NodeType.Action, Name = "动作" };
            _rootNodes.Add(node);
            RenderNodes();
        }
        catch (Exception ex)
        {
            AppLog.Error("WorkflowPage", ex, "添加根节点失败");
            ShowInfo(InfoBarSeverity.Error, "添加失败", ex.Message);
        }
    }

    private void OnRun(object sender, RoutedEventArgs e) => RunCore(false);
    private void OnTrialRun(object sender, RoutedEventArgs e) => RunCore(true);

    private void OnPause(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkflowEngine.Current.Pause();
            AddLog("已暂停");
            UpdateRunButtons();
        }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "暂停失败"); }
    }

    private void OnContinue(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkflowEngine.Current.Continue();
            AddLog("已继续");
            UpdateRunButtons();
        }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "继续失败"); }
    }

    private void OnStep(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkflowEngine.Current.Step();
            AddLog("单步：继续执行一个节点");
            UpdateRunButtons();
        }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "单步失败"); }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkflowEngine.Current.Cancel();
            AddLog("已请求停止");
        }
        catch (Exception ex) { AppLog.Error("WorkflowPage", ex, "停止失败"); }
    }

    // ================================ 参数定义 ================================

    private enum ParamKind { Text, Dropdown, Bool }

    private sealed record ParamDef(string Key, string Label, ParamKind Kind, string[] Options);

    private static ParamDef T(string key, string label) => new(key, label, ParamKind.Text, Array.Empty<string>());
    private static ParamDef Dd(string key, string label, string[] opts) => new(key, label, ParamKind.Dropdown, opts);

    private static List<ParamDef> ParamsFor(NodeType t) => t switch
    {
        NodeType.Transfer or NodeType.Sync or NodeType.Backup => new()
        {
            T("source", "源路径"), T("target", "目标路径"), T("mode", "通道(local/engine/device)"),
            Dd("move", "操作", new[] { "copy", "move" }), T("retries", "失败重试次数")
        },
        NodeType.Rename => new() { T("path", "原路径"), T("newName", "新名称") },
        NodeType.Organize => new()
        {
            T("source", "源目录"), T("target", "目标目录(留空=源)"),
            T("extensions", "扩展名列表(逗号,留空=全部)"), Dd("move", "移动", new[] { "true", "false" })
        },
        NodeType.Report => new() { T("source", "源目录"), T("output", "CSV输出路径") },
        NodeType.Wait => new() { T("seconds", "等待秒数") },
        NodeType.Notify => new() { T("message", "通知消息") },
        NodeType.Assign => new() { T("key", "变量名"), T("value", "值(可用占位符)") },
        NodeType.Open => new() { T("path", "路径/URL") },
        NodeType.Condition => new()
        {
            T("left", "左值(可用占位符)"),
            Dd("op", "操作符", new[] { "==", "!=", ">", ">=", "<", "<=", "contains", "startswith", "endswith", "exists" }),
            T("right", "右值")
        },
        NodeType.Loop => new() { T("times", "循环次数"), T("items", "项列表(逗号,可空)") },
        NodeType.Action => new()
        {
            Dd("kind", "动作", new[] { "copy", "move", "rename", "delete", "mkdir", "clean", "organize", "report" }),
            T("source", "源/路径"), T("target", "目标"), T("newName", "新名称(rename)"), T("extensions", "扩展名(organize)")
        },
        NodeType.Verify => new() { T("path", "校验路径/文件") },
        NodeType.Archive => new() { T("source", "源目录"), T("target", "压缩包路径") },
        NodeType.InstallApk => new() { T("path", "APK路径") },
        NodeType.Screenshot => new() { T("path", "保存路径") },
        NodeType.RunShell => new() { T("command", "命令"), T("workDir", "工作目录") },
        NodeType.Clipboard => new() { Dd("mode", "模式", new[] { "copy", "paste" }), T("value", "内容") },
        _ => new List<ParamDef>()
    };

    // ================================ 辅助类型 ================================

    public sealed record NodeTypeOption(NodeType Type, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed class RunLogItem
    {
        public string Text { get; }
        public RunLogItem(string t) { Text = t; }
        public override string ToString() => Text;
    }
}