"""Exercise the offline protocol and the real FFmpeg pipeline without downloading weights."""
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch, Mock

import worker as w


def cue(text, dialogue=True, locked=False):
    return dict(text=text, dialogue=dialogue, role=w.UNKNOWN if dialogue else w.NARRATOR, locked=locked)


class ScriptTests(unittest.TestCase):
    def test_only_requested_valid_speaker_names_are_kept(self):
        response = 'Ниже JSON\n{"2":"Павел", "3":"Нина", "4":"../a", "5":["Нина"], "6":"Ольга-Анна"}'
        self.assertEqual(w.parse_roles(response, [2, 4, 5, 6]), {"2": "Павел", "6": "Ольга-Анна"})
        self.assertFalse(w.parse_roles("not JSON", [1]))
        self.assertFalse(w.parse_roles('{"1":"подмена\\n--cmd"}', [1]))

    def test_windows_request_each_dialogue_once_except_manual_roles(self):
        lines = [cue("Море.", False), cue("Где мы?"), cue("спросила Нина.", False),
                 cue("В бухте.", locked=True)] + [cue("Дальше " * 25) for _ in range(32)]
        windows = list(w.role_windows(lines))
        self.assertGreater(len(windows), 2)
        self.assertEqual([i for ids, _ in windows for i in ids], [1, *range(4, 36)])
        self.assertIn([2, w.NARRATOR, "спросила Нина."], windows[0][1])
        self.assertTrue(all(len(ids) <= 14 for ids, _ in windows))

    def test_long_lines_are_bounded(self):
        text = "Огонь в окне. " * 100
        parts = list(w.fragments(text))
        self.assertEqual(" ".join(parts), text.strip())
        self.assertTrue(all(len(p) <= 190 for p in w.fragments("а" * 999)))

    def test_roles_keep_variation_across_sessions(self):
        cast = {}
        original = w.voice_filter("Нина", 0.6, cast)
        self.assertNotEqual(original, w.voice_filter("Павел", 0.6, cast))
        self.assertEqual(original, w.voice_filter(" НИНА ", 0.6, json.loads(json.dumps(cast))))
        self.assertEqual("anull", w.voice_filter(w.NARRATOR, 1, cast))
        self.assertEqual("anull", w.voice_filter("Нина", 0, cast))

    def test_empty_analysis_needs_no_gpu_and_emits_protocol_completion(self):
        job = dict(action="analyze", chapters=[dict(index=1, lines=[cue("Ночь.", False)])])
        with patch("sys.stdin", io.StringIO(json.dumps(job))), patch("sys.stdout", new_callable=io.StringIO) as out:
            w.main()
        self.assertEqual('MB\t{"kind": "complete"}', out.getvalue().strip())


class AudioTests(unittest.TestCase):
    def test_real_ffmpeg_crop_render_reuse_and_reassign(self):
        import numpy as np
        import soundfile as sf
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            source = path / "образец.wav"
            sf.write(source, np.zeros(16000 * 14), 16000)
            output = path / "sample.wav"
            w.extract_reference(source, 1, output)
            self.assertEqual(160000, sf.info(output).frames)
            with self.assertRaises(ValueError):
                w.extract_reference(source, 13, output)
            a, b = cue("Тихо.", False), cue("Слышишь?")
            b["role"] = "Нина"
            job = dict(action="render", chapters=[dict(index=2, lines=[a, b])], reference=str(source))
            # Only neural inference is replaced. Use non-musical mechanical test noise.
            model = Mock()
            model.tts_model.sample_rate = w.RATE
            model.generate.return_value = np.random.default_rng(42).normal(0, 0.04, w.RATE).astype("float32")
            with patch.object(w, "load_speech", return_value=model) as load, patch.object(w, "emit"):
                w.render(job, path, path)
                self.assertEqual(2, model.generate.call_count)
                first = (path / "0003.mp3").read_bytes()
                self.assertIn(b"AI-generated speech", first)
                decoded = w.run_ffmpeg("-i", path / "0003.mp3", "-f", "s16le", "-ar", w.RATE, "pipe:1")
                self.assertGreater(len(decoded), 2 * w.RATE * 2)
                w.render(job, path, path)
                self.assertEqual(1, load.call_count)
                self.assertEqual(first, (path / "0003.mp3").read_bytes())
                b["role"] = "Павел"
                job["action"] = "preview"
                w.render(job, path, path)
                self.assertTrue((path / "preview.mp3").is_file())
                self.assertEqual(3, model.generate.call_count)

    def test_reject_remote_sample_paths(self):
        with self.assertRaises(ValueError):
            w.extract_reference(Path("https://example.invalid/x.mp3"), 0, Path("sample.wav"))


if __name__ == "__main__":
    unittest.main()
