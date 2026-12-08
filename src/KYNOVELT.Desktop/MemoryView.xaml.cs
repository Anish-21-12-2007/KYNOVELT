using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace KYNOVELT.Desktop;

public partial class MemoryView : UserControl
{
    public MemoryView()
    {
        InitializeComponent();
    }

    private void FitEntryForm(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        bool compact = e.NewSize.Width < 650;
        Grid.SetColumnSpan(KeyField, compact ? 5 : 1);
        Grid.SetRow(ContentField, compact ? 1 : 0);
        Grid.SetColumn(ContentField, compact ? 0 : 4);
        Grid.SetColumnSpan(ContentField, compact ? 5 : 1);
        ContentField.Margin = compact ? new Thickness(0, 8, 0, 0) : default;
        Grid.SetRow(StoreButton, compact ? 1 : 0);
    }

    private void DeleteMemory(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is HudMemoryEntryView item)
            vm.DeleteMemoryEntry(item);
    }

    private void RefreshMemory(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.RefreshMemoryAndSkills();
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorkspaceViewModel vm)
            vm.RefreshMemoryAndSkills();
    }
}
