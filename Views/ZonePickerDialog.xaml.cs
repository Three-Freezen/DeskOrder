using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DesktopZones.Helpers;
using DesktopZones.Models;

namespace DesktopZones.Views;

/// <summary>
/// 「选择目标分区」二级弹窗 —— 面板在「全部显示」状态下新建次级分区 / 新建文件 /
/// 导入 / 拖入文件时，需要先确定这些内容落到哪个分区。
/// </summary>
/// <remarks>
/// ponytail 2026-12-12: 原来这段是 PanelWindow.GetTargetZone() 里手搓的一个匿名
/// <see cref="Window"/>（硬编码 #1A1A2E 底色、系统默认 ListBox 的白底焦点框、紫色
/// 裸 Button），和 RenameDialog / ShellLocationPickerWindow / MediaModePickerDialog
/// 那套「Menu.* 调色板 + DWM 毛玻璃 + OutlineBtn/FillBtn」的二级弹窗完全不是一个
/// 长相。抽成正式对话框，样式与兄弟弹窗对齐；选中态沿用 MediaModePickerDialog 的
/// 语言（系统强调色描边 + 强调色水洗底）。
/// </remarks>
public partial class ZonePickerDialog : Window
{
    /// <summary>用户确认时选中的分区；取消/关闭时为 null。</summary>
    public Zone? SelectedZone { get; private set; }

    public ZonePickerDialog(IEnumerable<Zone> zones)
    {
        InitializeComponent();
        // 与 RenameDialog(10) / MediaModePickerDialog(12) 同一个配方：圆角 + DWM 毛玻璃。
        AcrylicHelper.ApplyMenuSurface(this, 10);

        var list = zones.ToList();
        ZoneList.ItemsSource = list;
        if (list.Count > 0) ZoneList.SelectedIndex = 0;

        // 键盘上下键直接可用（列表拿焦点前 Enter/Esc 由窗口 PreviewKeyDown 兜）。
        Loaded += (_, _) => ZoneList.Focus();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Commit(false); e.Handled = true; }
        else if (e.Key == Key.Enter) { Commit(true); e.Handled = true; }
    }

    /// <summary>双击某一行 = 选中它并直接确认（与列表类弹窗的常见操作习惯一致）。</summary>
    void ZoneList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ZoneList.SelectedItem is Zone) Commit(true);
        e.Handled = true;
    }

    void Ok_Click(object sender, RoutedEventArgs e) => Commit(true);

    void Cancel_Click(object sender, RoutedEventArgs e) => Commit(false);

    void Commit(bool accept)
    {
        if (accept) SelectedZone = ZoneList.SelectedItem as Zone;
        // 没有任何分区可选时不该把 DialogResult 置 true —— 调用方会拿不到目标。
        DialogResult = accept && SelectedZone != null;
        Close();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        // 列表里的按下要用来选中，不能拿去拖窗口：窗口的 DragMove 是模态循环，
        // 会把随后的鼠标抬起吞掉（MediaModePickerDialog 为同一个坑把选中挪到了
        // PreviewMouseLeftButtonDown）。这里反过来 —— 只有标题栏和空白处的按下才拖。
        if (IsOnInteractiveControl(e.OriginalSource as DependencyObject)) return;
        try { DragMove(); } catch { }
    }

    static bool IsOnInteractiveControl(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ListBoxItem or Button or ScrollBar) return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }
}
