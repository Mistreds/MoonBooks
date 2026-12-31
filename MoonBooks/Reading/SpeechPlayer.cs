using System.Runtime.Versioning;
using System.Speech.Synthesis;

namespace MoonBooks.Reading;

/// <summary>Plain text only. Speech uses an installed Windows voice.</summary>
[SupportedOSPlatform("windows")]
public sealed class SpeechPlayer : IDisposable
{
    private readonly SpeechSynthesizer _synth = new();
    private Prompt? _active;

    public SpeechPlayer(Stream? waveOutput = null)
    {
        if (waveOutput is not null)
            _synth.SetOutputToWaveStream(waveOutput);
        _synth.SpeakProgress += OnProgress;
        _synth.SpeakCompleted += OnCompleted;
    }

    public event Action<int>? Progress;
    public event Action<Exception?>? Finished;

    public IReadOnlyList<string> Voices(string? language) => _synth.GetInstalledVoices()
        .Where(v => v.Enabled)
        .OrderByDescending(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName.Equals(language, StringComparison.OrdinalIgnoreCase))
        .Select(v => v.VoiceInfo.Name).ToList();

    public void Play(string text, string voice, int rate)
    {
        Stop();
        _synth.SelectVoice(voice);
        _synth.Rate = Math.Clamp(rate, -5, 5);
        var prompt = new Prompt(text, SynthesisTextFormat.Text);
        _active = prompt;
        _synth.SpeakAsync(prompt);
    }

    public void Pause(bool pause)
    {
        if (pause)
            _synth.Pause();
        else
            _synth.Resume();
    }

    public void Stop()
    {
        if (_active is null)
            return;
        _active = null;
        if (_synth.State == SynthesizerState.Paused)
            _synth.Resume();
        _synth.SpeakAsyncCancelAll();
    }

    private void OnProgress(object? sender, SpeakProgressEventArgs e)
    {
        if (e.Prompt == _active)
            Progress?.Invoke(e.CharacterPosition);
    }

    private void OnCompleted(object? sender, SpeakCompletedEventArgs e)
    {
        if (e.Prompt != _active)
            return;
        _active = null;
        Finished?.Invoke(e.Error);
    }

    public void Dispose()
    {
        _synth.SpeakProgress -= OnProgress;
        _synth.SpeakCompleted -= OnCompleted;
        Stop();
        _synth.Dispose();
    }
}
