using Avalonia;

namespace MoonBooks.Testing;

public static class AvaloniaTestHost
{
    private static readonly object Gate = new();
    private static bool _ready;

    public static void Ensure()
    {
        lock (Gate)
        {
            if (_ready || Application.Current is not null)
            {
                _ready = true;
                return;
            }

            AppBuilder.Configure<Application>()
                .UsePlatformDetect()
                .WithInterFont()
                .SetupWithoutStarting();
            _ready = true;
        }
    }
}
