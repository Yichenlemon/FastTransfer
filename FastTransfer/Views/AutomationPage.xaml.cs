using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FastTransfer.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Msp = Microsoft.Windows.Storage.Pickers;
using WinRT.Interop;

namespace FastTransfer.Views;

public sealed partial class AutomationPage : Page
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly List<WfSop> _sops = new();
    private WfSop? _current;
    private WfNode? _selected;
    private string _inputFolder = "";
    private bool _building;
    private CancellationTokenSource? _cts;

    // 节点卡片 → 节点ID 映射（解决 FindNodeByCard 完全失效问题）
    private readonly Dictionary<Border, Guid> _cardToNodeId = new();
    private Border? _draggedCard;

    private static readonly Dictionary<WfNodeKind, SolidColorBrush> KindColors = new()
    {
        [WfNodeKind.Start] = new SolidColorBrush(Color.FromArgb(255, 0x00, 0x78, 0xD4)),
        [WfNodeKind.Action] = new SolidColorBrush(Color.FromArgb(255, 0x4C, 0x8B, 0xF5)),
        [WfNodeKind.Condition] = new SolidColorBrush(Color.FromArgb(255, 0xF5, 0xA6, 0x23)),
        [WfNodeKind.Loop] = new SolidColorBrush(Color.FromArgb(255, 0x7B, 0x68, 0xEE)),
        [WfNodeKind.End] = new SolidColorBrush(Color.FromArgb(255, 0x66, 0x66, 0x66))
    };

    private static readonly Dictionary<WfNodeKind, string> KindGlyphs = new()
    {
        [WfNodeKind.Start] = "\uE768",
        [WfNodeKind.Action] = "\uE767",
        [WfNodeKind.Condition] = "\uE783",
        [WfNodeKind.Loop] = "\uE72C",
        [WfNodeKind.End] = "\uE7A6"
    };

    public AutomationPage()
    {
        InitializeComponent();
        _sops.AddRange(RpaEngine.LoadSops());
    }

    private static Microsoft.UI.WindowId GetWindowId()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
        return Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_current == null)
            _current = CreateNewSop("未命名流程");
        RenderCanvas();
        UpdateRunEnabled();
        LoadNameSuggestions();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e) => StopExecution();

    private static WfSop CreateNewSop(string name) => new() { Name = name };

    private void NewFlow()
    {
        _current = CreateNewSop(UniqueName("未命名流程"));
        _selected = null;
        NameBox.Text = _current.Name;
        RenderCanvas();
    }

    private string UniqueName(string baseName)
    {
        if (_sops.All(s => s.Name != baseName)) return baseName;
        for (int i = 1; ; i++)
        {
            string c = $"{baseName} ({i})";
            if (_sops.All(s => s.Name != c)) return c;
        }
    }

    private void Persist()
    {
        try
        {
            _sops.RemoveAll(s => string.IsNullOrEmpty(s.Name));
            RpaEngine.SaveSops(_sops);
        }
        catch { }
    }

    private void OnNewSop(object sender, RoutedEventArgs e) => NewFlow();

    private void OnNameChanged(object sender, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (_current != null) _current.Name = NameBox.Text;
    }

    private void OnNameGotFocus(object sender, RoutedEventArgs e)
    {
        // 选中全部文本
    }

    private void LoadNameSuggestions()
    {
        NameBox.ItemsSource = _sops.Select(s => s.Name).ToList();
    }

    private void OnLoadFromSuggest(object sender, AutoSuggestBoxQuerySubmittedEventArgs e)
    {
        var name = e.QueryText;
        if (string.IsNullOrEmpty(name)) return;
        var found = _sops.FirstOrDefault(s => s.Name == name);
        if (found != null)
        {
            _current = found;
            _selected = null;
            NameBox.Text = found.Name;
            RenderCanvas();
            ShowStatus(InfoBarSeverity.Success, "已加载", $"已加载流程「{found.Name}」");
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        if (string.IsNullOrWhiteSpace(_current.Name)) _current.Name = "未命名流程";
        if (_sops.Any(s => !ReferenceEquals(s, _current) && s.Name == _current.Name))
            _current.Name = UniqueName(_current.Name);
        if (!_sops.Contains(_current)) _sops.Add(_current);
        Persist();
        LoadNameSuggestions();
        ShowStatus(InfoBarSeverity.Success, "已保存", $"流程「{_current.Name}」已保存");
    }

    private void OnLoad(object sender, RoutedEventArgs e)
    {
        if (_sops.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Informational, "没有已保存的流程", "请先创建或使用模板");
            return;
        }
        ShowLoadDialog();
    }

    private async void ShowLoadDialog()
    {
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 300 };
        foreach (var s in _sops.OrderBy(s => s.Name))
        {
            list.Items.Add(new ListViewItem
            {
                Content = s.Name,
                Tag = s,
                Padding = new Thickness(12, 8, 12, 8)
            });
        }
        var dialog = new ContentDialog
        {
            Title = "加载流程",
            Content = list,
            PrimaryButtonText = "打开",
            CloseButtonText = "取消",
            XamlRoot = XamlRoot,
            DefaultButton = ContentDialogButton.Close
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;
        if (list.SelectedItem is ListViewItem { Tag: WfSop sop })
        {
            _current = sop;
            _selected = null;
            NameBox.Text = _current.Name;
            RenderCanvas();
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var name = _current.Name;
        _sops.Remove(_current);
        _current = CreateNewSop(UniqueName("未命名流程"));
        _selected = null;
        Persist();
        LoadNameSuggestions();
        NameBox.Text = _current.Name;
        RenderCanvas();
        ShowStatus(InfoBarSeverity.Informational, "已删除", $"流程「{name}」已删除");
    }

    private void OnClearFlow(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        _current.Nodes.Clear();
        _current.Edges.Clear();
        _selected = null;
        RenderCanvas();
    }

    private void OnAutoLayout(object sender, RoutedEventArgs e)
    {
        if (_current == null || _current.Nodes.Count == 0) return;
        RenderCanvas();
    }

    // ===== 添加节点 =====
    private void OnAddNode(object sender, RoutedEventArgs e)
    {
        if (_current == null) _current = CreateNewSop("未命名流程");
        if (sender is not FrameworkElement { Tag: string kind }) return;

        var node = new WfNode { Kind = ParseKind(kind) };
        string defaultTitle = node.Kind switch
        {
            WfNodeKind.Start => "开始",
            WfNodeKind.End => "结束",
            WfNodeKind.Condition => "条件判断",
            WfNodeKind.Loop => "遍历文件",
            _ => $"动作{_current!.Nodes.Count(n => n.Kind == WfNodeKind.Action) + 1}"
        };
        node.Title = defaultTitle;
        if (node.Kind == WfNodeKind.Action) node.Params["action"] = RpaEngine.ACopy;
        if (node.Kind == WfNodeKind.Condition) node.Params["type"] = "contains";
        if (node.Kind == WfNodeKind.Loop) node.Params["recursive"] = "true";
        _current!.Nodes.Add(node);

        // 自动连线：从当前选中节点或 Start 节点连到新节点
        var from = _selected ?? _current.Nodes.FirstOrDefault(n => n.Kind == WfNodeKind.Start);
        if (from != null && from != node && from.Kind != WfNodeKind.End)
            SetEdge(from, from.Kind == WfNodeKind.Condition ? "True" : "", node);

        _selected = node;
        RenderCanvas();
    }

    private static WfNodeKind ParseKind(string kind) => kind switch
    {
        "Start" => WfNodeKind.Start,
        "End" => WfNodeKind.End,
        "Condition" => WfNodeKind.Condition,
        "Loop" => WfNodeKind.Loop,
        _ => WfNodeKind.Action
    };

    // ===== 画布渲染（修复版：正确映射节点、SVG连线、条件分支可视化） =====
    private void RenderCanvas()
    {
        if (_current == null) return;
        CanvasGrid.Children.Clear();
        _cardToNodeId.Clear();

        var nodes = _current.Nodes.ToList();

        if (nodes.Count == 0)
        {
            CanvasGrid.Children.Add(new TextBlock
            {
                Text = "画布为空：从左侧面板添加节点，或使用快速模板。",
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 40, 0, 40),
                Foreground = (Brush)Resources["TextFillColorSecondaryBrush"]
            });
            CanvasStats.Text = "画布为空";
            RebuildPropPanel();
            UpdateRunEnabled();
            return;
        }

        // 确保有 Start 和 End
        if (!nodes.Any(n => n.Kind == WfNodeKind.Start))
            nodes.Insert(0, new WfNode { Kind = WfNodeKind.Start, Title = "开始" });
        if (!nodes.Any(n => n.Kind == WfNodeKind.End))
            nodes.Add(new WfNode { Kind = WfNodeKind.End, Title = "结束" });

        // 排序：Start 在前，End 在后，中间类型保持原序
        var ordered = nodes.OrderBy(n => n.Kind == WfNodeKind.Start ? 0 : n.Kind == WfNodeKind.End ? 99 : 1).ToList();

        // 使用垂直布局 + SVG 连线
        var mainPanel = new StackPanel { Spacing = 0 };

        // 构建节点卡片列表，同时为每个节点添加 SVG 连线层
        var canvasBorder = new Border
        {
            Background = (Brush)Resources["CardBackgroundFillColorDefaultBrush"],
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 12)
        };

        var canvasStack = new StackPanel { Spacing = 0 };

        for (int i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];
            bool isLast = i == ordered.Count - 1;
            bool isFirst = i == 0;

            // 节点卡片
            var card = CreateNodeCard(node, _selected?.Id == node.Id);
            _cardToNodeId[card] = node.Id;
            canvasStack.Children.Add(card);

            // 添加 SVG 连线（除最后一个节点）
            if (!isLast)
            {
                var nextNode = ordered[i + 1];
                var connector = CreateConnector(node, nextNode);
                canvasStack.Children.Add(connector);
            }
        }

        canvasBorder.Child = canvasStack;
        CanvasGrid.Children.Add(canvasBorder);

        CanvasStats.Text = $"共 {_current.Nodes.Count} 个节点 · {_current.Edges.Count} 条连线";

        RebuildPropPanel();
        UpdateRunEnabled();
    }

    private Border CreateNodeCard(WfNode node, bool selected)
    {
        var color = KindColors[node.Kind];

        var card = new Border
        {
            Background = (Brush)Resources["CardBackgroundBrush"],
            BorderBrush = selected ? color : (Brush)Resources["CardStrokeColor"],
            BorderThickness = selected ? new Thickness(2) : new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Margin = new Thickness(0, 0, 0, 2),
            AllowDrop = true
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var typeBar = new Border { Width = 6, CornerRadius = new CornerRadius(3), Background = color };
        Grid.SetColumn(typeBar, 0);

        var content = new Grid { Margin = new Thickness(14, 10, 14, 10) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        var iconBg = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(255, 30, 30, 30)),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0)
        };
        iconBg.Child = new FontIcon
        {
            Glyph = KindGlyphs[node.Kind], FontSize = 16, Foreground = color,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(iconBg, 0);

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(node.Title) ? GetKindName(node.Kind) : node.Title,
            FontWeight = FontWeights.SemiBold, FontSize = 14,
            Foreground = (Brush)Resources["TextFillColorPrimaryBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = RpaEngine.DescribeNode(node), FontSize = 12,
            Foreground = (Brush)Resources["TextFillColorSecondaryBrush"], Opacity = 0.8
        });
        Grid.SetColumn(textStack, 1);

        var editBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE70F", FontSize = 12 },
            VerticalAlignment = VerticalAlignment.Center,
            Tag = node.Id
        };
        editBtn.Click += (_, _) => { _selected = node; RenderCanvas(); };
        Grid.SetColumn(editBtn, 2);

        content.Children.Add(iconBg);
        content.Children.Add(textStack);
        content.Children.Add(editBtn);
        grid.Children.Add(typeBar);
        grid.Children.Add(content);
        card.Child = grid;

        // 修复：PointerPressed 现在通过 _cardToNodeId 正确映射
        card.PointerPressed += (_, _) => { _selected = node; RenderCanvas(); };
        card.ContextRequested += OnNodeContextRequested;

        // 拖拽支持
        card.CanDrag = true;
        card.DragStarting += (s, e) =>
        {
            _draggedCard = card;
            e.Data.SetText(node.Id.ToString());
        };
        card.AllowDrop = true;
        card.DragOver += (s, e) =>
        {
            if (_draggedCard != null && _draggedCard != card)
            {
                e.AcceptedOperation = DataPackageOperation.Move;
                e.DragUIOverride.Caption = "移动节点";
                e.Handled = true;
            }
        };
        card.Drop += (s, e) =>
        {
            if (_draggedCard == null || _current == null) return;
            var draggedId = _cardToNodeId[_draggedCard];
            var targetId = node.Id;
            var draggedNode = _current.Nodes.FirstOrDefault(n => n.Id == draggedId);
            var targetNode = _current.Nodes.FirstOrDefault(n => n.Id == targetId);
            if (draggedNode != null && targetNode != null && draggedNode != targetNode)
            {
                int oldIdx = _current.Nodes.IndexOf(draggedNode);
                int newIdx = _current.Nodes.IndexOf(targetNode);
                _current.Nodes.RemoveAt(oldIdx);
                _current.Nodes.Insert(newIdx, draggedNode);
                _selected = draggedNode;
                RenderCanvas();
            }
            _draggedCard = null;
        };

        return card;
    }

    private Border CreateConnector(WfNode from, WfNode to)
    {
        var isCond = from.Kind == WfNodeKind.Condition;
        var hasConn = _current?.Edges.Any(e => e.From == from.Id && e.To == to.Id) ?? false;

        var container = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        };

        if (isCond)
        {
            // 条件分支：显示 True/False 路径
            var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 6 };

            var trueLabel = new Border
            {
                Padding = new Thickness(10, 3, 10, 3),
                Background = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0xF5, 0xE9)),
                CornerRadius = new CornerRadius(6),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x2F, 0xA9, 0x6B)),
                BorderThickness = new Thickness(1)
            };
            trueLabel.Child = new TextBlock
            {
                Text = "True ✓", FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0x2F, 0xA9, 0x6B)),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var falseLabel = new Border
            {
                Padding = new Thickness(10, 3, 10, 3),
                Background = new SolidColorBrush(Color.FromArgb(255, 0xFD, 0xE6, 0xE6)),
                CornerRadius = new CornerRadius(6),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D)),
                BorderThickness = new Thickness(1)
            };
            falseLabel.Child = new TextBlock
            {
                Text = "False ✗", FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D)),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            sp.Children.Add(trueLabel);
            sp.Children.Add(CreateArrowLine());
            sp.Children.Add(falseLabel);
            container.Child = sp;
        }
        else
        {
            // 普通连线：带箭头的竖线
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 4
            };

            sp.Children.Add(new TextBlock
            {
                Text = hasConn ? "│" : "│ (未连接)",
                FontSize = 14,
                Foreground = hasConn
                    ? (Brush)Resources["TextFillColorTertiaryBrush"]
                    : new SolidColorBrush(Color.FromArgb(255, 170, 170, 170)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (hasConn)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = "▼",
                    FontSize = 10,
                    Foreground = (Brush)Resources["TextFillColorTertiaryBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }

            container.Child = sp;
        }

        return container;
    }

    private static StackPanel CreateArrowLine()
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        sp.Children.Add(new TextBlock
        {
            Text = "│", FontSize = 12, Opacity = 0.5,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 128, 128, 128))
        });
        sp.Children.Add(new TextBlock
        {
            Text = "▼", FontSize = 9, Opacity = 0.5,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 128, 128, 128))
        });
        return sp;
    }

    private static string GetKindName(WfNodeKind kind) => kind switch
    {
        WfNodeKind.Start => "开始", WfNodeKind.End => "结束",
        WfNodeKind.Condition => "条件", WfNodeKind.Loop => "循环", _ => "动作"
    };

    private void OnNodeCardClick(object sender, RoutedEventArgs e) { }

    private void OnNodeContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not Border border) return;
        var node = FindNodeByCard(border);
        if (node == null) return;

        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = "复制节点", Icon = new SymbolIcon(Symbol.Copy) });
        var copyItem = (MenuFlyoutItem)menu.Items[0];
        copyItem.Click += (_, _) =>
        {
            if (_current == null) return;
            var copy = new WfNode
            {
                Kind = node.Kind, Title = node.Title + " (副本)",
                Params = new Dictionary<string, string>(node.Params, StringComparer.OrdinalIgnoreCase),
                ErrorPolicy = node.ErrorPolicy, Retries = node.Retries
            };
            int idx = _current.Nodes.IndexOf(node);
            _current.Nodes.Insert(idx + 1, copy);
            _selected = copy;
            RenderCanvas();
        };

        menu.Items.Add(new MenuFlyoutItem { Text = "删除节点", Icon = new SymbolIcon(Symbol.Delete) });
        var delItem = (MenuFlyoutItem)menu.Items[1];
        delItem.Click += (_, _) =>
        {
            _current!.Nodes.Remove(node);
            _current!.Edges.RemoveAll(ed => ed.From == node.Id || ed.To == node.Id);
            if (_selected == node) _selected = null;
            RenderCanvas();
        };

        menu.Items.Add(new MenuFlyoutSeparator());

        var upItem = new MenuFlyoutItem { Text = "上移", Icon = new SymbolIcon(Symbol.Up) };
        upItem.Click += (_, _) =>
        {
            int idx = _current!.Nodes.IndexOf(node);
            if (idx > 0) { (_current.Nodes[idx], _current.Nodes[idx - 1]) = (_current.Nodes[idx - 1], _current.Nodes[idx]); RenderCanvas(); }
        };
        upItem.IsEnabled = _current!.Nodes.IndexOf(node) > 0;
        menu.Items.Add(upItem);

        var downItem = new MenuFlyoutItem { Text = "下移", Icon = new FontIcon { Glyph = "\uE70E", FontSize = 12 } };
        downItem.Click += (_, _) =>
        {
            int idx = _current!.Nodes.IndexOf(node);
            if (idx < _current.Nodes.Count - 1) { (_current.Nodes[idx], _current.Nodes[idx + 1]) = (_current.Nodes[idx + 1], _current.Nodes[idx]); RenderCanvas(); }
        };
        downItem.IsEnabled = _current!.Nodes.IndexOf(node) < _current.Nodes.Count - 1;
        menu.Items.Add(downItem);

        menu.ShowAt(border, new Windows.Foundation.Point(0, 0));
        args.Handled = true;
    }

    // 修复：通过 _cardToNodeId 正确映射 Border → WfNode
    private WfNode? FindNodeByCard(Border card)
    {
        if (_cardToNodeId.TryGetValue(card, out var nodeId) && _current != null)
            return _current.Nodes.FirstOrDefault(n => n.Id == nodeId);
        // 回退：如果映射失败，用当前选中
        return _selected;
    }

    private void SetEdge(WfNode from, string label, WfNode? to)
    {
        if (_current == null || to == null) return;
        _current.Edges.RemoveAll(ed => ed.From == from.Id &&
            (string.IsNullOrEmpty(label) ? string.IsNullOrEmpty(ed.Label) : string.Equals(ed.Label, label, StringComparison.OrdinalIgnoreCase)));
        _current.Edges.Add(new WfEdge { From = from.Id, To = to.Id, Label = label });
    }

    // ===== 属性面板 =====
    private void RebuildPropPanel()
    {
        if (_building) return;
        _building = true;
        try
        {
            PropPanel.Children.Clear();
            if (_selected == null)
            {
                PropHeader.Text = "属性面板";
                PropPanel.Children.Add(new TextBlock
                {
                    Text = "选择画布中的节点以编辑其属性。\n支持拖拽排序节点，右键可复制/删除。",
                    FontSize = 12, Foreground = (Brush)Resources["TextFillColorSecondaryBrush"],
                    TextWrapping = TextWrapping.Wrap, Opacity = 0.8
                });
                return;
            }
            PropHeader.Text = $"编辑：{_selected.Title}";
            var n = _selected;

            // 类型徽章
            PropPanel.Children.Add(new Border
            {
                Background = KindColors[n.Kind], CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock
                {
                    Text = GetKindName(n.Kind), FontSize = 12,
                    Foreground = new SolidColorBrush(Colors.White), FontWeight = FontWeights.SemiBold
                }
            });

            var titleBox = new TextBox { Header = "节点标题", Text = n.Title };
            titleBox.TextChanged += (_, _) => { n.Title = titleBox.Text; RenderCanvas(); };
            PropPanel.Children.Add(titleBox);

            switch (n.Kind)
            {
                case WfNodeKind.Action: BuildActionEditors(n); break;
                case WfNodeKind.Condition: BuildConditionEditors(n); break;
                case WfNodeKind.Loop: BuildLoopEditors(n); break;
                default:
                    PropPanel.Children.Add(new TextBlock
                    {
                        Text = n.Kind == WfNodeKind.Start ? "开始节点：流程起点，从此处开始执行后续节点。" : "结束节点：流程终点。",
                        FontSize = 12, Foreground = (Brush)Resources["TextFillColorSecondaryBrush"],
                        TextWrapping = TextWrapping.Wrap
                    });
                    break;
            }

            if (n.Kind == WfNodeKind.Action)
            {
                AddSep();
                var policy = new ComboBox { Header = "错误策略", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var v in new[] { ErrorPolicy.Stop, ErrorPolicy.Skip, ErrorPolicy.Retry })
                    policy.Items.Add(new ComboBoxItem { Content = PolicyText(v), Tag = v });
                var curPolicy = n.ErrorPolicy;
                policy.SelectedIndex = policy.Items.IndexOf(policy.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(it => Equals(it.Tag, curPolicy)));
                policy.SelectionChanged += (_, _) =>
                {
                    if (_building || policy.SelectedItem is not ComboBoxItem { Tag: ErrorPolicy ep }) return;
                    n.ErrorPolicy = ep; RenderCanvas();
                };
                PropPanel.Children.Add(policy);

                if (n.ErrorPolicy == ErrorPolicy.Retry)
                {
                    var retries = new TextBox { Header = "重试次数", Text = n.Retries.ToString(), HorizontalAlignment = HorizontalAlignment.Stretch };
                    retries.TextChanged += (_, _) => { if (int.TryParse(retries.Text, out int r)) n.Retries = r; };
                    PropPanel.Children.Add(retries);
                }
            }

            if (n.Kind != WfNodeKind.Start)
            {
                AddSep();
                var del = new Button { Content = "🗑 删除此节点", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 6, 0, 0) };
                del.Click += (_, _) =>
                {
                    _current!.Nodes.Remove(n);
                    _current!.Edges.RemoveAll(ed => ed.From == n.Id || ed.To == n.Id);
                    _selected = null;
                    RenderCanvas();
                };
                PropPanel.Children.Add(del);
            }
        }
        finally { _building = false; }
    }

    private void AddSep() => PropPanel.Children.Add(new Border { Height = 1, Background = (Brush)Resources["ControlStrokeColorDefaultBrush"], Margin = new Thickness(0, 4, 0, 4) });
    private static string PolicyText(ErrorPolicy p) => p switch { ErrorPolicy.Stop => "出错即中止", ErrorPolicy.Skip => "跳过继续", _ => "重试后跳过" };

    private TextBox AddText(string header, string initial, Action<string>? onChanged)
    {
        var box = new TextBox { Header = header, Text = initial, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.TextChanged += (_, _) => onChanged?.Invoke(box.Text);
        PropPanel.Children.Add(box);
        return box;
    }

    private void BuildLoopEditors(WfNode n)
    {
        AddText("遍历目录（留空=输入目录）", n.Params.GetValueOrDefault("dest", ""), v => { n.Params["dest"] = v; RenderCanvas(); });
        var cb = new CheckBox { Content = "包含子目录", IsChecked = n.Params.GetValueOrDefault("recursive", "true") != "false" };
        cb.Checked += (_, _) => { n.Params["recursive"] = "true"; RenderCanvas(); };
        cb.Unchecked += (_, _) => { n.Params["recursive"] = "false"; RenderCanvas(); };
        PropPanel.Children.Add(cb);
    }

    private void BuildConditionEditors(WfNode n)
    {
        var combo = new ComboBox { Header = "条件类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        string[] types = { "contains", "name_equal", "ext_equal", "size_gt", "date_before", "date_after" };
        string[] labels = { "文件名包含", "文件名等于", "扩展名等于", "文件大小大于(KB)", "修改日期早于", "修改日期晚于" };
        for (int i = 0; i < types.Length; i++)
            combo.Items.Add(new ComboBoxItem { Content = labels[i], Tag = types[i] });
        var curType = n.Params.GetValueOrDefault("type", "contains");
        combo.SelectedIndex = Array.IndexOf(types, curType);
        combo.SelectionChanged += (_, _) =>
        {
            if (_building || combo.SelectedItem is not ComboBoxItem { Tag: string key }) return;
            n.Params["type"] = key; RebuildPropPanel();
        };
        PropPanel.Children.Add(combo);

        string hint = curType switch { "ext_equal" => ".jpg", "size_gt" => "1024", "date_before" or "date_after" => "2024-01-01", _ => "素材" };
        AddText($"匹配值（{hint}）", n.Params.GetValueOrDefault("value", ""), v => { n.Params["value"] = v; RenderCanvas(); });
    }

    private void BuildActionEditors(WfNode n)
    {
        var combo = new ComboBox { Header = "⚙ 动作类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        string[] acts = { RpaEngine.ACopy, RpaEngine.AMove, RpaEngine.ARename, RpaEngine.ADelete, RpaEngine.AArchiveExt, RpaEngine.AArchiveDate, RpaEngine.ACleanEmpty, RpaEngine.AMakeDir, RpaEngine.AManifest };
        string[] actLabels = { "📋 复制文件", "✂ 移动文件", "✏ 重命名文件", "🗑 删除文件", "📁 按扩展名归档", "📅 按日期归档", "🧹 清理空目录", "📂 新建文件夹", "📄 生成清单" };
        for (int i = 0; i < acts.Length; i++)
            combo.Items.Add(new ComboBoxItem { Content = actLabels[i], Tag = acts[i] });
        var curAction = n.Params.GetValueOrDefault("action", RpaEngine.ACopy);
        combo.SelectedIndex = Array.IndexOf(acts, curAction);
        combo.SelectionChanged += (_, _) =>
        {
            if (_building || combo.SelectedItem is not ComboBoxItem { Tag: string action }) return;
            n.Params["action"] = action; RebuildPropPanel();
        };
        PropPanel.Children.Add(combo);

        switch (curAction)
        {
            case RpaEngine.ACopy:
            case RpaEngine.AMove:
            case RpaEngine.AArchiveExt:
                AddText("目标文件夹", n.Params.GetValueOrDefault("dest", ""), v => { n.Params["dest"] = v; RenderCanvas(); });
                var cb1 = new CheckBox { Content = "包含子目录", IsChecked = n.Params.GetValueOrDefault("recursive", "true") != "false" };
                cb1.Checked += (_, _) => { n.Params["recursive"] = "true"; RenderCanvas(); };
                cb1.Unchecked += (_, _) => { n.Params["recursive"] = "false"; RenderCanvas(); };
                PropPanel.Children.Add(cb1);
                break;
            case RpaEngine.ARename:
                AddText("查找文本", n.Params.GetValueOrDefault("find", ""), v => { n.Params["find"] = v; RenderCanvas(); });
                AddText("替换为", n.Params.GetValueOrDefault("replace", ""), v => { n.Params["replace"] = v; RenderCanvas(); });
                AddText("前缀", n.Params.GetValueOrDefault("prefix", ""), v => { n.Params["prefix"] = v; RenderCanvas(); });
                AddText("后缀", n.Params.GetValueOrDefault("suffix", ""), v => { n.Params["suffix"] = v; RenderCanvas(); });
                var cs = new ComboBox { Header = "大小写", HorizontalAlignment = HorizontalAlignment.Stretch };
                cs.Items.Add(new ComboBoxItem { Content = "不变", Tag = "" });
                cs.Items.Add(new ComboBoxItem { Content = "小写", Tag = "lower" });
                cs.Items.Add(new ComboBoxItem { Content = "大写", Tag = "upper" });
                cs.SelectedIndex = cs.Items.Cast<ComboBoxItem>().ToList().FindIndex(it => Equals(it.Tag, n.Params.GetValueOrDefault("case", "")));
                cs.SelectionChanged += (_, _) =>
                {
                    if (_building || cs.SelectedItem is not ComboBoxItem { Tag: string k }) return;
                    n.Params["case"] = k; RenderCanvas();
                };
                PropPanel.Children.Add(cs);
                break;
            case RpaEngine.AManifest:
                AddText("清单文件名", n.Params.GetValueOrDefault("manifestName", "manifest.csv"), v => { n.Params["manifestName"] = v; RenderCanvas(); });
                var fmt = new ComboBox { Header = "格式", HorizontalAlignment = HorizontalAlignment.Stretch };
                fmt.Items.Add(new ComboBoxItem { Content = "CSV", Tag = "csv" });
                fmt.Items.Add(new ComboBoxItem { Content = "文本", Tag = "txt" });
                fmt.SelectedIndex = Math.Max(0, fmt.Items.Cast<ComboBoxItem>().ToList().FindIndex(it => Equals(it.Tag, n.Params.GetValueOrDefault("format", "csv"))));
                fmt.SelectionChanged += (_, _) =>
                {
                    if (_building || fmt.SelectedItem is not ComboBoxItem { Tag: string k }) return;
                    n.Params["format"] = k; RenderCanvas();
                };
                PropPanel.Children.Add(fmt);
                break;
            case RpaEngine.ADelete:
                PropPanel.Children.Add(new TextBlock { Text = "⚠ 删除不可恢复，建议先试运行。", FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 200, 80, 20)), TextWrapping = TextWrapping.Wrap });
                goto case RpaEngine.ACopy;
            default:
                AddText("目标目录", n.Params.GetValueOrDefault("dest", ""), v => { n.Params["dest"] = v; RenderCanvas(); });
                break;
        }
    }

    // ===== 模板 =====
    private void OnShowTemplates(object sender, RoutedEventArgs e) => ShowTemplateGallery();
    private async void ShowTemplateGallery()
    {
        var panel = new StackPanel { Spacing = 8, MaxHeight = 400 };
        var templates = new ListView { SelectionMode = ListViewSelectionMode.Single };
        var items = new[] {
            ("📁 下载整理", "按扩展名分类下载文件"),
            ("🖼 图片归档", "按日期归档图片"),
            ("📄 文档分拣", "按扩展名分拣文档"),
            ("🎵 音乐整理", "规范命名并移动"),
            ("🧹 清理空目录", "扫描删除空文件夹"),
            ("📊 生成清单", "生成 CSV 清单报告")
        };
        foreach (var (name, desc) in items)
        {
            var item = new ListViewItem { Padding = new Thickness(12, 8, 12, 8) };
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, FontSize = 14 });
            sp.Children.Add(new TextBlock { Text = desc, FontSize = 12, Opacity = 0.7 });
            item.Content = sp; item.Tag = name; templates.Items.Add(item);
        }
        panel.Children.Add(templates);
        var dialog = new ContentDialog { Title = "📋 SOP 模板库", Content = panel, PrimaryButtonText = "使用此模板", CloseButtonText = "取消", XamlRoot = XamlRoot, DefaultButton = ContentDialogButton.Close };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && templates.SelectedItem is ListViewItem { Tag: string tplName })
            ApplyTemplate(tplName);
    }

    private void OnTemplateDownload(object sender, RoutedEventArgs e) => ApplyTemplate("📁 下载整理");
    private void OnTemplateImage(object sender, RoutedEventArgs e) => ApplyTemplate("🖼 图片归档");
    private void OnTemplateDoc(object sender, RoutedEventArgs e) => ApplyTemplate("📄 文档分拣");
    private void OnTemplateMusic(object sender, RoutedEventArgs e) => ApplyTemplate("🎵 音乐整理");

    private void ApplyTemplate(string name)
    {
        _current = CreateNewSop(UniqueName(name));
        _selected = null;
        NameBox.Text = _current.Name;

        switch (name)
        {
            case "📁 下载整理":
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Start, Title = "开始" });
                var loop1 = new WfNode { Kind = WfNodeKind.Loop, Title = "遍历下载目录" };
                loop1.Params["recursive"] = "true";
                _current.Nodes.Add(loop1);
                var arc1 = new WfNode { Kind = WfNodeKind.Action, Title = "按扩展名分类" };
                arc1.Params["action"] = RpaEngine.AArchiveExt; arc1.Params["dest"] = "整理结果";
                _current.Nodes.Add(arc1);
                var mf1 = new WfNode { Kind = WfNodeKind.Action, Title = "生成清单" };
                mf1.Params["action"] = RpaEngine.AManifest; mf1.Params["manifestName"] = "report.csv";
                _current.Nodes.Add(mf1);
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.End, Title = "结束" });
                break;
            case "🖼 图片归档":
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Start, Title = "开始" });
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Loop, Title = "遍历图片" });
                {
                    var n = new WfNode { Kind = WfNodeKind.Action, Title = "按日期归档" };
                    n.Params["action"] = RpaEngine.AArchiveDate;
                    _current.Nodes.Add(n);
                }
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.End, Title = "结束" });
                break;
            case "📄 文档分拣":
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Start, Title = "开始" });
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Loop, Title = "遍历文档" });
                {
                    var n = new WfNode { Kind = WfNodeKind.Action, Title = "按扩展名分拣" };
                    n.Params["action"] = RpaEngine.AArchiveExt;
                    n.Params["dest"] = "分拣结果";
                    _current.Nodes.Add(n);
                }
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.End, Title = "结束" });
                break;
            case "🎵 音乐整理":
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Start, Title = "开始" });
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.Loop, Title = "遍历音乐" });
                {
                    var n1 = new WfNode { Kind = WfNodeKind.Action, Title = "规范命名" };
                    n1.Params["action"] = RpaEngine.ARename;
                    n1.Params["case"] = "lower";
                    _current.Nodes.Add(n1);
                }
                {
                    var n2 = new WfNode { Kind = WfNodeKind.Action, Title = "移动到音乐库" };
                    n2.Params["action"] = RpaEngine.AMove;
                    n2.Params["dest"] = "Music";
                    _current.Nodes.Add(n2);
                }
                _current.Nodes.Add(new WfNode { Kind = WfNodeKind.End, Title = "结束" });
                break;
        }

        for (int i = 0; i < _current.Nodes.Count - 1; i++)
        {
            var f = _current.Nodes[i]; var t = _current.Nodes[i + 1];
            _current.Edges.Add(new WfEdge { From = f.Id, To = t.Id, Label = f.Kind == WfNodeKind.Condition ? "True" : "" });
        }
        ShowStatus(InfoBarSeverity.Success, "模板已应用", name);
        RenderCanvas();
    }

    // ===== 运行 =====
    private async void OnPickInputFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Msp.FolderPicker(GetWindowId()) { SuggestedStartLocation = Msp.PickerLocationId.Downloads };
            var folder = await picker.PickSingleFolderAsync();
            if (folder?.Path is { Length: > 0 } p) { _inputFolder = p; InputFolderBox.Text = p; UpdateRunEnabled(); }
        }
        catch (Exception ex) { ShowStatus(InfoBarSeverity.Error, "选择文件夹失败", ex.Message); }
    }

    private void OnDryRun(object sender, RoutedEventArgs e) => RunFlow(true);
    private void OnRun(object sender, RoutedEventArgs e) => RunFlow(false);
    private void OnStepRun(object sender, RoutedEventArgs e) => RunFlow(true, true);
    private void OnStopRun(object sender, RoutedEventArgs e) => StopExecution();

    private void StopExecution()
    {
        _cts?.Cancel();
        ShowStatus(InfoBarSeverity.Informational, "已停止", "流程已被用户停止");
    }

    private async void RunFlow(bool dryRun, bool stepByStep = false)
    {
        if (_current is not { Nodes.Count: > 0 } sop) return;
        if (string.IsNullOrEmpty(_inputFolder)) { ShowStatus(InfoBarSeverity.Warning, "未选择输入目录", "请先选择文件夹"); return; }

        RunBtn.IsEnabled = DryRunBtn.IsEnabled = StepBtn.IsEnabled = false;
        StopBtn.IsEnabled = true;
        ReportCard.Visibility = Visibility.Collapsed;
        _cts = new CancellationTokenSource();

        try
        {
            var engine = new RpaEngine();
            var report = await Task.Run(() => engine.Run(sop, _inputFolder, dryRun, stepByStep ? OnStepEvent : null), _cts.Token);
            ShowReport(report, dryRun);
            try { DatabaseService.Current.RecordAutomationRun(sop.Name, _inputFolder, report.StartedAt, report.FinishedAt, string.IsNullOrEmpty(report.Error) ? null : report.Error, JsonSerializer.Serialize(report, JsonOpts)); } catch { }
        }
        catch (OperationCanceledException) { ShowStatus(InfoBarSeverity.Warning, "已取消", "流程已停止"); }
        catch (Exception ex) { ShowStatus(InfoBarSeverity.Error, "执行失败", ex.Message); }
        finally { _cts?.Dispose(); _cts = null; StopBtn.IsEnabled = false; UpdateRunEnabled(); }
    }

    private void OnStepEvent(WfStepEvent evt)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_current == null) return;
            var node = _current.Nodes.FirstOrDefault(n => n.Title == evt.NodeName);
            if (node != null) { _selected = node; RenderCanvas(); }
        });
    }

    private void ShowReport(RpaReport report, bool dryRun)
    {
        ReportCard.Visibility = Visibility.Visible;
        int affected = report.AffectedFiles.Count;
        ReportTitle.Text = $"「{report.SopName}」{(dryRun ? "试运行" : "执行")}完成 · 用时 {Elapsed(report)} · 受影响 {affected} 项";
        NodeReportList.ItemsSource = report.Nodes;
        AffectedList.ItemsSource = report.AffectedFiles.Take(200).ToList();
        ErrorList.ItemsSource = report.Errors.Select(x => $"{x.NodeName}：{x.Message}").ToList();

        bool hasError = !string.IsNullOrEmpty(report.Error) || report.Errors.Count > 0;
        ShowStatus(hasError ? InfoBarSeverity.Warning : affected > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
            dryRun ? "试运行完成" : "执行完成",
            $"{report.Nodes.Count} 节点 · {affected} 文件" + (hasError ? " · 含失败" : " · 全部成功"));
    }

    private void OnCloseReport(object sender, RoutedEventArgs e) => ReportCard.Visibility = Visibility.Collapsed;
    private static string Elapsed(RpaReport r)
    {
        if (DateTime.TryParse(r.StartedAt, out var s) && DateTime.TryParse(r.FinishedAt, out var f)) return (f - s).TotalSeconds.ToString("F1") + " 秒";
        return "—";
    }

    private void UpdateRunEnabled()
    {
        bool has = _current is { Nodes.Count: > 0 };
        bool hasIn = !string.IsNullOrEmpty(_inputFolder);
        RunBtn.IsEnabled = has && hasIn;
        DryRunBtn.IsEnabled = StepBtn.IsEnabled = has;
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string? message)
    {
        StatusBar.Severity = severity; StatusBar.Title = title; StatusBar.Message = message ?? ""; StatusBar.IsOpen = true;
    }
}