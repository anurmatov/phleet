"""Offline VPS checks: run with python3 and PyYAML. No daemon or root access needed."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[2]
BOOTSTRAP = ROOT / "deploy/bootstrap-host.sh"
CLOUD = yaml.safe_load((ROOT / "deploy/cloud-init.yaml").read_text())
FILES = {entry["path"]: entry["content"] for entry in CLOUD["write_files"]}
ELESTIO = yaml.safe_load((ROOT / "elestio.yml").read_text())


class BootstrapTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.bin = Path(tmp.name)
        self.state = self.bin / "state"
        self.log = self.bin / "calls"
        self.env = dict(PATH=f"{self.bin}:{os.environ['PATH']}", LOG=str(self.log),
                        PHLEET_DIR=str(self.state), PHLEET_INSTALL_DIR=str(self.bin))
        # Stub only the download and CLI. Run the production bootstrap and wrappers.
        curl = self.bin / "curl"
        curl.write_text("""#!/bin/bash
set -eu
[[ $2 == */install.sh && $3 == -o && ! -v PHLEET_SETUP_KEY ]]
cat > "$4" <<'INSTALL'
set -eu
echo "$*" >> "$LOG"
if [[ $1 == --check ]]; then exit 0; fi
cp "$PHLEET_INSTALL_DIR/stub" "$2/phleet"
chmod +x "$2/phleet"
INSTALL
""")
        curl.chmod(0o755)
        (self.bin / "stub").write_text("""#!/bin/bash
set -eu
echo "$*" >> "$LOG"
if [[ $1 == init ]]; then
  [[ $PHLEET_SETUP_KEY == "$EXPECTED" ]]
  mkdir -p "$3"
  echo "$FLEET_ORCHESTRATOR_BIND_ADDRESS $FLEET_DASHBOARD_BIND_ADDRESS" > "$3/.env"
else
  [[ ! -v PHLEET_SETUP_KEY ]]
fi
""")

    def run_script(self, script=BOOTSTRAP, **values):
        return subprocess.run(["bash", script], env={**self.env, **values},
                              capture_output=True, text=True)

    def test_fresh_and_rerun(self):
        key = "a" * 32
        first = self.run_script(PHLEET_SETUP_KEY=key, EXPECTED=key, PHLEET_VERSION="v1.2.3")
        self.assertEqual(first.returncode, 0, first.stderr)
        self.assertNotIn(key, first.stdout + first.stderr)
        again = self.run_script()
        self.assertEqual(again.returncode, 0, again.stderr)
        self.assertEqual(self.log.read_text().splitlines(), [
            f"--check --dir {self.bin}", f"--dir {self.bin} --version v1.2.3",
            "doctor --pre-install", f"init --dir {self.state} --no-open",
            "doctor --pre-install", f"up --dir {self.state}"])
        self.assertEqual((self.state / ".env").read_text().strip(), "127.0.0.1 127.0.0.1")

    def test_bad_keys_stop_before_download(self):
        for key in ["", "a" * 31, "random_password", "REPLACE_ME_WITH_OUTPUT_OF_OPENSSL_RAND_HEX_32"]:
            with self.subTest(length=len(key)):
                result = self.run_script(PHLEET_SETUP_KEY=key)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("PHLEET_SETUP_KEY", result.stderr)
                self.assertFalse(self.log.exists())

    def test_cloud_init(self):
        script = FILES["/root/phleet-provision"]
        subprocess.run(["bash", "-n"], input=script, text=True, check=True)
        unit = FILES["/etc/systemd/system/phleet-metadata.service"]
        self.assertIn("Before=docker.service", unit)
        self.assertIn("RequiredBy=docker.service", unit)
        self.assertIn("ExecStart=/usr/sbin/nft -f /etc/phleet-metadata.nft", unit)
        rules = FILES["/etc/phleet-metadata.nft"]
        self.assertIn("hook forward priority -10", rules)
        self.assertIn("ip daddr 169.254.169.254/32 drop", rules)
        self.assertLess(script.index("enable --now phleet-metadata.service"), script.index("docker.io"))
        self.assertIn("reverse_proxy 127.0.0.1:3700", script)
        settings = self.bin / "settings"
        # Only run the input checks, never package installation.
        checks = script.split("export DEBIAN_FRONTEND")[0].replace("/root/phleet-settings", str(settings))
        for domain, error in [("REPLACE_ME", "PHLEET_DOMAIN"), ("app.example.org", "PHLEET_SETUP_KEY")]:
            settings.write_text(FILES["/root/phleet-settings"].replace("DOMAIN=REPLACE_ME", "DOMAIN=" + domain))
            result = subprocess.run(["bash"], input=checks, text=True, capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(error, result.stderr)

    def test_elestio(self):
        config = ELESTIO["config"]
        self.assertEqual(config["runTime"], "dockerCompose")
        key = "b" * 64
        for command in ["installCommand", "runCommand"]:
            script = ROOT / config[command].split()[1]
            result = self.run_script(script, PHLEET_SETUP_KEY=key, EXPECTED=key)
            self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.log.read_text().splitlines()[-1], "up --dir /opt/phleet")
        port, = ELESTIO["ports"]
        self.assertEqual((port["protocol"], port["listeningPort"], port["targetProtocol"],
                          port["targetIP"], port["targetPort"], port["isAuth"]),
                         ("HTTPS", "443", "HTTP", "172.17.0.1", "3700", False))
        self.assertEqual((self.state / ".env").read_text().strip(), "127.0.0.1 172.17.0.1")
        self.assertEqual(ELESTIO["webUI"][0]["url"], "https://[CI_CD_DOMAIN]")
