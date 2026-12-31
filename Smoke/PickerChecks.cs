using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;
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
        CheckExistingRules();
        Console.WriteLine("Default picker batch updates, hidden selections and empty state passed.");
    }

    private static void CheckExistingRules()
    {
        RuleBase[] existing =
        [
            new DefaultAppRule { Extensions = [".png", ".bmp"], ProgId = "Demo.Picture" },
            new DefaultAppRule { Protocols = ["http"], ProtocolProgId = "Demo.Web", Enabled = false }
        ];
        DefaultAssociation[] known =
        [
            new("图片", ".png", "demo.picture", "Demo"),
            new("图片", ".bmp", "Other.Picture", "Demo"),
            new("网页", "http", "Demo.Web", "Demo")
        ];
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var duplicates = new DefaultPicker(new DefaultScan(known, 0, 0), existing);
        var accepted = false;
        duplicates.Finished = value => accepted = value;
        foreach (var label in new[] { "已添加", "目标冲突", "已停用" })
        {
            duplicates.Search.Text = label;
            if (duplicates.SelectButton.IsEnabled || !duplicates.Summary.Text.Contains("显示 1 / 3 项"))
                throw new InvalidOperationException("A configured target was unavailable for review or still selectable.");
        }
        duplicates.Search.Clear();
        Click(duplicates.SelectButton);
        Click(duplicates.Accept);
        Click(duplicates.OnlySave);
        if (accepted || duplicates.Accept.IsEnabled || duplicates.OnlySave.IsEnabled || duplicates.SelectedRules.Count != 0)
            throw new InvalidOperationException("Existing targets must not cause saves or changes to protection.");

        var picker = new DefaultPicker(new DefaultScan([.. known,
            new("图片", ".jpg", "Demo.Picture", "Demo"), new("网页", "https", "Demo.Web", "Demo")], 0, 0), existing);
        Click(picker.SelectButton);
        if (!picker.Summary.Text.Contains("已选 2 项") || !picker.Accept.IsEnabled || picker.SelectButton.IsEnabled)
            throw new InvalidOperationException("Only unconfigured targets should be selected.");
        Click(picker.Accept);
        if (picker.SelectedRules is not [{ } rule] || !rule.Extensions.SequenceEqual([".jpg"]) ||
            !rule.Protocols.SequenceEqual(["https"]) || !picker.ObserveAfterSave)
            throw new InvalidOperationException("A partially covered group must save only the new formats.");
        var merged = MainWindow.MergeNewRules(RuleBook.New() with { Rules = existing }, picker.SelectedRules);
        if (merged.Rules.Count != 3) throw new InvalidOperationException("New targets missing from merged list.");
        try
        {
            MainWindow.MergeNewRules(merged, picker.SelectedRules);
            throw new InvalidOperationException("Stale picker was allowed to duplicate an existing target.");
        }
        catch (System.IO.InvalidDataException) { }
        Console.WriteLine("Default picker skipped duplicate, conflicting and disabled targets before saving.");
    }
}
