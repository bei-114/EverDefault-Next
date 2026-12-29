using System.Windows;
using System.Windows.Input;

namespace EverDefault.Next.Desktop;

public sealed record CommandChoice(string Label, Action Run);

public partial class CommandWindow : Window
{
    private readonly IReadOnlyList<CommandChoice> _choices;
    public CommandChoice? Selection { get; private set; }

    public CommandWindow(IReadOnlyList<CommandChoice> choices)
    {
        _choices = choices;
        InitializeComponent();
        Filter();
        Loaded += (_, _) => { CatalogTheme.Apply(this); Query.Focus(); };
    }

    private void Filter()
    {
        var text = Query.Text.Trim();
        var items = _choices.Where(item => item.Label.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        Choices.ItemsSource = items;
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count > 0)
        {
            Choices.SelectedIndex = 0;
            Choices.ScrollIntoView(items[0]);
        }
    }

    private void OnQuery(object sender, RoutedEventArgs e) => Filter();

    private void OnRun(object sender, RoutedEventArgs e)
    {
        if (Choices.SelectedItem is not CommandChoice item) return;
        Selection = item;
        DialogResult = true;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Enter) OnRun(this, e);
        else if (e.Key is Key.Up or Key.Down && Choices.Items.Count != 0)
        {
            Choices.SelectedIndex = Math.Clamp(Choices.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, Choices.Items.Count - 1);
            Choices.ScrollIntoView(Choices.SelectedItem);
        }
        else return;
        e.Handled = true;
    }
}
