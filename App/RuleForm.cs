using System.Windows;
using System.Windows.Controls;

namespace EverDefault.Next.Desktop;

// A form lives in the workspace. Only explicit approval and system pickers
// need a separate dialog. Closing the form returns to its originating page.
public class RuleForm : UserControl
{
    internal Action<bool>? Finished { get; set; }
    protected void AcceptForm() => Finished?.Invoke(true);
    protected void CancelForm(object sender, RoutedEventArgs e) => Finished?.Invoke(false);
}

public partial class MainWindow
{
    private bool Editing => FormHost.Content != null;

    internal Task<bool> PresentForm(RuleForm form)
    {
        if (_busy || Editing) return Task.FromResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Status.Text;
        form.Finished = accepted =>
        {
            form.Finished = null;
            FormHost.Content = null;
            FormHost.Visibility = Visibility.Collapsed;
            PageHost.Visibility = Visibility.Visible;
            Navigation.IsEnabled = CommandButton.IsEnabled = true;
            Status.Text = previous;
            completion.TrySetResult(accepted);
        };
        Navigation.IsEnabled = CommandButton.IsEnabled = false;
        PageHost.Visibility = Visibility.Collapsed;
        FormHost.Content = form;
        FormHost.Visibility = Visibility.Visible;
        Status.Text = form is AssociationPage ? "核对当前用户的默认应用   ·   Esc 返回" : "在当前窗口编辑   ·   Esc 取消";
        return completion.Task;
    }
}
