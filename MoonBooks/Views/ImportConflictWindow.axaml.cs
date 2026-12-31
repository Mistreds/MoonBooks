using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MoonBooks.Services;

namespace MoonBooks.Views;

public partial class ImportConflictWindow : Window
{
    public ImportConflictWindow()
    {
        InitializeComponent();
    }

    public ConflictResolution? Choice { get; private set; }

    public static ImportConflictWindow ForFile(string fileName) => new()
    {
        FileNameText = { Text = fileName },
    };

    private void Replace_OnClick(object? sender, RoutedEventArgs e) => CloseWith(ConflictResolution.Replace);

    private void KeepBoth_OnClick(object? sender, RoutedEventArgs e) => CloseWith(ConflictResolution.KeepBoth);

    private void Skip_OnClick(object? sender, RoutedEventArgs e) => CloseWith(ConflictResolution.Skip);

    private void CloseWith(ConflictResolution choice)
    {
        Choice = choice;
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseWith(ConflictResolution.Skip);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
