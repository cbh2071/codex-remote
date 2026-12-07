using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace Suixing;

internal sealed partial class Workspace
{
    const string Pencil = "M3 16 L3 21 L8 20 L21 7 L17 3 Z M14 6 L18 10";
    const string Computer = "M3 4 L21 4 L21 17 L3 17 Z M12 17 L12 21 M7 21 L17 21";
    const string Panel = "M3 4 L21 4 L21 20 L3 20 Z M9 4 L9 20";
    const string Refresh = "M20 10 A8 8 0 1 0 20 15 M20 4 L20 10 L14 10";
    const string Arrow = "M12 20 L12 4 M5 11 L12 4 L19 11";
    static readonly FontFamily Mono = new("Menlo, Consolas, monospace");
    string? deviceCaption;
    string? welcomeCaption;
    static void SetGlyph(Button button, string geometry, string caption, bool text = false)
    {
        var glyph = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(geometry), StrokeThickness = 1.7,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, UseLayoutRounding = false };
        glyph.Bind(Shape.StrokeProperty, button.GetObservable(ForegroundProperty));
        var box = new Viewbox { Width = 17, Height = 17, Child = new Canvas { Width = 24, Height = 24, Children = { glyph } } };
        if (text)
        {
            var label = new TextBlock { Text = caption, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 152 };
            button.Content = Row(box, label);
        }
        else button.Content = box;
        ToolTip.SetTip(button, caption); AutomationProperties.SetName(button, caption);
    }
    void ConfigureAppearance()
    {
        SetGlyph(OptionsAction, "M3 7 L10 7 M15 7 L21 7 M10 4 L14 4 L14 10 L10 10 Z M3 17 L6 17 M11 17 L21 17 M6 14 L10 14 L10 20 L6 20 Z", "连接设置");
        SetGlyph(create, Pencil, "新建会话", true);
        SetGlyph(refresh, Refresh, "刷新会话");
        SetGlyph(SidebarAction, Panel, "展开或收起侧栏");
        SetGlyph(send, Arrow, "发送");
        SetGlyph(stop, "M6 6 L18 6 L18 18 L6 18 Z", "中断本轮");
        SidebarAction.Click += (_,_) => RailPanel.IsVisible = !RailPanel.IsVisible;
        WelcomeAction.Click += async (_,_) => {
            if (stored == null) await Do(ConfigureHost);
            else if (ready) StartDraft();
            else await Do(Sync);
        };
        threads.ItemTemplate = new FuncDataTemplate<object>((item, _) => {
            if (item is ProjectRow group)
            {
                var glyph = Label(group.Closed ? "›" : "⌄", 13);
                var folder = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M1 4 L7 4 L9 6 L17 6 L17 15 L1 15 Z"),
                    StrokeThickness = 1.25, Width = 17, Height = 18 };
                folder.Bind(Shape.StrokeProperty, this.GetResourceObservable("Quiet"));
                var groupLabel = Label(group.Title, 12);
                groupLabel.TextWrapping = TextWrapping.NoWrap;
                groupLabel.TextTrimming = TextTrimming.CharacterEllipsis;
                groupLabel.MaxWidth = 133;
                var header = Row(glyph, folder, groupLabel);
                ToolTip.SetTip(header, group.Key); return header;
            }
            var e = (Entry)item;
            var name = new TextBlock { Text = (unread.ContainsKey(e.Id) ? "● " : "") + e.Name, Margin = new Thickness(13,0,0,0), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(name, e.Name); return name;
        });
    }
    void UpdateAppearance()
    {
        var device = stored?.Host.Name ?? "连接电脑";
        if (deviceCaption != device) { SetGlyph(connect, Computer, device, true); deviceCaption = device; }
        var label = creating ? "创建并发送" : Active && Live ? "引导本轮" : Tools ? "发送后续消息" : "发送";
        AutomationProperties.SetName(send, label); ToolTip.SetTip(send, label + "  ⌘↩");
        var model = pendingModel?.Str("model") ?? view.Str("model");
        ModelLabel.Text = model.Length > 0 ? string.Join("  ·  ", new[] { model, pendingModel?.Str("effort") ?? view.Str("effort") }.Where(x => x.Length > 0)) : "选择模型";
        Welcome.IsVisible = selected.Length == 0;
        WelcomeTitle.Text = creating ? "想从哪里开始？" : stored == null ? "连接你的工作电脑" : "继续你的工作";
        var action = stored == null ? "连接电脑" : ready ? "新建会话" : "重新连接";
        if (welcomeCaption != action) { SetGlyph(WelcomeAction, stored == null ? Computer : ready ? Pencil : Refresh, action, true); welcomeCaption = action; }
        WelcomeAction.IsVisible = !creating; WelcomeAction.IsEnabled = !writing && !busy;
    }
    SelectableTextBlock Plain(string text, double size = 15) => new() { Text = text,
        TextWrapping = TextWrapping.Wrap, FontSize = size, LineHeight = size * 1.58 };
    Border Surface(Control content, string key, Thickness padding, int radius)
    {
        var panel = new Border { Child = content, Padding = padding, CornerRadius = new CornerRadius(radius) };
        panel.Bind(Border.BackgroundProperty, this.GetResourceObservable(key)); return panel;
    }
    Control MessageView(string kind, string name, string text, bool user, string messageId)
    {
        if (user)
        {
            var bubble = Surface(Plain(text), "Bubble", new Thickness(15,9), 16);
            bubble.HorizontalAlignment = HorizontalAlignment.Right; bubble.MaxWidth = 550; return bubble;
        }
        if (kind == "agentMessage") return Prose(text,messageId);
        if (kind == "error") return Prose("**执行出错**\n\n" + text);
        var detail = Plain(text, 13);
        if (kind is "commandExecution" or "diff" or "fileChange") detail.FontFamily = Mono;
        var headline = kind == "commandExecution" ? "运行命令  " + text.Split('\n', 2)[0] : name;
        var disclosure = new Button { HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(2,4) };
        disclosure.Classes.Add("flat");
        var summary = new TextBlock { Text = headline, TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 13, MaxWidth = 340 };
        summary.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Quiet"));
        var caret = Label("›", 15);
        disclosure.Content = Row(caret, summary);
        var details = Surface(detail, "Bubble", new Thickness(12,8), 8);
        details.IsVisible = false;
        disclosure.Click += (_,_) => { details.IsVisible = !details.IsVisible; caret.Text = details.IsVisible ? "⌄" : "›"; };
        return new StackPanel { Spacing = 4, Children = { disclosure, details } };
    }
    static readonly Regex Spans = new(@"\*\*(.+?)\*\*|`([^`\n]+)`|\[([^\]\n]+)\]\((?:<([^>\n]+)>|((?:[^()\n]|\([^()\n]*\))+))\)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    SelectableTextBlock Formatted(string value, bool heading = false, string? messageId = null)
    {
        var line = Plain("", heading ? 18 : 15);
        if (heading) line.FontWeight = FontWeight.SemiBold;
        int pos = 0;
        foreach (Match hit in Spans.Matches(value))
        {
            if (hit.Index > pos) line.Inlines!.Add(new Run(value[pos..hit.Index]));
            if (hit.Groups[3].Success && messageId != null)
            {
                var link = hit.Groups[4].Success ? hit.Groups[4].Value : hit.Groups[5].Value;
                var linkText = new TextBlock { Text = hit.Groups[3].Value, TextDecorations = TextDecorations.Underline };
                var button = new Button { Content = linkText, Padding = new Thickness(1,0), MinHeight=0 };
                button.Classes.Add("flat"); ToolTip.SetTip(button,link);
                button.Click += async (_,_) => await Do(() => OpenLink(messageId,link));
                line.Inlines!.Add(new InlineUIContainer(button));
            }
            else
            {
                var run = new Run(hit.Groups[1].Success ? hit.Groups[1].Value : hit.Groups[2].Success ? hit.Groups[2].Value : hit.Value);
                if (hit.Groups[1].Success) run.FontWeight = FontWeight.SemiBold; else if (hit.Groups[2].Success) run.FontFamily = Mono;
                line.Inlines!.Add(run);
            }
            pos = hit.Index + hit.Length;
        }
        if (pos < value.Length) line.Inlines!.Add(new Run(value[pos..]));
        return line;
    }
    Control Prose(string text,string? messageId = null)
    {
        var body = new StackPanel { Spacing = 8 };
        var buffer = new List<string>(); bool code = false; string language = "";
        void Flush()
        {
            if (buffer.Count == 0) return;
            string value = string.Join("\n", buffer); buffer.Clear();
            if (!code) { body.Children.Add(Formatted(value,messageId:messageId)); return; }
            var lines = new StackPanel { Spacing = 8 };
            if (language.Length > 0) { var tag = Label(language, 11); tag.Classes.Add("muted"); lines.Children.Add(tag); }
            var source = Plain(value, 13); source.FontFamily = Mono; lines.Children.Add(source);
            body.Children.Add(Surface(lines, "Bubble", new Thickness(14,10), 10));
        }
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("```")) { Flush(); code = !code; language = code ? raw[3..].Trim() : ""; }
            else if (code) buffer.Add(raw);
            else if (string.IsNullOrWhiteSpace(raw)) Flush();
            else if (Regex.IsMatch(raw, @"^#{1,6} ")) { Flush(); body.Children.Add(Formatted(raw.TrimStart('#').TrimStart(), true,messageId)); }
            else if (raw.StartsWith("- ") || raw.StartsWith("* ")) { Flush(); body.Children.Add(Formatted("•  " + raw[2..],messageId:messageId)); }
            else buffer.Add(raw);
        }
        Flush(); return body;
    }
}
