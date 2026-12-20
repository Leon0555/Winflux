using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AppRoute.Contracts;

namespace AppRoute.Desktop;

internal sealed partial class DailyPage
{
    Grid? editorLayer;
    Grid? confirmationLayer;
    UIElement? editingRow;
    ScrollViewer? editorScroll;
    Action? finishEditor, cancelEditor;
    Action? cancelConfirmation, confirmDeletion;
    Action<string>? editorFeedback;
    Button? editorDeleteButton, confirmationCancelButton;
    TextBlock? confirmationImpact;
    TextBlock? editorError;
    Control? invalidEditorField;

    static StackPanel Labeled(string label, UIElement field)
    {
        var group = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        group.Children.Add(new TextBlock { Text = label, Foreground = DailyChrome.Ink, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        group.Children.Add(field);
        return group;
    }

    static Button EditButton(string automation, Action edit)
    {
        var button = Button("编辑", edit);
        button.Content = DailyChrome.Glyph("\uE70F");
        button.Width = 40;
        button.Padding = new Thickness(6);
        button.ToolTip = "编辑";
        AutomationProperties.SetAutomationId(button, automation + "_Edit");
        return button;
    }

    void OpenEditor(UIElement row, string title, Panel fields, Control first, Button trigger,
        Func<TextBlock, bool> valid, Func<bool> commit, Action cancel, params Button[] secondary)
    {
        if (editorLayer is not null) { if (editingRow == row) FocusField(first); return; }
        var layer = new Grid { Background = DailyChrome.Brush("#66192433") };
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var card = DailyChrome.Frame(body);
        card.Padding = new Thickness(20);
        var dialog = new Grid
        {
            Width = 480, Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        dialog.Children.Add(card);
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 11) };
        var close = Button("关闭", () => cancelEditor?.Invoke()); close.Content = DailyChrome.Glyph("\uE8BB"); close.Width = 40;
        AutomationProperties.SetName(close, "关闭编辑器"); DockPanel.SetDock(close, Dock.Right); heading.Children.Add(close);
        heading.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(heading);
        var scroll = new ScrollViewer { Content = fields, MaxHeight = 373, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        var error = new TextBlock { Foreground = DailyChrome.Danger, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        editorError = error;
        Grid.SetRow(error, 2);
        body.Children.Add(error);
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 4, 0, 0) };
        editorDeleteButton = secondary.LastOrDefault(button => Equals(button.Content, "删除"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelButton = Button("取消", () => cancelEditor?.Invoke()); cancelButton.Margin = new Thickness(0, 0, 8, 0); actions.Children.Add(cancelButton);
        var done = PrimaryButton("完成", () => finishEditor?.Invoke()); done.IsDefault = true; actions.Children.Add(done);
        DockPanel.SetDock(actions, Dock.Right); footer.Children.Add(actions);
        foreach (var button in secondary) { button.Margin = new Thickness(0, 0, 7, 0); footer.Children.Add(button); }
        Grid.SetRow(footer, 3);
        body.Children.Add(footer);
        layer.Children.Add(dialog);
        AutomationProperties.SetName(layer, title);
        AutomationProperties.SetAutomationId(layer, "WinfluxV3Editor");
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(card, KeyboardNavigationMode.Cycle);
        layer.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; if (confirmationLayer is not null) cancelConfirmation?.Invoke(); else cancelEditor?.Invoke(); } };

        var window = Window.GetWindow(this);
        editorLayer = layer; editingRow = row; editorScroll = scroll;
        void Close(bool accepted)
        {
            ResetEditorError(); editorError = null;
            if (!accepted) cancel();
            scroll.Content = null;
            if (window is MainWindow owner) owner.SetDailyEditor(layer, false);
            else { Children.Remove(layer); sections.IsEnabled = true; }
            editorLayer = null; editingRow = null; editorScroll = null; finishEditor = cancelEditor = null; editorFeedback = null; editorDeleteButton = null;
            if (accepted) { if (commit()) Changed(); }
            else if (!dirty && !uncertain && state is { SavedConfiguration: { } configuration } current && displayedRevision != current.SavedRevision)
            {
                Load(configuration);
                draftBaseRevision = displayedRevision = current.SavedRevision;
            }
            UpdateButtons();
            if (trigger.IsVisible && trigger.IsEnabled) FocusField(trigger);
            else if ((selectedSection == "代理服务器" ? addProxy : addRule) is { IsVisible: true } add) FocusField(add);
            QueueAutoSave();
        }
        finishEditor = () => { ResetEditorError(); if (valid(error)) Close(true); };
        cancelEditor = () => Close(false);
        editorFeedback = text => { error.Text = text; error.Visibility = Visibility.Visible; };
        if (window is MainWindow main) main.SetDailyEditor(layer, true);
        else { sections.IsEnabled = false; Children.Add(layer); }
        UpdateButtons(); window?.UpdateLayout(); UpdateLayout(); FocusField(first);
    }

    void ConfirmDelete(Button trigger, string title, string identity, bool block, Func<bool> exists, Func<bool> referenced, Action remove, Action focusNext)
    {
        if (editorLayer is null || confirmationLayer is not null) return;
        if (referenced()) { editorFeedback?.Invoke("此代理仍被应用规则引用。请先修改相关规则。"); FocusField(trigger); return; }
        if (state is not { State: ExperimentalRunState.Running or ExperimentalRunState.Stopped or ExperimentalRunState.Idle } || uncertain || pendingApply is not null || (draftBaseRevision ?? displayedRevision) != state.SavedRevision) { editorFeedback?.Invoke("删除条件无法确认，请刷新状态后重试。"); FocusField(trigger); return; }
        var current = state;
        var overlay = new Grid { Background = DailyChrome.Brush("#66192433") }; var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        content.Children.Add(new TextBlock { Text = identity, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var impact = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) }; confirmationImpact = impact; content.Children.Add(impact);
        void Explain(bool changed = false) { impact.Text = (changed ? "状态已变化，请重新确认。\n" : "") + (current.State == ExperimentalRunState.Running ? "删除将暂存。点击‘应用更改’后，新连接才使用新配置。" : "确认后将自动保存此更改。") + (block ? "\n删除后，如没有其他规则匹配，该应用的新连接将直连。" : ""); }
        Explain();
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Button("取消", () => cancelConfirmation?.Invoke()); cancel.IsDefault = true; cancel.Margin = new Thickness(0, 0, 8, 0);
        confirmationCancelButton = cancel;
        var confirm = Button("删除", () => confirmDeletion?.Invoke()); confirm.Background = DailyChrome.Danger; confirm.Foreground = Brushes.White;
        AutomationProperties.SetAutomationId(cancel, "WinfluxV3DeleteCancel"); AutomationProperties.SetAutomationId(confirm, "WinfluxV3DeleteConfirm");
        footer.Children.Add(cancel); footer.Children.Add(confirm); content.Children.Add(footer);
        var card = DailyChrome.Frame(content); card.Padding = new Thickness(20);
        var dialog = new Grid { Width = 480, Margin = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        dialog.Children.Add(card);
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle); KeyboardNavigation.SetControlTabNavigation(card, KeyboardNavigationMode.Cycle);
        overlay.Children.Add(dialog); AutomationProperties.SetAutomationId(overlay, "WinfluxV3DeleteDialog"); AutomationProperties.SetName(overlay, title);
        confirmationLayer = overlay; var editor = (UIElement)editorLayer.Children[0]; editor.IsEnabled = false; editorLayer.Children.Add(overlay);
        cancelConfirmation = () => { editorLayer?.Children.Remove(overlay); editor.IsEnabled = true; confirmationLayer = null; confirmationCancelButton = null; confirmationImpact = null; cancelConfirmation = confirmDeletion = null; UpdateLayout(); FocusField(trigger); };
        confirmDeletion = () =>
        {
            if (!exists() || referenced()) { cancelConfirmation?.Invoke(); editorFeedback?.Invoke("对象或引用已变化，请重新核查。"); return; }
            if (state is not { State: ExperimentalRunState.Running or ExperimentalRunState.Stopped or ExperimentalRunState.Idle } latest || uncertain || pendingApply is not null || (draftBaseRevision ?? displayedRevision) != latest.SavedRevision) { cancelConfirmation?.Invoke(); editorFeedback?.Invoke("删除条件无法确认，请重新核查。"); return; }
            if (latest.State != current.State || latest.RunId != current.RunId || latest.SavedRevision != current.SavedRevision || latest.ActivePublicationId != current.ActivePublicationId) { current = latest; Explain(true); FocusField(cancel); return; }
            cancelConfirmation?.Invoke(); cancelEditor?.Invoke(); remove(); Changed(); focusNext();
        };
        UpdateLayout(); FocusField(cancel);
    }

    bool EditorError(TextBlock error, Control field, string text)
    {
        ResetEditorError();
        invalidEditorField = field;
        field.BorderBrush = DailyChrome.Danger;
        error.Text = text; error.Visibility = Visibility.Visible;
        AutomationProperties.SetHelpText(field, text); FocusField(field);
        return false;
    }
    void ResetEditorError()
    {
        if (invalidEditorField is { } field)
        {
            field.ClearValue(Control.BorderBrushProperty);
            field.ClearValue(AutomationProperties.HelpTextProperty);
            invalidEditorField = null;
        }
        if (editorError is { } error) { error.Text = ""; error.Visibility = Visibility.Collapsed; }
    }

    void AddProxyFromUser() { if (editorLayer is null) OpenProxyEditor(AddProxy(provisional: true), true); }
    void AddRuleFromUser() { if (editorLayer is null) OpenRuleEditor(AddRule(provisional: true), true); }

    void OpenProxyEditor(ProxyRow row, bool isNew)
    {
        string name = row.Name.Text, address = row.Address.Text, port = row.Port.Text;
        var kind = row.Kind.SelectedValue;
        void Remove()
        {
            proxies.Remove(row); proxyList.Children.Remove(row.Element); RefreshChoices();
        }
        Button? delete = null; delete = Button("删除", () =>
        {
            int index = proxies.IndexOf(row);
            ConfirmDelete(delete!, $"删除代理「{name}」？", $"{address}:{port}", false, () => proxies.Contains(row), () => IsReferenced(row.Id), Remove, () => FocusAfterDelete(index, true));
        });
        OpenEditor(row.Element, isNew ? "添加代理" : "编辑代理", row.Editor, row.Name, isNew ? addProxy : row.EditButton, error =>
        {
            if (string.IsNullOrWhiteSpace(row.Name.Text)) return EditorError(error, row.Name, "请输入代理名称。");
            if (DailyRoutingValidation.NormalizeUpstreamAddress(row.Address.Text.Trim()) is null) return EditorError(error, row.Address, "请输入 IPv4 地址或域名，端口请单独填写。");
            if (!int.TryParse(row.Port.Text, out var p) || p is < 1 or > 65535) return EditorError(error, row.Port, "请输入 1–65535 的端口。");
            return true;
        }, () =>
        {
            row.Element.Visibility = Visibility.Visible; row.UpdateRow(); RefreshChoices();
            bool endpointChanged = row.Address.Text.Trim() != address.Trim() || row.Port.Text.Trim() != port.Trim() || !Equals(row.Kind.SelectedValue, kind);
            if (endpointChanged) InvalidateTest(row);
            return isNew || endpointChanged || row.Name.Text.Trim() != name.Trim();
        }, () =>
        {
            if (isNew) Remove();
            else { row.Name.Text = name; row.Address.Text = address; row.Port.Text = port; row.Kind.SelectedValue = kind; }
        }, isNew ? [] : [delete]);
    }

    void OpenRuleEditor(RuleRow row, bool isNew, bool focusProxy = false)
    {
        if (editingRow == row.Element && focusProxy) { editorScroll?.ScrollToBottom(); FocusField(row.Proxy); return; }
        string path = row.Path.Text; string? picked = row.PickedPath;
        var action = row.Action.SelectedValue; var upstream = row.Proxy.SelectedValue;
        void Remove() { rules.Remove(row); ruleList.Children.Remove(row.Element); }
        void CommitAndMove(int delta) { finishEditor?.Invoke(); if (editorLayer is null) Move(row, delta); }
        var up = Button("上移", () => CommitAndMove(-1)); var down = Button("下移", () => CommitAndMove(1));
        up.IsEnabled = rules.IndexOf(row) > 0; down.IsEnabled = rules.IndexOf(row) + 1 < rules.Count;
        Button? delete = null; delete = Button("删除", () => { int index = rules.IndexOf(row); ConfirmDelete(delete!, $"删除「{ApplicationTitle(Path.GetFileName(path))}」的规则？", path, row.Enabled.IsChecked == true && action is ExperimentalAction.Block, () => rules.Contains(row), () => false, Remove, () => FocusAfterDelete(index, false)); });
        OpenEditor(row.Element, isNew ? "添加规则" : "编辑规则", row.Editor, focusProxy ? row.Proxy : row.Path, isNew ? addRule : row.EditButton, error =>
        {
            string file = row.Path.Text.Trim();
            if (!Path.IsPathFullyQualified(file) || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return EditorError(error, row.Path, "请填写完整的 .exe 路径。");
            if (RuleAction(row) == ExperimentalAction.Proxy && row.Proxy.SelectedValue is not Guid) return EditorError(error, row.Proxy, "请选择上游代理。");
            return true;
        }, () =>
        {
            row.Element.Visibility = Visibility.Visible; row.UpdateRow();
            return isNew || row.Path.Text.Trim() != path.Trim() || !Equals(row.Action.SelectedValue, action) || !Equals(row.Proxy.SelectedValue, upstream);
        }, () =>
        {
            if (isNew) Remove();
            else { row.Path.Text = path; row.PickedPath = picked; row.Action.SelectedValue = action; row.Proxy.SelectedValue = upstream; }
        }, isNew ? [] : [up, down, delete]);
    }

    void FocusAfterDelete(int index, bool proxy)
    {
        Button target = proxy ? (proxies.Count == 0 ? addProxy : proxies[Math.Min(index, proxies.Count - 1)].EditButton) : (rules.Count == 0 ? addRule : rules[Math.Min(index, rules.Count - 1)].EditButton);
        UpdateLayout(); if (target.IsVisible && target.IsEnabled) FocusField(target);
    }

    internal void TestOpenProxyEditor(Guid id) => OpenProxyEditor(proxies.Single(p => p.Id == id), false);
    internal void TestRequestDelete() => editorDeleteButton?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    internal void TestCancelDelete() => cancelConfirmation?.Invoke();
    internal void TestConfirmDelete() => confirmDeletion?.Invoke();
    internal bool TestDeleteConfirmVisible => confirmationLayer is not null;
    internal bool TestDeleteCancelFocused => confirmationCancelButton?.IsKeyboardFocused == true;
    internal bool TestDeleteCancelDefault => confirmationCancelButton?.IsDefault == true;
    internal bool TestEditorDeleteFocused => editorDeleteButton?.IsKeyboardFocused == true;
    internal string TestDeleteImpact => confirmationImpact?.Text ?? "";
    internal void TestEditorEscape() { if (editorLayer is { } layer && PresentationSource.FromVisual(layer) is { } source) { var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent }; layer.RaiseEvent(args); } }

    internal static string ApplicationTitle(string file) => file.ToLowerInvariant() switch
    {
        "msedge.exe" => "Microsoft Edge", "windowsterminal.exe" => "Windows Terminal", "firefox.exe" => "Firefox",
        "" => "新规则", _ => Path.GetFileNameWithoutExtension(file)
    };

    static (string Name, string File, ImageSource? Icon) AppIdentity(string executable)
    {
        var path = executable.Trim();
        string file = Path.GetFileName(path);
        string label = ApplicationTitle(file);
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return (label, file, null);
        try
        {
            if (new DriveInfo(path[..3]).DriveType != DriveType.Fixed || !File.Exists(path)) return (label, file, null);
            string? description = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(description)) label = description;
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is null) return (label, file, null);
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
            bitmap.Freeze();
            return (label, file, bitmap);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return (label, file, null);
        }
    }
}
