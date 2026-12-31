using System.Globalization;
using Avalonia.Threading;
using MoonBooks.Reading;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public sealed partial class ReaderViewModel
{
    private SpeechPlayer? _speech;
    private string? _selectedVoice;
    private string? _speechSelection;
    private string _speechMessage = "";
    private bool _speaking;
    private bool _paused;
    private int _speechStart;
    private int _speechVersion;
    private double _speechRate;

    public bool SupportsSpeech => OperatingSystem.IsWindows();
    public bool IsSpeechPanel => Panel == ReaderPanel.Speech;
    public IReadOnlyList<string> Voices { get; private set; } = [];
    public string? SelectedVoice
    {
        get => _selectedVoice;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedVoice, value);
            this.RaisePropertyChanged(nameof(CanSpeak));
        }
    }

    public double SpeechRate
    {
        get => _speechRate;
        set
        {
            this.RaiseAndSetIfChanged(ref _speechRate, Math.Clamp(Math.Round(value), -5, 5));
            this.RaisePropertyChanged(nameof(SpeechRateLabel));
        }
    }

    public string SpeechRateLabel => $"Темп речи   {SpeechRate:+0;-0;обычный}";
    public string SpeechAction => _speechSelection is null ? "Читать до конца главы" : "Прочитать выделение";
    public bool CanSpeak => !Speaking && !string.IsNullOrEmpty(SelectedVoice);
    public bool Speaking
    {
        get => _speaking;
        private set
        {
            this.RaiseAndSetIfChanged(ref _speaking, value);
            this.RaisePropertyChanged(nameof(CanSpeak));
        }
    }
    public string PauseAction => _paused ? "Продолжить" : "Пауза";
    public string SpeechMessage
    {
        get => _speechMessage;
        private set => this.RaiseAndSetIfChanged(ref _speechMessage, value);
    }

    public void OpenSpeech(string? selection = null)
    {
        if (!OperatingSystem.IsWindows())
            return;
        StopAutoScroll();
        if (selection is not null)
            StopSpeech();
        Panel = ReaderPanel.Speech;
        if (Speaking)
            return;
        _speechSelection = selection;
        this.RaisePropertyChanged(nameof(SpeechAction));
        SpeechMessage = selection is null ? "С текущей позиции. Пробел — пауза, Esc — остановка." : "Будет прочитан только выбранный текст.";
        if (_speech is not null)
            return;
        try
        {
            _speech = new SpeechPlayer();
            _speech.Progress += OnSpeechProgress;
            _speech.Finished += OnSpeechFinished;
            var language = _session?.Metadata.Language?.Split('-')[0] ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            Voices = _speech.Voices(language);
            this.RaisePropertyChanged(nameof(Voices));
            var preferred = _settings.Current.SpeechVoice;
            SelectedVoice = Voices.Contains(preferred) ? preferred : Voices.FirstOrDefault();
            SpeechRate = _settings.Current.SpeechRate;
            if (Voices.Count == 0)
                SpeechMessage = "Установите голос в языковых параметрах Windows.";
        }
        catch (Exception ex) { SpeechError(ex); }
    }

    public async Task StartSpeechAsync()
    {
        if (!OperatingSystem.IsWindows() || _speech is null || !CanSpeak || SelectedVoice is not { } voice)
            return;
        _speechStart = Math.Clamp(CharOffset, 0, CurrentChapterText.Length);
        var text = _speechSelection ?? CurrentChapterText[_speechStart..];
        if (string.IsNullOrWhiteSpace(text))
        {
            SpeechMessage = "Достигнут конец главы.";
            return;
        }
        try
        {
            var rate = (int)SpeechRate;
            _speechVersion++;
            _paused = false;
            Speaking = true;
            SpeechMessage = "Пробел — пауза, Esc — остановка.";
            this.RaisePropertyChanged(nameof(PauseAction));
            _speech.Play(text, voice, rate);
            Panel = ReaderPanel.None;
            await _settings.UpdateAsync(s => { s.SpeechVoice = voice; s.SpeechRate = rate; });
        }
        catch (Exception ex) { SpeechError(ex); }
    }

    public void PauseSpeech()
    {
        if (!OperatingSystem.IsWindows() || !Speaking || _speech is null)
            return;
        try
        {
            _paused = !_paused;
            _speech.Pause(_paused);
            this.RaisePropertyChanged(nameof(PauseAction));
        }
        catch (Exception ex) { SpeechError(ex); }
    }

    public void StopSpeech()
    {
        if (!OperatingSystem.IsWindows() || !Speaking)
            return;
        _speechVersion++;
        Speaking = false;
        _speech?.Stop();
    }

    private void OnSpeechProgress(int offset)
    {
        var version = _speechVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || version != _speechVersion || !Speaking || _speechSelection is not null)
                return;
            CharOffset = Math.Clamp(_speechStart + offset, 0, CurrentChapterText.Length);
            var index = PageLayoutEngine.PageIndexFor(_pages, CharOffset);
            if (Spread) index -= index % 2;
            if (index != _pageIndex)
            {
                _pageIndex = index;
                ApplyPage(keepAnchor: true);
                if (ScrollMode)
                    RefreshMarks();
            }
            else
                UpdateProgress();
        });
    }

    private void OnSpeechFinished(Exception? error)
    {
        var version = _speechVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || version != _speechVersion)
                return;
            if (error is not null)
                SpeechError(error);
            else
                Speaking = false;
        });
    }

    private void SpeechError(Exception error)
    {
        StopSpeech();
        SpeechMessage = $"Не удалось прочитать текст. {error.Message}";
        Panel = ReaderPanel.Speech;
    }
}
