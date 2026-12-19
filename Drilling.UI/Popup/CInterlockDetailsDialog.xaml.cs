using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Drilling.UI.Menu.Menus;

namespace Drilling.UI.Popup;

public partial class CInterlockDetailsDialog : Window
{
    private static readonly DependencyProperty LiveGroupsProperty = DependencyProperty.Register(
        "LiveGroups", typeof(IReadOnlyList<ST_INTERLOCK_GROUP>), typeof(CInterlockDetailsDialog),
        new PropertyMetadata(null, (sender, e) =>
            ((CInterlockDetailsDialog)sender).RefreshGroup(e.NewValue as IReadOnlyList<ST_INTERLOCK_GROUP>)));

    private ST_INTERLOCK_GROUP _root;
    private int? _head;

    public CInterlockDetailsDialog(ST_INTERLOCK_GROUP group, ItemsControl? source = null)
    {
        _root = group;
        InitializeComponent();
        if (group.Heads.Count > 0)
            Height = 610;
        ShowLevel();

        // @상태 [알람] 갱신 - Main이 받은 상태만 구독하고 수동 가공의 고정 판정 창은 그대로 둔다.
        if (source is not null)
            SetBinding(LiveGroupsProperty, new Binding(nameof(ItemsControl.ItemsSource)) { Source = source, Mode = BindingMode.OneWay });
    }

    private void RefreshGroup(IReadOnlyList<ST_INTERLOCK_GROUP>? groups)
    {
        _root = groups?.FirstOrDefault(group => group.Item == _root.Item)
            ?? new(_root.Item, [new(_root.Item, false, "NO DATA", "인터록 상태를 확인할 수 없습니다.")]);
        ShowLevel();
    }

    private void ShowLevel()
    {
        var group = _root.ForHead(_head);
        BackButton.Visibility = _head.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (DataContext is ST_INTERLOCK_GROUP current && current.Item == group.Item && current.Details.SequenceEqual(group.Details))
            return;
        Title = $"Interlock / Safety - {group.Item}";
        DataContext = group;
    }

    private void OnHeadClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ST_INTERLOCK_DETAIL { OpensHead: int number } }) return;
        _head = number;
        ShowLevel();
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        _head = null;
        ShowLevel();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();
}
