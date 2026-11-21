using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

public sealed partial class FlyingMouseWindow
{
    private readonly StackPanel _groupPanel = new();
    private readonly Dictionary<int, ListBox> _groupLists = [];
    private readonly Dictionary<int, ComboBox> _groupMembers = [];
    private readonly Dictionary<int, (Button Select, Button Remove, WrapPanel Edit, Button Add)> _groupControls = [];
    private readonly TextBox _trustedRemark = new() { Width = 220, MaxLength = 40, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _layoutRemark = new() { Width = 220, MaxLength = 40, VerticalContentAlignment = VerticalAlignment.Center };
    private Button _addGroup = null!;
    private int _renderedActive = -1, _remarkGroup;
    private sealed record RemarkEdit(string? Id, string Saved);

    private UIElement BuildRemarkEditor(TextBox editor)
    {
        var save = Button("保存备注");
        save.Click += (_, _) => SaveRemark(editor);
        editor.KeyDown += (_, e) => { if (e.Key == Key.Enter) { SaveRemark(editor); e.Handled = true; } };
        return Row(new TextBlock { Text = "电脑备注", VerticalAlignment = VerticalAlignment.Center }, editor, save);
    }
    private void SaveRemark(TextBox editor)
    {
        if (editor.Tag is not RemarkEdit { Id: { } id }) return;
        try
        {
            _controller.SetDeviceRemark(id, editor.Text);
            editor.Tag = null; RefreshRemark(editor, id);
        }
        catch (Exception error) when (FlyingMouseController.Expected(error)) { _status.Text = "备注保存失败：" + error.Message; }
    }
    private void RefreshRemark(TextBox editor, string? id)
    {
        string saved = id is null ? "" : _controller.DeviceRemark(id);
        // Background state changes must not overwrite an unfinished edit.
        if (editor.Tag is not RemarkEdit previous || previous.Id != id || editor.Text == previous.Saved)
        { editor.Text = saved; editor.Tag = new RemarkEdit(id, saved); }
        editor.IsEnabled = id is not null;
        editor.ToolTip = id is null ? "选择一台电脑后填写备注" : _controller.DeviceLabel(id) + " · 原名：" + _controller.DeviceName(id);
    }
    private void RefreshGroupRows()
    {
        var groups = _controller.DeviceGroups;
        bool host = _controller.Preferences.Host;
        if (_groupLists.Count != groups.Count || _renderedActive != _controller.ActiveGroup)
        {
            _groupPanel.Children.Clear(); _groupLists.Clear(); _groupMembers.Clear(); _groupControls.Clear(); _renderedActive = _controller.ActiveGroup;
            for (int i = 0; i < groups.Count; i++)
            {
                int group = i;
                var body = new StackPanel();
                var select = ActionButton(group == _controller.ActiveGroup ? $"● 第 {group + 1} 组 · 当前" : $"切到第 {group + 1} 组", () => _controller.SelectGroupAsync(group));
                select.IsEnabled = host && group != _controller.ActiveGroup;
                var remove = ActionButton("删除分组", () => _controller.RemoveGroupAsync(group));
                remove.IsEnabled = host && groups.Count > 1 && group != _controller.ActiveGroup;
                body.Children.Add(Row(select, Hint($"Ctrl+Alt+{group + 1}"), remove));
                var list = CreateGroupList(group); _groupLists[group] = list;
                body.Children.Add(list);
                var members = new ComboBox { MinWidth = 220 }; _groupMembers[group] = members;
                var add = ActionButton("加入从机", async () =>
                {
                    if (members.SelectedItem is FlyingMouseRow peer) await _controller.SetGroupOrderAsync(group, [.. _controller.DeviceGroups[group], peer.Id]);
                });
                var exclude = ActionButton("移出选中电脑", async () =>
                {
                    if (list.SelectedItem is FlyingMouseCard card && card.Id != _controller.LocalId)
                        await _controller.SetGroupOrderAsync(group, _controller.DeviceGroups[group].Where(id => id != card.Id).ToArray());
                });
                var edit = Row(members, add, exclude, ActionButton("向左移动", () => MoveGroupAsync(group, -1)), ActionButton("向右移动", () => MoveGroupAsync(group, 1)));
                edit.IsEnabled = host;
                _groupControls[group] = (select, remove, edit, add);
                body.Children.Add(edit);
                _groupPanel.Children.Add(new Border { Child = body, BorderThickness = new(1), BorderBrush = group == _controller.ActiveGroup ? Brushes.Teal : Brushes.LightGray,
                    CornerRadius = new(10), Padding = new(8), Margin = new(0, 0, 0, 12) });
            }
            _layout = _groupLists[_controller.ActiveGroup];
            _remarkGroup = _controller.ActiveGroup;
        }
        _addGroup.IsEnabled = host && groups.Count < 4 && _controller.LocalId.Length > 0 && !_busy;
        foreach (var (group, list) in _groupLists)
        {
            string? selected = (list.SelectedItem as FlyingMouseCard)?.Id;
            list.ItemsSource = groups[group].Select(id => new FlyingMouseCard(id, _controller.DeviceLabel(id), _controller.DeviceDisplayName(id),
                (_controller.IsOnline(id) ? "● " : "○ ") + _controller.ConnectionState(id),
                id == (_controller.Preferences.Host ? _controller.LocalId : _controller.Layout?.Host),
                _controller.IsOnline(id), group == _controller.ActiveGroup && id == _controller.CurrentTarget, _controller.DeviceName(id))).ToArray();
            list.SelectedItem = list.Items.Cast<FlyingMouseCard>().FirstOrDefault(p => p.Id == selected);
            var picker = _groupMembers[group]; string? member = (picker.SelectedItem as FlyingMouseRow)?.Id;
            picker.ItemsSource = _controller.Trusted.Where(p => !groups[group].Contains(p.Fingerprint))
                .Select(p => new FlyingMouseRow(p.Fingerprint, _controller.DeviceTitle(p.Fingerprint) + " · " + p.Name)).ToArray();
            picker.SelectedItem = picker.Items.Cast<FlyingMouseRow>().FirstOrDefault(p => p.Id == member) ?? picker.Items.Cast<FlyingMouseRow>().FirstOrDefault();
            var controls = _groupControls[group];
            controls.Select.IsEnabled = host && !_busy && !_controller.Switching && group != _controller.ActiveGroup;
            controls.Remove.IsEnabled = host && !_busy && groups.Count > 1 && group != _controller.ActiveGroup;
            controls.Edit.IsEnabled = host && !_busy;
            controls.Add.IsEnabled = groups[group].Length < 8 && picker.Items.Count > 0;
        }
        RefreshRemark(_layoutRemark, _groupLists.GetValueOrDefault(_remarkGroup)?.SelectedItem is FlyingMouseCard selectedCard ? selectedCard.Id : null);
    }
    private ListBox CreateGroupList(int group)
    {
        var list = new ListBox { Height = 218, AllowDrop = true, BorderThickness = new(0), Background = Brushes.Transparent, ItemTemplate = ComputerTemplate() };
        var factory = new FrameworkElementFactory(typeof(StackPanel)); factory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        list.ItemsPanel = new ItemsPanelTemplate(factory); list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        list.SelectionChanged += (_, _) =>
        { if (!_refreshing) { _remarkGroup = group; RefreshRemark(_layoutRemark, (list.SelectedItem as FlyingMouseCard)?.Id); } };
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(list);
            var item = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem;
            _dragId = (item?.Content as FlyingMouseCard)?.Id;
        };
        list.MouseMove += (_, e) =>
        {
            if (!_controller.Preferences.Host || _busy || _dragging || e.LeftButton != MouseButtonState.Pressed || _dragId is null || (e.GetPosition(list) - _dragStart).Length < 8) return;
            var data = new DataObject("FlyingMouseDevice", _dragId); data.SetData("FlyingMouseGroup", group);
            _dragging = true;
            try { DragDrop.DoDragDrop(list, data, DragDropEffects.Move); }
            finally { _dragging = false; Refresh(); }
        };
        list.Drop += async (_, e) =>
        {
            if (!_controller.Preferences.Host || _busy || !e.Data.GetDataPresent("FlyingMouseDevice") ||
                e.Data.GetDataPresent("FlyingMouseGroup") && (int)e.Data.GetData("FlyingMouseGroup") != group) return;
            string id = (string)e.Data.GetData("FlyingMouseDevice");
            var order = _controller.DeviceGroups[group].ToList(); if (!order.Contains(id)) return;
            var element = e.OriginalSource as DependencyObject;
            var item = element is null ? null : ItemsControl.ContainerFromElement(list, element) as ListBoxItem;
            int index = order.Count;
            if (item?.Content is FlyingMouseCard target)
            { if (id == target.Id) return; index = order.IndexOf(target.Id) + (e.GetPosition(item).X >= item.ActualWidth / 2 ? 1 : 0); }
            int old = order.IndexOf(id); if (old < index) index--; if (old == index) return;
            order.RemoveAt(old); order.Insert(Math.Clamp(index, 0, order.Count), id); e.Handled = true;
            await RunAsync(() => _controller.SetGroupOrderAsync(group, order));
        };
        return list;
    }
    private async Task MoveGroupAsync(int group, int delta)
    {
        if (_groupLists[group].SelectedItem is not FlyingMouseCard card) return;
        var order = _controller.DeviceGroups[group].ToList(); int old = order.IndexOf(card.Id), next = Math.Clamp(old + delta, 0, order.Count - 1);
        if (old == next) return;
        order.RemoveAt(old); order.Insert(next, card.Id);
        await _controller.SetGroupOrderAsync(group, order);
    }
}
