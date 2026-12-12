"""Release script contracts. HTTP and Docker lifecycle are simulated, not host qualification."""
import errno
import hashlib
import os
from pathlib import Path
import pty
import select
import signal
import subprocess
import tarfile
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parents[2]
BOOTSTRAP = "curl -fsSL https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh | bash"
TAG = "v0.1.0"
NEXT = "v0.1.1"
THIRD_PARTY = "qdrant/qdrant:v1.20.0"


class ReleaseScripts(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        (self.root / "bin").mkdir()
        home = self.root / "home"
        (home / ".claude").mkdir(parents=True)
        (home / ".claude/.credentials.json").write_text('{"claudeAiOauth":{"expiresAt":4102444800000}}')
        self.calls = self.root / "docker-calls"
        self.env = {**os.environ, "PATH": f"{self.root / 'bin'}:{os.environ['PATH']}",
                    "HOME": str(home), "REPO": str(ROOT), "FIXTURES": str(self.root),
                    "CALLS": str(self.calls), "THIRD_PARTY": THIRD_PARTY}
        self.command("curl", r'''
case "${1:-}" in
  -fsSL) ;;
  -s) printf '{}\n200'; exit 0 ;;
  *) exit 99 ;;
esac
case "$2" in
  https://raw.githubusercontent.com/anurmatov/phleet/main/install.sh) cat "$REPO/install.sh" ;;
  https://api.github.com/repos/anurmatov/phleet/releases/latest)
    printf '{"tag_name":"v0.1.0","draft":false,"prerelease":false}\n' ;;
  https://github.com/anurmatov/phleet/releases/download/*)
    asset="${2#*/download/}"
    [[ "$3" == -o ]] && cp "$FIXTURES/$asset" "$4" ;;
  *) exit 99 ;;
esac
''')
        self.command("docker", r'''
printf '%s\n' "$*" >> "$CALLS"
case "$*" in
  'compose '*' config --images qdrant') echo qdrant/qdrant:v1.20.0 ;;
  'compose '*' config --images')
    while [[ "$1" != -f ]]; do shift; done
    sed -n 's/^ *image: \(ghcr.io\/anurmatov\/phleet-orchestrator:.*\)$/\1/p' "$2"
    echo "$THIRD_PARTY" ;;
  'image inspect fleet:'*) exit 0 ;;
  'image inspect '*|'container inspect '*|'volume inspect '*) exit 1 ;;
  'inspect '*) echo healthy ;;
  'pull '*) [[ "$2" != "${FAIL_IMAGE:-}" ]] ;;
  'compose '*' ps --quiet') echo synthetic-container ;;
esac
''')
        self.make_release(TAG)
        self.make_release(NEXT)

    def command(self, name, code):
        path = self.root / "bin" / name
        path.write_text("#!/usr/bin/env bash\nset -euo pipefail\n" + code)
        path.chmod(0o755)

    def make_release(self, tag):
        path = self.root / tag
        path.mkdir()
        archive = path / f"phleet-{tag}.tar.gz"
        with tarfile.open(archive, "w:gz") as tar:
            for name in ("install.sh", "setup.sh", "upgrade.sh", "seed.example.json",
                         ".env.example", "docker-compose.example.yml", "scripts/lib",
                         "scripts/mint-identity-token.sh"):
                tar.add(ROOT / name, arcname=name)
            for name in ("all-MiniLM-L6-v2.onnx", "all-MiniLM-L6-v2-vocab.txt"):
                fixture = path / name
                fixture.write_text("synthetic model")
                tar.add(fixture, arcname=f"models/fleet-memory/{name}")
        (path / "SHA256SUMS").write_text(f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n")

    def run_pty(self, command):
        # Keep the PTY open for actual prompts, not bytes fed to bash's script pipe.
        pid, fd = pty.fork()
        if pid == 0:
            os.chdir(self.root)
            os.execvpe("bash", ["bash", "-o", "pipefail", "-c", command], self.env)
        output = b""
        pending = iter(((b"Choice [1]:", b"1\n"), (b"Enable Fleet.Comms?", b"n\n"),
                        (b"Choice [1]:", b"1\n")))
        answer = next(pending)
        offset = 0
        deadline = time.monotonic() + 20
        try:
            while select.select([fd], [], [], max(0, deadline - time.monotonic()))[0]:
                try:
                    chunk = os.read(fd, 4096)
                except OSError as exc:
                    if exc.errno == errno.EIO:  # PTY closed by exited child
                        break
                    raise
                if not chunk:
                    break
                output += chunk
                if answer and (match := output.find(answer[0], offset)) >= 0:
                    os.write(fd, answer[1])
                    offset = match + len(answer[0])
                    answer = next(pending, None)
            else:
                os.kill(pid, signal.SIGKILL)
                self.fail(f"installer prompt timed out: {output!r}")
        finally:
            os.close(fd)
            _, status = os.waitpid(pid, 0)
        self.assertEqual(os.waitstatus_to_exitcode(status), 0, output.decode(errors="replace"))
        self.assertIsNone(answer, output.decode(errors="replace"))

    def test_literal_pipe_uses_tagged_setup_and_its_terminal(self):
        self.run_pty(BOOTSTRAP)
        calls = self.calls.read_text()
        self.assertNotIn("build ", calls)
        self.assertIn(f"pull ghcr.io/anurmatov/phleet-agent:{TAG}", calls)
        self.assertIn(f"pull ghcr.io/anurmatov/phleet-orchestrator:{TAG}", calls)
        compose = (self.root / "phleet/fleet/docker-compose.yml").read_text()
        self.assertIn(f"Provisioning__AgentImage=ghcr.io/anurmatov/phleet-agent:{TAG}", compose)
        self.assertIn(" up -d --pull never", calls)

    def test_named_build_uses_local_images_and_no_ghcr_pull(self):
        self.run_pty(f"{BOOTSTRAP} -s -- --version {NEXT} --build")
        calls = self.calls.read_text()
        self.assertIn("-t fleet:agent ", calls)
        self.assertNotIn("pull ghcr.io/", calls)
        self.assertIn("Provisioning__AgentImage=fleet:agent",
                      (self.root / "phleet/fleet/docker-compose.yml").read_text())

    def test_bad_checksum_and_missing_asset_never_run_setup(self):
        (self.root / TAG / "SHA256SUMS").write_text(f"{'0' * 64}  phleet-{TAG}.tar.gz\n")
        for tag, error in ((TAG, "SHA-256 mismatch"), ("v9.0.0", "No such file")):
            with self.subTest(tag=tag):
                got = subprocess.run(["bash", "-o", "pipefail", "-c", f"{BOOTSTRAP} -s -- --version {tag}"],
                                     cwd=self.root, env=self.env, capture_output=True, text=True)
                self.assertNotEqual(got.returncode, 0)
                self.assertIn(error, got.stderr)
                self.assertFalse((self.root / "phleet").exists())
                self.assertFalse(self.calls.exists())

    def test_two_named_upgrades_keep_state_and_pull_before_down(self):
        self.run_pty(BOOTSTRAP)
        install = self.root / "phleet"
        state = install / "fleet"
        marker = state / "workspaces" / "preserve"
        marker.write_text("existing data")
        compose = state / "docker-compose.yml"
        initial_env = (state / ".env").read_bytes()

        def upgrade(tag, fail_image=""):
            self.calls.write_text("")
            return subprocess.run(["bash", "upgrade.sh", "--version", tag], cwd=install,
                                  env={**self.env, "FAIL_IMAGE": fail_image},
                                  capture_output=True, text=True, timeout=20)

        for tag in (TAG, NEXT):
            with self.subTest(tag=tag):
                got = upgrade(tag)
                self.assertEqual(got.returncode, 0, got.stdout + got.stderr)
                calls = self.calls.read_text()
                self.assertLess(calls.index(f"pull ghcr.io/anurmatov/phleet-orchestrator:{tag}"),
                                calls.index(" down\n"))
                self.assertIn(f"Provisioning__AgentImage=ghcr.io/anurmatov/phleet-agent:{tag}", compose.read_text())
                self.assertIn(f"./releases/{tag}.", compose.read_text())
                self.assertIn("source/deploy/comms-mysql-init:", compose.read_text())
                self.assertTrue((state / "releases").is_dir())
                self.assertEqual(marker.read_text(), "existing data")
                initial_key = next(line for line in initial_env.splitlines() if line.startswith(b"FLEET_AGENT_IDENTITY_KEY="))
                self.assertIn(initial_key, (state / ".env").read_bytes())

        before = compose.read_bytes()
        got = upgrade(TAG, f"ghcr.io/anurmatov/phleet-orchestrator:{TAG}")
        self.assertNotEqual(got.returncode, 0)
        self.assertNotIn(" down\n", self.calls.read_text())
        self.assertNotIn(" up -d", self.calls.read_text())
        self.assertEqual(compose.read_bytes(), before)

    def test_build_upgrade_fetches_third_party_images_before_down(self):
        self.run_pty(BOOTSTRAP)
        install = self.root / "phleet"
        compose = install / "fleet" / "docker-compose.yml"
        before = compose.read_bytes()

        def upgrade(fail_image=""):
            self.calls.write_text("")
            return subprocess.run(["bash", "upgrade.sh", "--version", NEXT, "--build"], cwd=install,
                                  env={**self.env, "FAIL_IMAGE": fail_image},
                                  capture_output=True, text=True, timeout=20)

        # A third-party image that cannot be fetched: the running stack is left as it was.
        got = upgrade(THIRD_PARTY)
        self.assertNotEqual(got.returncode, 0, got.stdout + got.stderr)
        calls = self.calls.read_text()
        self.assertIn("-t fleet:agent ", calls)
        self.assertIn(f"pull {THIRD_PARTY}", calls)
        self.assertNotIn(" down\n", calls)
        self.assertNotIn(" up -d", calls)
        self.assertEqual(compose.read_bytes(), before)

        # Fetched before the stop; built images are found, not pulled; up never pulls.
        got = upgrade()
        self.assertEqual(got.returncode, 0, got.stdout + got.stderr)
        calls = self.calls.read_text()
        self.assertLess(calls.index(f"pull {THIRD_PARTY}"), calls.index(" down\n"))
        self.assertNotIn("pull fleet:", calls)
        self.assertIn(" up -d --pull never", calls)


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
            notes = subprocess.check_output(["python3", ROOT / "scripts/release-notes.py", "v0.1.0-rc.1"],
                                            cwd=directory, text=True)
            self.assertIn("## Breaking changes\n- change default\n- remove old command", notes)
            self.assertIn("## Features\n- install: add installer", notes)
            self.assertIn("## Fixes\n- verify checksums", notes)
            self.assertNotIn("previous release", notes)
            self.assertNotIn("untagged commit", notes)


if __name__ == "__main__":
    unittest.main()
