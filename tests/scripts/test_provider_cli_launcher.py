"""The provider CLI launcher (#800): pinned, checksum-verified download on first use, a private cache.

A local HTTP server serves stand-in archives, so nothing here touches the internet. The launcher is
run under the names it is installed as (claude, agy) through symlinks to a copy of the script.
"""
import hashlib
import http.server
import io
import os
import pathlib
import platform
import shutil
import stat
import subprocess
import tarfile
import tempfile
import threading
import time
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
LAUNCHER = ROOT / 'scripts/provider-cli.sh'
ARCH = {'x86_64': 'amd64', 'amd64': 'amd64', 'aarch64': 'arm64', 'arm64': 'arm64'}.get(platform.machine())
OTHER_UID = 65534
FAKE = """#!/bin/sh
echo "ran $0 [$*] switch=${AGY_CLI_DISABLE_AUTO_UPDATE:-unset}"
exit "${FAKE_EXIT:-0}"
"""


def archive(member):
    data = FAKE.encode()
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode='w:gz') as tar:
        info = tarfile.TarInfo(member)
        info.size, info.mode = len(data), 0o755
        tar.addfile(info, io.BytesIO(data))
    return buffer.getvalue()


class Server:
    """Serves the archives and counts requests; each answer can be held back to overlap callers."""

    def __init__(self, files, delay=0.0):
        self.requests = 0
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                outer.requests += 1
                time.sleep(delay)
                body = files.get(self.path.lstrip('/'))
                self.send_response(200 if body is not None else 404)
                self.send_header('Content-Length', str(len(body or b'')))
                self.end_headers()
                self.wfile.write(body or b'')

            def log_message(self, *args):
                pass

        self.httpd = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()
        self.url = 'http://127.0.0.1:%d/' % self.httpd.server_address[1]

    def close(self):
        self.httpd.shutdown()
        self.httpd.server_close()


