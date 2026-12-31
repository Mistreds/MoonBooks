using System;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MoonBooks.Core.Domain;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public sealed class BookCardViewModel : ViewModelBase
{
    private static readonly Color[] Palette =
    [
        Color.Parse("#226961"), Color.Parse("#975234"), Color.Parse("#355982"),
        Color.Parse("#874A63"), Color.Parse("#625086"), Color.Parse("#56673A"),
        Color.Parse("#316373"), Color.Parse("#674C3D"),
    ];

    private Bitmap? _cover;
    private bool _coverRequested;

    public BookCardViewModel(Book book, string? coverPath, Func<BookCardViewModel, Task> open, Func<BookCardViewModel, Task> categories, Func<BookCardViewModel, Task> favorite, Func<BookCardViewModel, Task> delete, Func<BookCardViewModel, Task> remove)
    {
        Id = book.Id;
        Title = book.Title;
        Author = string.Join(", ", book.Authors.OrderBy(link => link.Order).Select(link => link.Author.Name));
        if (string.IsNullOrWhiteSpace(Author))
            Author = "Автор не указан";
        Format = book.Format.ToString().ToUpperInvariant();
        Progress = book.ReadingState?.Percent ?? 0;
        ProgressLabel = book.ReadingState is null || book.ReadingState.Status == BookStatus.NotReading
            ? "Не начата"
            : book.ReadingState.Status == BookStatus.Finished
                ? "Прочитана"
                : $"{Progress:0}%";
        CoverPath = coverPath;
        PlaceholderBrush = new SolidColorBrush(Palette[(uint)StableHash(Title) % Palette.Length]);
        IsMissing = book.IsMissing;
        IsFavorite = book.Categories.Any(link => link.Category.IsSystem && link.Category.Name == Category.FavoritesName);
        OpenCommand = ReactiveCommand.CreateFromTask(() => open(this));
        CategoriesCommand = ReactiveCommand.CreateFromTask(() => categories(this));
        FavoriteCommand = ReactiveCommand.CreateFromTask(() => favorite(this));
        DeleteCommand = ReactiveCommand.CreateFromTask(() => delete(this));
        RemoveCommand = ReactiveCommand.CreateFromTask(() => remove(this));
    }

    public long Id { get; }
    public string Title { get; }
    public string Author { get; }
    public string Format { get; }
    public double Progress { get; }
    public string ProgressLabel { get; }
    public string? CoverPath { get; }
    public IBrush PlaceholderBrush { get; }
    public bool IsFavorite { get; }
    public string FavoriteAction => IsFavorite ? "Убрать из избранного" : "В избранное";
    public bool ShowProgress => Progress > 0 && !IsMissing;
    public bool IsMissing { get; }
    public bool HasCover => _cover is not null;

    public Bitmap? Cover
    {
        get => _cover;
        private set
        {
            this.RaiseAndSetIfChanged(ref _cover, value);
            this.RaisePropertyChanged(nameof(HasCover));
        }
    }

    public ReactiveCommand<Unit, Unit> OpenCommand { get; }
    public ReactiveCommand<Unit, Unit> CategoriesCommand { get; }
    public ReactiveCommand<Unit, Unit> FavoriteCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveCommand { get; }

    public void EnsureCover()
    {
        if (_coverRequested || string.IsNullOrWhiteSpace(CoverPath))
            return;
        _coverRequested = true;
        try
        {
            Cover = new Bitmap(CoverPath);
        }
        catch (Exception)
        {
            Cover = null;
        }
    }

    private static int StableHash(string value)
    {
        var hash = 17;
        foreach (var ch in value)
            hash = hash * 31 + ch;
        return hash;
    }
}
