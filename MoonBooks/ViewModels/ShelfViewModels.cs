using System.Collections.ObjectModel;
using Avalonia.Media;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public sealed class ShelfFilterViewModel : ViewModelBase
{
    private bool _isSelected;

    public required string Name { get; init; }
    public required string Key { get; init; }
    public long? CategoryId { get; init; }
    public int Count { get; init; }

    public Geometry Icon => Geometry.Parse(Key switch
    {
        "all" => "M4 3 V21 M9 3 V21 M14 4 L20 20",
        "reading" => "M12 6 Q7 3 2 5 V20 Q7 18 12 21 Q17 18 22 20 V5 Q17 3 12 6 V21",
        "favorites" => "M12 2 L15 9 L22 9 L16.5 14 L18.5 21 L12 17 L5.5 21 L7.5 14 L2 9 L9 9 Z",
        "finished" => "M3 12 L9 18 L21 5",
        _ => "M3 3 H12 L22 13 L13 22 L3 12 Z M7 7 H9 V9 H7 Z",
    });

    public bool IsSelected
    {
        get => _isSelected;
        set => this.RaiseAndSetIfChanged(ref _isSelected, value);
    }
}

public sealed class ShelfRowViewModel : ViewModelBase
{
    public required string Name { get; init; }
    public required string Key { get; init; }
    public long? CategoryId { get; init; }
    public ObservableCollection<BookCardViewModel> Books { get; } = [];
    public bool HasMore { get; set; }
}
