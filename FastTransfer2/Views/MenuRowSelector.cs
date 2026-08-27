using FastTransfer.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FastTransfer.Views;

/// <summary>
/// 设置页"右键菜单配置"列表模板选择：普通项用 <see cref="ItemTemplate"/>，
/// 分隔线(Kind=="separator")用 <see cref="SeparatorTemplate"/>，其余回退到普通项。
/// </summary>
public sealed class MenuRowSelector : DataTemplateSelector
{
    public DataTemplate? ItemTemplate { get; set; }
    public DataTemplate? SeparatorTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
    {
        return item is MenuCommandConfig { Kind: "separator" } ? SeparatorTemplate : ItemTemplate;
    }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}