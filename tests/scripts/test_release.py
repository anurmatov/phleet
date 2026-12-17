"""Release installer and release-notes contracts (simulated HTTP, no network)."""
import hashlib
import os
from pathlib import Path
import platform
import stat
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
BOOTSTRAP = "curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash"
TAG = "v0.1.0"
NEXT = "v0.1.1"


def current_platform_asset() -> str:
    sys_name = platform.system().lower()
    machine = platform.machine().lower()
    arch = "arm64" if machine in ("arm64", "aarch64") else "amd64"
    return f"phleet-{sys_name}-{arch}"


class ReleaseInstaller(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        (self.root / "bin").mkdir()
        self.install_dir = self.root / "installed"
        self.asset = current_platform_asset()
        self.env = {
            **os.environ,
            "PATH": f"{self.root / 'bin'}:{os.environ['PATH']}",
            "HOME": str(self.root / "home"),
            "REPO": str(ROOT),
            "FIXTURES": str(self.root),
            "PHLEET_INSTALL_DIR": str(self.install_dir),
        }
        (self.root / "home").mkdir()
        self.command("curl", r'''
[[ "${1:-}" == "-fsSL" ]] || exit 99
case "$2" in
  https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh) cat "$REPO/install.sh" ;;
  https://api.github.com/repos/anurmatov/phleet/releases/latest)
    printf '{"tag_name":"v0.1.0","draft":false,"prerelease":false}\n' ;;
  https://github.com/anurmatov/phleet/releases/download/*)
    asset="${2#*/download/}"
    [[ "${3:-}" == "-o" ]] && cp "$FIXTURES/$asset" "$4" ;;
  *) exit 99 ;;
esac
''')
        self.make_release(TAG, "#!/bin/sh\necho phleet v0.1.0\n")
        self.make_release(NEXT, "#!/bin/sh\necho phleet v0.1.1\n")

    def command(self, name, code):
        path = self.root / "bin" / name
        path.write_text("#!/usr/bin/env bash\nset -euo pipefail\n" + code)
        path.chmod(0o755)

    def make_release(self, tag, payload):
        path = self.root / tag
        path.mkdir()
        binary = path / self.asset
        binary.write_text(payload)
        digest = hashlib.sha256(binary.read_bytes()).hexdigest()
        (path / "SHA256SUMS").write_text(
            f"{'a' * 64}  phleet-{tag}.tar.gz\n{digest}  {self.asset}\n"
        )

    def test_install_downloads_verifies_and_installs_executable(self):
        got = subprocess.run(
            ["bash", "-o", "pipefail", "-c", BOOTSTRAP],
            cwd=self.root, env=self.env, capture_output=True, text=True,
        )
        self.assertEqual(got.returncode, 0, got.stdout + got.stderr)
        target = self.install_dir / "phleet"
        self.assertTrue(target.is_file())
        self.assertTrue(bool(target.stat().st_mode & stat.S_IXUSR))
        run = subprocess.run([str(target)], capture_output=True, text=True, check=True)
        self.assertEqual(run.stdout.strip(), "phleet v0.1.0")
        self.assertIn("phleet init", got.stdout)

    def test_install_accepts_explicit_version(self):
        got = subprocess.run(
            ["bash", "-o", "pipefail", "-c", f"{BOOTSTRAP} -s -- --version {NEXT}"],
            cwd=self.root, env=self.env, capture_output=True, text=True,
        )
        self.assertEqual(got.returncode, 0, got.stdout + got.stderr)
        run = subprocess.run([str(self.install_dir / "phleet")], capture_output=True, text=True, check=True)
        self.assertEqual(run.stdout.strip(), "phleet v0.1.1")

    def test_bad_checksum_and_missing_asset_install_nothing(self):
        (self.root / TAG / "SHA256SUMS").write_text(f"{'0' * 64}  {self.asset}\n")
        for tag, error in ((TAG, "SHA-256 mismatch"), ("v9.0.0", "No such file")):
            with self.subTest(tag=tag):
                got = subprocess.run(
                    ["bash", "-o", "pipefail", "-c", f"{BOOTSTRAP} -s -- --version {tag}"],
                    cwd=self.root, env=self.env, capture_output=True, text=True,
                )
                self.assertNotEqual(got.returncode, 0)
                self.assertIn(error, got.stderr)
                self.assertFalse((self.install_dir / "phleet").exists())


class ReleaseAssets(unittest.TestCase):
    def test_published_asset_names_are_unique(self):
        workflow = (ROOT / ".github/workflows/release.yml").read_text()
        expansion = next(line.strip() for line in workflow.splitlines()
                         if line.lstrip().startswith("assets=("))
        with tempfile.TemporaryDirectory() as directory:
            archive = f"phleet-{TAG}.tar.gz"
            expected = [archive, "phleet-linux-amd64", "phleet-darwin-arm64", "phleet-windows-amd64.exe"]
            for name in expected:
                (Path(directory) / name).touch()
            names = subprocess.check_output(
                ["bash", "-c", expansion + '\nprintf "%s\\n" "${assets[@]}"'],
                cwd=directory, env={**os.environ, "archive": archive}, text=True,
            ).splitlines()
            self.assertCountEqual(names, expected)
            self.assertEqual(len(names), len(set(names)))
        self.assertIn('sha256sum "${assets[@]}" > SHA256SUMS', workflow)
        self.assertIn('"${assets[@]}" SHA256SUMS image-digests.txt', workflow)
        # The third-party notices ride along (#800), outside the checksummed assets the installer reads.
        self.assertIn('"${assets[@]}" SHA256SUMS image-digests.txt THIRD-PARTY-NOTICES.md', workflow)
        self.assertNotIn('THIRD-PARTY-NOTICES.md', expansion)


class ReleaseNotes(unittest.TestCase):
    def test_groups_tagged_conventional_commits_and_excludes_other_history(self):
        with tempfile.TemporaryDirectory() as directory:
            def git(*args):
                subprocess.run(["git", "-C", directory, *args], check=True, stdout=subprocess.DEVNULL)

            git("init", "-q", "-b", "main")
            git("config", "user.email", "dev@example.com")
            git("config", "user.name", "Developer")
            git("commit", "--allow-empty", "-m", "feat: previous release")
            git("tag", "v0.0.1")
            git("commit", "--allow-empty", "-m", "feat(install): add installer")
            git("commit", "--allow-empty", "-m", "fix: verify checksums")
            git("commit", "--allow-empty", "-m", "refactor!: remove old command")
            git("commit", "--allow-empty", "-m", "fix: change default", "-m", "BREAKING CHANGE: old default removed")
            git("tag", "v0.1.0-rc.1")
            git("commit", "--allow-empty", "-m", "feat: untagged commit")
            notes = subprocess.check_output(
                ["python3", ROOT / "scripts/release-notes.py", "v0.1.0-rc.1"],
                cwd=directory, text=True,
            )
            self.assertIn("## Breaking changes\n- change default\n- remove old command", notes)
            self.assertIn("## Features\n- install: add installer", notes)
            self.assertIn("## Fixes\n- verify checksums", notes)
            self.assertNotIn("previous release", notes)
            self.assertNotIn("untagged commit", notes)


if __name__ == "__main__":
    unittest.main()
