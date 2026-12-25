"""Keep the images, live CI installs and harnesses on the reviewed CLI versions.

Claude Code and the Antigravity CLI (agy) are not redistributed in the images (#800): the launcher
fetches the archive pinned in provider-cli-pins.env, the one place that holds their versions and
checksums. Codex is still baked into the agent image, pinned in the Dockerfile.
"""
from pathlib import Path
import re
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[2]
PINS_FILE = ROOT / 'provider-cli-pins.env'
NOTICE_COPY = 'COPY THIRD-PARTY-NOTICES.md /usr/share/doc/phleet/THIRD-PARTY-NOTICES.md'


def pins():
    return dict(re.findall(r'(?m)^([A-Z0-9_]+)=(\S+)$', PINS_FILE.read_text()))


class ProviderCliPinsTests(unittest.TestCase):
    def test_the_pin_file_holds_both_arches_for_both_clis(self):
        values = pins()
        self.assertEqual('2.1.358', values['CLAUDE_CODE_VERSION'])
        self.assertEqual('1.5.28', values['AGY_CLI_VERSION'])
        self.assertEqual('package/claude', values['CLAUDE_CODE_MEMBER'])
        self.assertEqual('antigravity', values['AGY_CLI_MEMBER'])
        for prefix in ('CLAUDE_CODE', 'AGY_CLI'):
            version = values[prefix + '_VERSION']
            hashes = {arch: values['%s_SHA256_%s' % (prefix, arch)] for arch in ('AMD64', 'ARM64')}
            for arch, digest in hashes.items():
                self.assertRegex(digest, r'^[0-9a-f]{64}$')
                url = values['%s_URL_%s' % (prefix, arch)]
                self.assertTrue(url.startswith('https://'), url)
                self.assertIn(version, url, 'the URL names the pinned version')
                self.assertNotIn('latest', url)
            self.assertNotEqual(hashes['AMD64'], hashes['ARM64'])

    def test_no_other_tracked_file_holds_these_checksums(self):
        values = pins()
        digests = [v for k, v in values.items() if '_SHA256_' in k]
        tracked = subprocess.run(['git', 'ls-files', '-z'], cwd=ROOT, capture_output=True, check=True).stdout
        for name in tracked.decode().split('\0'):
            path = ROOT / name
            if not name or name == 'provider-cli-pins.env' or not path.is_file():
                continue
            text = path.read_bytes().decode(errors='ignore')
            for digest in digests:
                self.assertNotIn(digest, text, '%s repeats a pinned checksum' % name)

    def test_images_ship_the_launcher_not_the_binaries(self):
        for name, tools in (('Dockerfile', ('claude', 'agy')), ('Dockerfile.temporal', ('agy',))):
            docker = (ROOT / name).read_text()
            self.assertNotIn('@anthropic-ai/claude-code', docker, name)
            self.assertNotIn('antigravity-cli/releases', docker, name)
            self.assertNotRegex(docker, r'(?m)^ARG (CLAUDE_CODE|AGY_CLI)_VERSION', name)
            self.assertIn('COPY provider-cli-pins.env /usr/local/lib/phleet/provider-cli-pins.env', docker)
            self.assertIn('COPY scripts/provider-cli.sh /usr/local/lib/phleet/provider-cli.sh', docker)
            for tool in tools:
                self.assertIn('ln -s /usr/local/lib/phleet/provider-cli.sh /usr/local/bin/%s' % tool, docker)
                # Running either name at build time would bake the binary back into the image.
                self.assertNotRegex(docker, r'(?m)^RUN .*\b%s (--|-p|auth|login|usage)' % tool, name)
            self.assertIn('install -d -m 0700 /var/cache/phleet-cli', docker)
            self.assertRegex(docker, r'(?m)^ENV AGY_CLI_DISABLE_AUTO_UPDATE=true$', name)

    def test_codex_stays_baked_and_matches_the_native_fixture(self):
        docker = (ROOT / 'Dockerfile').read_text()
        fixture = (ROOT / 'tests/secret-proxy/mcp-headers.sh').read_text()
        self.assertRegex(docker, r'(?m)^ARG CODEX_CLI_VERSION=0\.177\.4$')
        self.assertRegex(fixture, r'(?m)^CODEX_PIN=0\.177\.4$')
        self.assertNotIn('@google/gemini-cli', docker)

    def test_harnesses_read_the_pin_file(self):
        for harness in ('tests/antigravity-cli/run.sh', 'tests/claude-local-wire/run.sh', 'tests/secret-proxy/mcp-headers.sh'):
            text = (ROOT / harness).read_text()
            self.assertIn('provider-cli-pins.env', text, harness)
            self.assertNotRegex(text, r'[0-9a-f]{64}', harness)
            self.assertNotIn('ARG CLAUDE_CODE_VERSION', text, harness)
            self.assertNotIn('ARG AGY_CLI_VERSION', text, harness)
        # Image runs with no network mount a cache the harness warmed with network first.
        for harness in ('tests/antigravity-cli/run.sh', 'tests/secret-proxy/mcp-headers.sh', 'tests/claude-local-wire/run.sh'):
            self.assertIn(':/var/cache/phleet-cli', (ROOT / harness).read_text(), harness)

    def test_active_workflow_installs_match_the_pins(self):
        docker = (ROOT / 'Dockerfile').read_text()
        versions = {
            '@anthropic-ai/claude-code': pins()['CLAUDE_CODE_VERSION'],
            '@openai/codex': re.search(r'ARG CODEX_CLI_VERSION=(\S+)', docker)[1],
        }
        installs = []
        for workflow in (ROOT / '.github/workflows').glob('*.y*ml'):
            for package, version in re.findall(r'(@anthropic-ai/claude-code|@openai/codex)@([\d.]+)', workflow.read_text()):
                installs.append(package)
                self.assertEqual(versions[package], version, str(workflow))
        self.assertIn('@openai/codex', installs)

    def test_every_published_image_ships_the_notice(self):
        listing = (ROOT / 'scripts/lib/release-images.sh').read_text()
        images = re.findall(r'(?m)^([a-z-]+) (\S*Dockerfile\S*) \.$', listing)
        self.assertEqual(11, len(images), 'every image builds from the repository root')
        self.assertTrue((ROOT / 'THIRD-PARTY-NOTICES.md').is_file())
        for component, dockerfile in images:
            text = (ROOT / dockerfile).read_text()
            final_stage = text[text.rindex('\nFROM ') if '\nFROM ' in text else 0:]
            self.assertIn(NOTICE_COPY, final_stage, '%s (%s)' % (component, dockerfile))
        for dockerfile in ('Dockerfile', 'whisper/Dockerfile'):
            text = (ROOT / dockerfile).read_text()
            self.assertIn('/usr/share/doc/phleet/ffmpeg-packages.txt', text, dockerfile)
            self.assertIn('${source:Package} ${source:Version}', text, dockerfile)

    def test_agent_image_reads_pdfs_offline(self):
        # #841: Poppler's tools are installed with the image's other media tools, checked at
        # build time like ffmpeg, and recorded per build for the notice, like FFmpeg.
        docker = (ROOT / 'Dockerfile').read_text()
        install = re.search(r'apt-get install -y --no-install-recommends ([^&\n]+)', docker)[1].split()
        self.assertIn('poppler-utils', install)
        self.assertIn('for tool in pdftotext pdfinfo pdftoppm; do', docker)
        self.assertIn('"$tool" -v >/dev/null 2>&1 || { echo "ERROR: $tool not runnable in the agent image" >&2; exit 1; }', docker)
        self.assertIn("awk '$1 == \"ii\" && $4 == \"poppler\" { print $2, $3, $4, $5 }' > /usr/share/doc/phleet/poppler-packages.txt", docker)
        self.assertIn("grep -q '^poppler-utils ' /usr/share/doc/phleet/poppler-packages.txt", docker)
        notice = (ROOT / 'THIRD-PARTY-NOTICES.md').read_text()
        self.assertIn('/usr/share/doc/phleet/poppler-packages.txt', notice)


if __name__ == '__main__':
    unittest.main()
