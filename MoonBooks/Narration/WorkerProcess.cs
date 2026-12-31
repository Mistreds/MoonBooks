using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MoonBooks.Narration;

public sealed record NarrationJob(string Action, string Directory, IReadOnlyList<ScriptChapter> Chapters,
    string? Reference = null, int Start = 0, int Strength = 60)
{
    public IEnumerable<string> Cast => CodexRoles.Cast(Chapters);
}

public sealed record WorkerEvent(string Kind, string? Message, int Chapter, int Done, int Total,
    Dictionary<int, string>? Roles);

public static class WorkerProcess
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Runtime
    {
        get
        {
            if (Environment.GetEnvironmentVariable("MOONBOOKS_VOICE_HOME") is { Length: > 0 } path)
                return Path.GetFullPath(path);
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "MoonBooks.sln")))
                    return Path.Combine(dir.FullName, "artifacts", "voice-runtime");
            return Path.Combine(AppContext.BaseDirectory, "voice-runtime");
        }
    }

    private static string Python => Path.Combine(Runtime, ".venv", "Scripts", "python.exe");
    public static bool Installed(string model) => File.Exists(Python) &&
        File.Exists(Path.Combine(Runtime, "models", model, model == "roles"
            ? "model-00003-of-00003.safetensors" : "model.safetensors"));

    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public static async Task RunAsync(NarrationJob job, Action<WorkerEvent> report, CancellationToken token)
    {
        if (!Installed(job.Action == "analyze" ? "roles" : "speech"))
            throw new IOException("Сначала выполните pwsh ./MoonBooks/Narration/setup.ps1 в папке проекта.");
        var start = new ProcessStartInfo(Python)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Runtime,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-I", "-X", "utf8", Path.Combine(AppContext.BaseDirectory, "Narration", "worker.py") }
        };
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить Python.");
        using var cancellation = token.Register(() => Stop(process));
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, job, Json, token);
            process.StandardInput.Close();
            var complete = false;
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("MB\t", StringComparison.Ordinal)) continue;
                var evt = JsonSerializer.Deserialize<WorkerEvent>(line[3..], Json) ?? throw new InvalidDataException();
                if (evt.Kind == "error") throw new InvalidDataException(evt.Message);
                if (evt.Kind == "complete") complete = true;
                report(evt);
            }
            await process.WaitForExitAsync(token);
            await errors;
            if (!complete || process.ExitCode != 0)
                throw new IOException($"Обработчик завершился с кодом {process.ExitCode}. Проверьте установку CUDA и моделей.");
        }
        finally { Stop(process); }
    }
}
