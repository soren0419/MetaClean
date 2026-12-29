using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MetaClean.Core;

namespace MetaClean;

public sealed class PasswordDialog : Window
{
    public TextBox First { get; } = Field("输入打开密码");
    public TextBox Second { get; } = Field("再次输入密码");
    public Button Save { get; } = new() { Content = "生成加密副本", IsDefault = true, IsEnabled = false };

    static TextBox Field(string hint) => new()
    {
        Watermark = hint, PasswordChar = '●', IsUndoEnabled = false,
        CornerRadius = new(7), MinHeight = 40, Padding = new(12, 8)
    };

    public PasswordDialog(int count, bool direct = false)
    {
        Title = direct ? "设置原件打开密码" : "设置打开密码";
        if (direct) Save.Content = "下一步";
        Width = 436;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        var panel = new StackPanel { Spacing = 11, Margin = new Thickness(25, 20, 25, 22) };
        var color = SolidColorBrush.Parse("#546B79");
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = color, LineHeight = 20 };
        panel.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeight.SemiBold,
            Foreground = SolidColorBrush.Parse("#133347") });
        panel.Children.Add(new TextBlock { Text = direct ? $"将直接加密 {count} 个原件，使用同一个打开密码。" : count == 1 ? "对方用支持加密的阅读器即可打开，无需安装净签。" :
            $"本次 {count} 份副本将使用同一密码。对方无需安装净签。",
            TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = color });
        panel.Children.Add(First);
        panel.Children.Add(Second);
        var show = new CheckBox { Content = "显示密码", FontSize = 13 };
        show.IsCheckedChanged += (_, _) => First.RevealPassword = Second.RevealPassword = show.IsChecked == true;
        panel.Children.Add(show);
        panel.Children.Add(hint);
        panel.Children.Add(new Border { CornerRadius = new(8), Padding = new(12, 9), Background = SolidColorBrush.Parse(direct ? "#FFF2E6" : "#EEF7F5"),
            Child = new TextBlock { Text = direct ? "不会保留未加密备份。净签无法找回密码。下一步还需确认修改原件。" : "请妥善保管密码，净签不保存也无法找回。只分享加密副本，密码请另行发送。",
                TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 21, Foreground = SolidColorBrush.Parse(direct ? "#943920" : "#245F58") } });
        var row = new StackPanel { Spacing = 10, Margin = new(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
            Orientation = Orientation.Horizontal };
        var cancel = new Button { IsCancel = true, Content = "取消", Padding = new(17, 10) };
        cancel.Click += (_, _) => Close(null);
        Save.Background = SolidColorBrush.Parse("#00796F");
        Save.Foreground = Brushes.White;
        Save.Padding = new(17, 10);
        Save.CornerRadius = cancel.CornerRadius = new(7);
        row.Children.Add(cancel);
        row.Children.Add(Save);
        panel.Children.Add(row);
        Content = panel;
        bool Validate()
        {
            var err = FileOptionsPolicy.PasswordError(First.Text);
            if (First.Text != Second.Text) err ??= "两次输入的密码不一致。";
            hint.Text = string.IsNullOrEmpty(First.Text) || (string.IsNullOrEmpty(Second.Text) && First.Text != null &&
                FileOptionsPolicy.PasswordError(First.Text) == null) ? "建议使用至少 12 个字符的独立长密码。" :
                err ?? ((First.Text?.Length ?? 0) < 12 ? "密码较短，建议至少使用 12 个字符。" : "两次输入一致。");
            hint.Foreground = err != null && !string.IsNullOrEmpty(Second.Text) ? SolidColorBrush.Parse("#B34228") : color;
            Save.IsEnabled = err == null;
            return Save.IsEnabled;
        }
        First.TextChanged += (_, _) => Validate();
        Second.TextChanged += (_, _) => Validate();
        Save.Click += (_, _) => { if (Validate()) Close(First.Text); };
        Opened += (_, _) => First.Focus();
        Closed += (_, _) => { First.Text = Second.Text = string.Empty; };
        Validate();
    }
}