@unittest.skipUnless(ARCH and shutil.which('flock') and shutil.which('curl'), 'needs Linux amd64/arm64, flock and curl')
class ProviderCliLauncherTests(unittest.TestCase):
    def setUp(self):
        self.tmp = pathlib.Path(tempfile.mkdtemp())
        self.tmp.chmod(0o755)
        self.bin = self.tmp / 'bin'
        self.bin.mkdir()
        shutil.copy(LAUNCHER, self.bin / 'provider-cli.sh')
        (self.bin / 'provider-cli.sh').chmod(0o755)
        for name in ('claude', 'agy'):
            (self.bin / name).symlink_to('provider-cli.sh')
        self.archives = {'claude.tgz': archive('package/claude'), 'agy.tgz': archive('antigravity')}
        self.cache = self.tmp / 'cache'
        self.cache.mkdir(mode=0o700)
        self.cache.chmod(0o700)

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def serve(self, delay=0.0, sha256=None):
        server = Server(self.archives, delay)
        self.addCleanup(server.close)
        lines = []
        for tool, prefix, member, version in (('claude', 'CLAUDE_CODE', 'package/claude', '2.1.327'),
                                              ('agy', 'AGY_CLI', 'antigravity', '1.5.28')):
            digest = sha256 or hashlib.sha256(self.archives[tool + '.tgz']).hexdigest()
            lines.append('%s_VERSION=%s' % (prefix, version))
            for arch in ('AMD64', 'ARM64'):
                lines.append('%s_URL_%s=%s%s.tgz' % (prefix, arch, server.url, tool))
                lines.append('%s_SHA256_%s=%s' % (prefix, arch, digest))
            lines.append('%s_MEMBER=%s' % (prefix, member))
        self.pins = self.tmp / 'pins.env'
        self.pins.write_text('# test pins\n' + '\n'.join(lines) + '\n')
        self.pins.chmod(0o644)
        return server

    def run_tool(self, tool, *args, cache=None, uid=None, home=None, extra_env=None, wait=True):
        env = {'PATH': '%s:%s' % (self.bin, os.environ.get('PATH', '/usr/bin:/bin')),
               'PHLEET_CLI_PINS': str(self.pins), 'HOME': str(home or self.tmp)}
        if cache is not False:
            env['PHLEET_CLI_CACHE'] = str(cache or self.cache)
        env.update(extra_env or {})
        command = [str(self.bin / tool), *args]
        if uid is not None:
            command = ['setpriv', '--reuid=%d' % uid, '--regid=%d' % uid, '--clear-groups', '--', *command]
        process = subprocess.Popen(command, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        if not wait:
            return process
        out, err = process.communicate(timeout=60)
        return subprocess.CompletedProcess(command, process.returncode, out, err)

    def installed(self, tool, version, cache=None):
        return (cache or self.cache) / ('%s-%s-%s' % (tool, version, ARCH)) / tool

    def test_first_call_downloads_verifies_and_runs_then_the_cache_is_used(self):
        server = self.serve()
        first = self.run_tool('claude', '-p', 'two words', extra_env={'FAKE_EXIT': '7'})
        self.assertEqual(7, first.returncode, first.stderr)
        self.assertIn('[-p two words]', first.stdout)
        self.assertEqual(1, server.requests)
        binary = self.installed('claude', '2.1.327')
        self.assertTrue(binary.is_file() and os.access(binary, os.X_OK))
        self.assertIn('ran %s ' % binary, first.stdout)

        second = self.run_tool('claude', '--version')
        self.assertEqual(0, second.returncode, second.stderr)
        self.assertIn('[--version]', second.stdout)
        self.assertEqual(1, server.requests, 'a cached CLI is never downloaded again')
        self.assertEqual([], list(self.cache.glob('.download.*')))

    def test_agy_always_runs_with_the_update_switch(self):
        self.serve()
        result = self.run_tool('agy', 'acp', extra_env={'AGY_CLI_DISABLE_AUTO_UPDATE': ''})
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('switch=true', result.stdout)
        claude = self.run_tool('claude')
        self.assertIn('switch=unset', claude.stdout, 'only agy gets the switch')

    def test_a_wrong_checksum_runs_nothing_and_keeps_nothing(self):
        server = self.serve(sha256='0' * 64)
        result = self.run_tool('claude', '--version')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('does not match the pinned SHA-256', result.stderr)
        self.assertEqual('', result.stdout)
        self.assertEqual(1, server.requests)
        self.assertFalse(self.installed('claude', '2.1.327').parent.exists())
        self.assertEqual([], list(self.cache.glob('.download.*')))

    def test_concurrent_first_calls_download_once(self):
        server = self.serve(delay=0.5)
        processes = [self.run_tool('agy', str(n), wait=False) for n in range(4)]
        results = [p.communicate(timeout=60) + (p.returncode,) for p in processes]
        for n, (out, err, code) in enumerate(results):
            self.assertEqual(0, code, err)
            self.assertIn('[%d]' % n, out)
        self.assertEqual(1, server.requests)

    def test_a_non_root_caller_caches_under_its_home(self):
        # phleet auth on native Linux: --user uid:gid with HOME=/tmp/phleet-auth, its private staging dir.
        self.serve()
        uid = OTHER_UID if os.geteuid() == 0 else os.geteuid()
        if os.geteuid() == 0 and not shutil.which('setpriv'):
            self.skipTest('needs setpriv to run as another uid')
        home = self.tmp / 'phleet-auth'
        home.mkdir(mode=0o700)
        if os.geteuid() == 0:
            os.chown(home, uid, uid)
        result = self.run_tool('claude', 'auth', 'login', cache=False, home=home,
                               uid=uid if os.geteuid() == 0 else None)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('[auth login]', result.stdout)
        cache = home / '.cache/phleet-cli'
        self.assertEqual(0o700, stat.S_IMODE(cache.stat().st_mode))
        self.assertEqual(uid, cache.stat().st_uid)
        self.assertTrue(self.installed('claude', '2.1.327', cache).is_file())

    def test_a_cache_owned_by_another_uid_is_refused(self):
        server = self.serve()
        if os.geteuid() == 0:
            foreign = self.tmp / 'foreign'
            foreign.mkdir(mode=0o700)
            os.chown(foreign, OTHER_UID, OTHER_UID)
        else:
            foreign = pathlib.Path('/var/tmp')  # root's; this caller is not root
        result = self.run_tool('claude', '--version', cache=foreign)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('is not owned by uid %d' % os.geteuid(), result.stderr)
        self.assertEqual(('', 0), (result.stdout, server.requests))

    def test_root_never_runs_from_a_cache_another_uid_prepared(self):
        if os.geteuid() != 0 or not shutil.which('setpriv'):
            self.skipTest('needs root and setpriv to act as two uids')
        server = self.serve()
        shared = self.tmp / 'shared'
        shared.mkdir(mode=0o700)
        os.chown(shared, OTHER_UID, OTHER_UID)
        planted = self.run_tool('claude', cache=shared, uid=OTHER_UID)
        self.assertEqual(0, planted.returncode, planted.stderr)
        self.assertTrue(self.installed('claude', '2.1.327', shared).is_file())
        result = self.run_tool('claude', cache=shared)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('is not owned by uid 0', result.stderr)
        self.assertEqual('', result.stdout)
        self.assertEqual(1, server.requests)

    def test_a_symlinked_cache_is_refused(self):
        server = self.serve()
        link = self.tmp / 'link'
        link.symlink_to(self.cache)
        result = self.run_tool('claude', cache=link)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('is a symlink', result.stderr)
        self.assertEqual(('', 0), (result.stdout, server.requests))

    def test_a_cache_others_can_enter_is_refused(self):
        server = self.serve()
        self.cache.chmod(0o755)
        result = self.run_tool('claude', '--version')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('mode must be 0700', result.stderr)
        self.assertEqual(('', 0), (result.stdout, server.requests))

    def test_an_unknown_architecture_fails_clearly(self):
        server = self.serve()
        fake_uname = self.bin / 'uname'
        fake_uname.write_text('#!/bin/sh\necho riscv64\n')
        fake_uname.chmod(0o755)
        result = self.run_tool('claude', '--version')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('no pinned build for architecture riscv64', result.stderr)
        self.assertEqual(0, server.requests)


if __name__ == '__main__':
    unittest.main()
