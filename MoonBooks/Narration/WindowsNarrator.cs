using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;

namespace MoonBooks.Narration;

// Offline alternative for checking the roles before downloading models.
[SupportedOSPlatform("windows")]
public static class WindowsNarrator
{
    private const int Rate = 22050;

    public static double Speed(string role, int strength)
    {
        if (role.Trim() is "" or SpeechLine.Narrator) return 1;
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(role.Trim().ToUpperInvariant()));
        return 1 + ((id[0] & 1) == 0 ? 1 : -1) * (0.03 + id[1] / 5100d) * Math.Clamp(strength, 0, 100) / 100;
    }

    public static void Render(NarrationJob job, IProgress<WorkerEvent> progress, CancellationToken token)
    {
        Directory.CreateDirectory(job.Directory);
        using var synth = new SpeechSynthesizer();
        var voice = synth.GetInstalledVoices().FirstOrDefault(v =>
            v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "ru");
        if (voice != null) synth.SelectVoice(voice.VoiceInfo.Name);
        var format = new SpeechAudioFormatInfo(Rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        var preview = job.Action == "preview";
        var chapters = job.Chapters.Where(c => c.Lines.Count > 0).ToArray();
        if (preview && chapters.Length > 0)
        {
            var c = chapters.FirstOrDefault(c => c.Lines.Any(l => l.Dialogue)) ?? chapters[0];
            chapters = [c with { Lines = c.Lines.Skip(Math.Max(0, c.Lines.FindIndex(l => l.Dialogue))).Take(5).ToList() }];
        }
        var total = chapters.Sum(c => c.Lines.Count);
        if (total == 0) throw new InvalidDataException("Нет текста для озвучки.");
        var done = 0;
        foreach (var chapter in chapters)
        {
            var file = Path.Combine(job.Directory, preview ? "preview.wav" : $"{chapter.Index + 1:D4}.wav");
            var part = file + ".tmp";
            try
            {
                using (var writer = new BinaryWriter(File.Create(part)))
                {
                    writer.Write("RIFF"u8);
                    writer.Write(0);
                    writer.Write("WAVEfmt "u8);
                    writer.Write(16);
                    writer.Write((short)1);
                    writer.Write((short)1);
                    writer.Write(Rate);
                    writer.Write(Rate * 2);
                    writer.Write((short)2);
                    writer.Write((short)16);
                    writer.Write("data"u8);
                    writer.Write(0);
                    foreach (var line in chapter.Lines)
                    {
                        token.ThrowIfCancellationRequested();
                        using var stream = new MemoryStream();
                        synth.SetOutputToAudioStream(stream, format);
                        synth.Speak(new Prompt(line.Text, SynthesisTextFormat.Text));
                        synth.SetOutputToNull();
                        var samples = stream.ToArray();
                        var step = Speed(line.Role, job.Strength);
                        for (double i = 0; i < samples.Length / 2; i += step)
                        {
                            var src = (int)i * 2;
                            var a = BitConverter.ToInt16(samples, src);
                            var b = src + 3 < samples.Length ? BitConverter.ToInt16(samples, src + 2) : a;
                            writer.Write((short)(a + (b - a) * (i - (int)i)));
                        }
                        progress.Report(new("progress", $"Глава {chapter.Index + 1} · голос Windows",
                            chapter.Index, ++done, total, null));
                    }
                    var size = checked((int)writer.BaseStream.Length);
                    if (size <= 44) throw new IOException("Windows не вернула звук.");
                    writer.Seek(4, SeekOrigin.Begin);
                    writer.Write(size - 8);
                    writer.Seek(40, SeekOrigin.Begin);
                    writer.Write(size - 44);
                }
                token.ThrowIfCancellationRequested();
                File.Move(part, file, true);
            }
            finally { if (File.Exists(part)) File.Delete(part); }
        }
    }
}
