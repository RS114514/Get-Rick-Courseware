using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Threading.Tasks;

namespace USBAutoCopy
{
    public class MessageBoxWindow : Window
    {
        public MessageBoxWindow(string title, string text)
        {
            Title = title;
            Width = 340;
            Height = 160;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            CanResize = false;
            Background = Brushes.White;

            var stackPanel = new StackPanel
            {
                Margin = new Avalonia.Thickness(22),
                Spacing = 18,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            stackPanel.Children.Add(new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.Parse("#1E293B"))
            });

            var btnClose = new Button
            {
                Content = "确定",
                Width = 90,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Classes = { "primary" }
            };
            btnClose.Click += (s, e) => Close();

            stackPanel.Children.Add(btnClose);
            Content = stackPanel;
        }

        public static Task Show(Window owner, string title, string text)
        {
            var box = new MessageBoxWindow(title, text);
            return box.ShowDialog(owner);
        }

        /// <summary>带"确定/取消"的确认对话框，返回用户是否点了确定。</summary>
        public static Task<bool> ShowConfirm(Window owner, string title, string text)
        {
            var tcs = new TaskCompletionSource<bool>();

            var win = new MessageBoxWindow(title, text)
            {
                Height = 170
            };

            // 找到原"确定"按钮，替换为双按钮行
            var oldPanel = (StackPanel)win.Content;
            var oldButton = (Button)oldPanel.Children[oldPanel.Children.Count - 1];
            oldPanel.Children.RemoveAt(oldPanel.Children.Count - 1);

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var btnOk = new Button
            {
                Content = "确定",
                Width = 90,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Classes = { "primary" }
            };
            btnOk.Click += (s, e) => { tcs.TrySetResult(true); win.Close(); };

            var btnCancel = new Button
            {
                Content = "取消",
                Width = 90,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Classes = { "ghost" }
            };
            btnCancel.Click += (s, e) => { tcs.TrySetResult(false); win.Close(); };

            row.Children.Add(btnOk);
            row.Children.Add(btnCancel);
            oldPanel.Children.Add(row);

            win.Closed += (s, e) => tcs.TrySetResult(false);
            _ = win.ShowDialog(owner);
            return tcs.Task;
        }
    }
}