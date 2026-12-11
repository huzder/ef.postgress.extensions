import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from ci_plan import changed, relevant
from promote_candidate import expected_files, sha256, validate_candidate, verify_repack


class CiPipelineTests(unittest.TestCase):
    def test_input_filter(self):
        for path in ("README.md", "site/index.html", "docs/guide.md", ".github/workflows/pages.yml"):
            self.assertFalse(relevant(path), path)
        for path in ("ef.postgress.extensions/Extensions.cs", "ef.postgress.extensions.Generator/NpgsqlRegistrationGenerator.cs",
                     "ef.postgress.extensions.Tests/EndToEnd/CteExecutionTests.cs", "tests/NativeConsumer/Program.cs",
                     "Directory.Build.props", ".github/workflows/build.yml", "new-build-input.props"):
            self.assertTrue(relevant(path), path)
        with patch("ci_plan.run", return_value="README.md\nsite/index.html"):
            self.assertFalse(changed("a" * 40, "b" * 40))
        with patch("ci_plan.run", return_value="README.md\ntests/NativeConsumer/Program.cs"):
            self.assertTrue(changed("a" * 40, "b" * 40))
        self.assertTrue(changed(None, "b" * 40))

    def test_candidate_tree_and_hash_are_mandatory(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            names = expected_files(42)
            for name in names:
                (directory / name).write_text(name)
            data = {"format": 1, "tree": "tree", "tag": "v0.0.0-preview.42",
                    "files": {name: sha256(directory / name) for name in names}}
            (directory / "manifest.json").write_text(json.dumps(data))
            self.assertEqual(data, validate_candidate(directory, "tree"))
            with self.assertRaisesRegex(ValueError, "Git tree"):
                validate_candidate(directory, "other")
            (directory / "fingerprint.json").write_text("tampered")
            with self.assertRaisesRegex(ValueError, "hash mismatch"):
                validate_candidate(directory, "tree")

    def test_repack_can_add_docs_but_not_replace_binaries(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            tested, candidate = root / "tested", root / "candidate"
            tested.mkdir()
            candidate.mkdir()
            for folder in (tested, candidate):
                with zipfile.ZipFile(folder / "a.nupkg", "w") as archive:
                    archive.writestr("lib/net8.0/test.dll", b"verified")
                    if folder == candidate:
                        archive.writestr("docs/cte-examples.html", "<html/>")
            verify_repack(candidate, tested)
            with zipfile.ZipFile(candidate / "a.nupkg", "w") as archive:
                archive.writestr("lib/net8.0/test.dll", b"wrong")
            with self.assertRaisesRegex(ValueError, "changed tested payload"):
                verify_repack(candidate, tested)


if __name__ == "__main__":
    unittest.main()
