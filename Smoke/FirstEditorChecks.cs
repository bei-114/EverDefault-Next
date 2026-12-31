using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

internal static class FirstEditorChecks
{
    internal static void Run(MainWindow window, Action render)
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        static void Enter(TextBox input, string value)
        {
            input.SetCurrentValue(TextBox.TextProperty, value);
            input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        }

        var scan = new DefaultScan([
            new("图片", ".jpg", "Demo.Photo", "试用查看器"),
            new("图片", ".png", "Demo.Photo", "试用查看器"),
            new("文档", ".pdf", "Demo.Document", "试用阅读器"),
            new("网页", "https", "Demo.Browser", "试用浏览器")
        ], 0, 0);
        var editor = new RuleEditor();
        var form = window.PresentForm(editor);
        render();
        Enter(editor.RuleName, "试用查看器");
        Enter(editor.ExtensionInput, ".png .jpg");
        editor.SaveAndRun.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!form.IsCompleted && editor.Basic.IsChecked == true && editor.Feedback.Text.Contains("填入当前应用"),
            "missing app identifier must give an action in basic mode");

        void Read() => editor.FillCurrentAsync(() => Task.FromResult(scan)).GetAwaiter().GetResult();
        Enter(editor.ProtocolInput, "mailto");
        Read();
        Check(editor.FileHandler.Text == "" && editor.LinkHandler.Text == "", "avoid partial fill on missing protocol");
        Enter(editor.ProtocolInput, "https");
        Enter(editor.ExtensionInput, ".jpg .pdf");
        Read();
        Check(editor.FileHandler.Text == "" && editor.LinkHandler.Text == "", "do not guess a common handler");
        Enter(editor.ExtensionInput, ".jpg .png");
        var stale = editor.FillCurrentAsync(() =>
        {
            Enter(editor.ExtensionInput, ".png");
            return Task.FromResult(scan);
        });
        stale.GetAwaiter().GetResult();
        Check(editor.FileHandler.Text == "" && editor.LinkHandler.Text == "", "discard stale lookup");
        Enter(editor.ExtensionInput, ".jpg .png");
        Enter(editor.LinkHandler, "User.Chosen");
        Read();
        Check(editor.FileHandler.Text == "Demo.Photo" && editor.LinkHandler.Text == "User.Chosen", "keep manually entered ID");
        Enter(editor.LinkHandler, "");
        Read();
        render();
        editor.SaveAndRun.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(form.IsCompletedSuccessfully && form.Result &&
            editor.Result is DefaultAppRule { ProgId: "Demo.Photo", ProtocolProgId: "Demo.Browser", Action: RuleAction.LogOnly },
            "confirmed inputs must reach the saved rule");

        var split = new RuleEditor(split: true);
        Check(split.SaveAndRun.Visibility == Visibility.Collapsed, "split mode cannot observe defaults");
        split.ValueTab.IsChecked = true;
        Check(split.SaveAndRun.Visibility == Visibility.Visible, "split mode still allows ordinary preferences");
        Console.WriteLine("First editor: validation, current association fill, missing, mixed, manual, stale and split passed.");
    }
}
