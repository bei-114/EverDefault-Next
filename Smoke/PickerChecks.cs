using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

internal static class PickerChecks
{
    public static void Run()
    {
        var items = Enumerable.Range(0, 2048).Select(i =>
            new DefaultAssociation(i < 1024 ? "图片" : "文档", $".demo{i}", "Demo.App", "Demo")).ToArray();
        var picker = new DefaultPicker(new DefaultScan(items, 0, 0));
        var summary = picker.Summary;
        int updates = 0;
        void Count(object? sender, EventArgs args) => updates++;
        var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))!;
        text.AddValueChanged(summary, Count);
        try
        {
            void ClickBatch(Button button)
            {
                updates = 0;
                if (!button.IsEnabled) throw new InvalidOperationException("Expected an available picker action.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (updates != 1) throw new InvalidOperationException($"Picker batch refreshed totals {updates} times.");
            }

            picker.Search.Text = "图片";
            ClickBatch(picker.SelectButton);
            if (picker.SelectButton.IsEnabled || !picker.Accept.IsEnabled || !summary.Text.Contains("已选 1024 项"))
                throw new InvalidOperationException("Select visible must apply only to matching formats.");
            picker.Search.Text = "文档";
            if (!summary.Text.Contains("1024 项已被筛选隐藏") || !picker.Accept.IsEnabled)
                throw new InvalidOperationException("Filtering must preserve hidden selections.");
            ClickBatch(picker.SelectButton);
            if (!summary.Text.Contains("已选 2048 项") || picker.SelectButton.IsEnabled)
                throw new InvalidOperationException("Selecting more results must include the previous selection.");
            ClickBatch(picker.ClearButton);
            if (picker.Accept.IsEnabled || picker.ClearButton.IsEnabled || !picker.SelectButton.IsEnabled ||
                !summary.Text.Contains("已选 0 项"))
                throw new InvalidOperationException("Clear must reset both visible and hidden selections.");
            picker.Search.Text = "无此分类";
            if (picker.SelectButton.IsEnabled || picker.Empty.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Empty results must disable select all.");
        }
        finally { text.RemoveValueChanged(summary, Count); }
        Console.WriteLine("Default picker batch updates, hidden selections and empty state passed.");
    }
}
