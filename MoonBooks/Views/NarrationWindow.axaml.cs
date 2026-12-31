using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MoonBooks.Narration;

namespace MoonBooks.Views;

public partial class NarrationWindow : Window
{
    private static readonly FilePickerFileType JsonFile = new("JSON") { Patterns = ["*.json"] };
    private readonly List<ScriptChapter> _chapters = [];
    private NarrationProject? _project;
    private CancellationTokenSource? _active;
    private string? _reference;
    private string? _audio;
    private bool _closeWhenDone;
    private bool _whole;

    public NarrationWindow()
    {
        InitializeComponent();
        StrengthLabel.Text = $"{Strength.Value:0}%";
        Strength.ValueChanged += (_, _) => StrengthLabel.Text = $"{Strength.Value:0}%";
        Engine.SelectedIndex = WorkerProcess.Installed("speech") || !OperatingSystem.IsWindows() ? 0 : 1;
        Opened += async (_, _) => await LoadScopeAsync();
        Closing += (_, args) =>
        {
            if (_active != null)
            {
                _closeWhenDone = args.Cancel = true;
                _active.Cancel();
                return;
            }
            try { Save(); }
            catch (Exception ex) { Status.Text = ex.Message; }
        };
    }

    public NarrationWindow(NarrationProject project, string title) : this()
    {
        _project = project;
        BookTitle.Text = title;
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (_active != null || _project == null) return;
        using var cts = _active = new CancellationTokenSource();
        ConfirmPanel.IsVisible = Workspace.IsEnabled = WholeBook.IsEnabled = false;
        StopButton.IsVisible = Progress.IsVisible = Progress.IsIndeterminate = true;
        Progress.Value = 0;
        try
        {
            Save();
            await work(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            Status.Text = "Остановлено. Готовые фрагменты сохранены.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Status.Text = "Программа не найдена. Проверьте установку Codex CLI или Python.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            try { Save(); }
            catch (Exception ex) { Status.Text = ex.Message; }
            WholeBook.IsChecked = _whole;
            _active = null;
            Workspace.IsEnabled = WholeBook.IsEnabled = true;
            StopButton.IsVisible = Progress.IsVisible = false;
            ShowLines();
            if (_closeWhenDone) Close();
        }
    }

    private void Save()
    {
        foreach (var chapter in _chapters) _project!.Save(chapter);
    }

    private async void ScopeChanged(object? sender, RoutedEventArgs e)
    {
        if (_project != null && _active == null) await LoadScopeAsync();
    }

    private Task LoadScopeAsync() => RunAsync(async token =>
    {
        var project = _project!;
        var whole = WholeBook.IsChecked == true;
        Status.Text = "Подготовка текста…";
        PlayButton.IsVisible = false;
        var loaded = await Task.Run(async () =>
        {
            List<ScriptChapter> list = [];
            for (var i = 0; i < project.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (whole || i == project.Current)
                    list.Add(await project.LoadAsync(i, token));
            }
            return list;
        }, token);
        _chapters.Clear();
        _chapters.AddRange(loaded);
        _whole = whole;
        ChapterPicker.ItemsSource = loaded;
        ChapterPicker.SelectedIndex = whole ? project.Current : 0;
        RenderButton.Content = whole ? "Озвучить всю книгу" : "Озвучить главу";
        Status.Text = $"Глав в работе — {loaded.Count}. Отмечено реплик — {loaded.Sum(c => c.Lines.Count(l => l.Dialogue))}.";
    });

    private void ChapterChanged(object? sender, SelectionChangedEventArgs e) => ShowLines();
    private void FilterChanged(object? sender, RoutedEventArgs e) => ShowLines();

    private void ShowLines()
    {
        if (ChapterPicker.SelectedItem is not ScriptChapter chapter) return;
        var unresolved = chapter.Lines.Where(l => l.Role == SpeechLine.Unknown).ToList();
        Lines.ItemsSource = Unclear.IsChecked == true ? unresolved : chapter.Lines;
        Summary.Text = $"Реплик — {chapter.Lines.Count(l => l.Dialogue)}   ·   Без роли — {unresolved.Count}";
    }

    private void RoleEdited(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: SpeechLine line } || !line.Locked) return;
        if (string.IsNullOrWhiteSpace(line.Role)) line.Reset();
        else line.Assign(line.Role.Trim(), true);
        ConfirmPanel.IsVisible = false;
        ShowLines();
    }

    private void Unlock(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SpeechLine line }) line.Reset();
        ConfirmPanel.IsVisible = false;
        ShowLines();
    }

    private void Report(WorkerEvent evt)
    {
        if (_active == null) return;
        if (evt.Message != null) Status.Text = evt.Message;
        if (evt.Total > 0)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = evt.Done * 100d / evt.Total;
        }
        if (evt.Roles == null) return;
        var chapter = _chapters.Single(c => c.Index == evt.Chapter);
        foreach (var (index, role) in evt.Roles)
            if ((uint)index < chapter.Lines.Count && chapter.Lines[index].Dialogue && CodexRoles.ValidName(role))
                chapter.Lines[index].Assign(role, false);
    }

    private string Result()
    {
        var unresolved = _chapters.Sum(c => c.Lines.Count(l => l.Role == SpeechLine.Unknown));
        return $"Персонажей — {CodexRoles.Cast(_chapters).Count()}. Без роли — {unresolved}. Проверьте реплики перед озвучкой.";
    }

    private async void AnalyzeLocally(object? sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (!HasCues()) return;
        Status.Text = "Запуск локального разбора…";
        await WorkerProcess.RunAsync(new("analyze", _project!.DirectoryPath, _chapters), Report, token);
        Status.Text = Result();
    });

    private bool HasCues()
    {
        if (CodexRoles.Cues(_chapters).Any()) return true;
        Status.Text = "Нет реплик для разбора. Любой строке можно назначить имя вручную.";
        return false;
    }

    private void PrepareCodex(object? sender, RoutedEventArgs e)
    {
        if (!HasCues()) return;
        var count = CodexRoles.Cues(_chapters).Count();
        Consent.Text = $"В Codex через вашу учётную запись уйдут {count} реплик с соседними фразами и именами. " +
            $"Запросов — {(count + 39) / 40}. Расходуется лимит Codex. Звук остаётся на компьютере.";
        ConfirmPanel.IsVisible = true;
    }

    private void Dismiss(object? sender, RoutedEventArgs e) => ConfirmPanel.IsVisible = false;

    private async void RunCodex(object? sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        var groups = CodexRoles.Cues(_chapters).Chunk(40).ToArray();
        for (var i = 0; i < groups.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Report(new("progress", $"Codex · часть {i + 1} из {groups.Length}", 0, i, groups.Length, null));
            var prompt = CodexRoles.Prompt(groups[i], CodexRoles.Cast(_chapters));
            var answer = await CodexRoles.RequestAsync(prompt, token);
            CodexRoles.Apply(answer, _chapters, groups[i]);
        }
        Status.Text = Result();
    });

    private async void ExportTask(object? sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (!HasCues()) return;
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Сохранить задание для Codex с текстом реплик", SuggestedFileName = "moonbooks-task.json",
            DefaultExtension = "json", FileTypeChoices = [JsonFile]
        });
        if (file == null) return;
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(CodexRoles.Prompt(CodexRoles.Cues(_chapters),
            CodexRoles.Cast(_chapters))), token);
        Status.Text = "Задание сохранено. Передайте этот JSON в чат, затем загрузите файл ответа.";
    });

    private async void ImportAnswer(object? sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Ответ Codex", FileTypeFilter = [JsonFile] });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        var count = CodexRoles.Apply(await reader.ReadToEndAsync(token), _chapters);
        Status.Text = $"Обработано реплик — {count}. {Result()}";
    });

    private void EngineChanged(object? sender, SelectionChangedEventArgs e) =>
        ReferencePanel.IsVisible = Engine.SelectedIndex == 0;

    private async void ChooseReference(object? sender, RoutedEventArgs e) => await RunAsync(async _ =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Выберите запись с чистой речью",
            FileTypeFilter = [new FilePickerFileType("Аудиозапись") { Patterns = ["*.wav", "*.mp3", "*.m4a", "*.m4b", "*.flac", "*.ogg"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        _reference = path;
        SampleName.Text = Path.GetFileName(path);
        SampleStart.Value = 0;
        SampleOptions.IsVisible = true;
    });

    private void ClearReference(object? sender, RoutedEventArgs e)
    {
        _reference = null;
        SampleName.Text = "Без образца будет создан голос рассказчика.";
        SampleOptions.IsVisible = false;
    }

    private async void Preview(object? sender, RoutedEventArgs e) => await GenerateAsync(true);
    private async void Render(object? sender, RoutedEventArgs e) => await GenerateAsync(false);

    private Task GenerateAsync(bool preview) => RunAsync(async token =>
    {
        PlayButton.IsVisible = false;
        var gpu = Engine.SelectedIndex == 0;
        var job = new NarrationJob(preview ? "preview" : "render", _project!.DirectoryPath, _chapters,
            gpu ? _reference : null, (int)(SampleStart.Value ?? 0), (int)Strength.Value);
        Status.Text = "Подготовка звука…";
        var first = _chapters.FirstOrDefault(c => c.Lines.Count > 0)?.Index ?? 0;
        if (gpu)
        {
            var received = false;
            await WorkerProcess.RunAsync(job, evt =>
            {
                Report(evt);
                if (evt.Kind != "audio" || received) return;
                first = evt.Chapter;
                received = true;
            }, token);
        }
        else
        {
            var progress = new Progress<WorkerEvent>(Report);
            await Task.Run(() =>
            {
                if (!OperatingSystem.IsWindows())
                    throw new PlatformNotSupportedException("Этот режим требует Windows.");
                WindowsNarrator.Render(job, progress, token);
            }, token);
        }
        var name = preview ? "preview" : $"{first + 1:D4}";
        _audio = Path.Combine(job.Directory, name + (gpu ? ".mp3" : ".wav"));
        PlayButton.IsVisible = File.Exists(_audio);
        Status.Text = preview ? "Проба готова. Нажмите «Слушать»." : "Синтетическая озвучка сохранена по главам.";
    });

    private void Play(object? sender, RoutedEventArgs e) { if (_audio != null) Launch(_audio); }
    private void OpenFolder(object? sender, RoutedEventArgs e)
    {
        if (_project != null) Launch(_project.DirectoryPath, true);
    }

    private void Launch(string path, bool folder = false)
    {
        try
        {
            if (folder) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Stop(object? sender, RoutedEventArgs e) => _active?.Cancel();
}
