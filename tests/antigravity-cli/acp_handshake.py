"""Signed-out handshake only, run by run.sh in its network-none container."""
import json
import os
import selectors
import shutil
import subprocess
import tempfile
import time


def main():
    binary = shutil.which("agy")
    if not binary:
        raise AssertionError("missing pinned agy")
    with tempfile.TemporaryDirectory() as home:
        # No inherited credential env, host home, provider settings, or MCP config.
        env = {"HOME": home, "XDG_CONFIG_HOME": home, "XDG_DATA_HOME": home,
               "XDG_CACHE_HOME": home, "AGY_CLI_DISABLE_AUTO_UPDATE": "true"}
        version = subprocess.check_output([binary, "--version"], env=env, cwd=home, text=True, timeout=10).strip()
        if version != os.environ["AGY_EXPECTED_VERSION"]:
            raise AssertionError("unexpected agy version")
        with subprocess.Popen([binary, "acp", "--process-per-session"], env=env, cwd=home, stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as proc:
            try:
                request = {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
                    "protocolVersion": 1, "clientCapabilities": {},
                    "clientInfo": {"name": "fleet-offline-acp-check", "version": "1"}}}
                # Initialize is the only frame written. No authenticate, session or prompt.
                proc.stdin.write(json.dumps(request).encode() + b"\n")
                proc.stdin.flush()
                with selectors.DefaultSelector() as selector:
                    selector.register(proc.stdout, selectors.EVENT_READ)
                    deadline = time.monotonic() + 10
                    data = b""
                    while len(data) < 65536 and selector.select(max(0, deadline - time.monotonic())):
                        chunk = os.read(proc.stdout.fileno(), 4096)
                        if not chunk:
                            break
                        data += chunk
                        while b"\n" in data:
                            line, data = data.split(b"\n", 1)
                            frame = json.loads(line)
                            if frame.get("id") != 1:
                                continue
                            result = frame.get("result", {})
                            if (frame.get("jsonrpc") != "2.0" or "error" in frame
                                    or result.get("protocolVersion") != 1
                                    or not any(method.get("id") == "oauth-personal"
                                               for method in result.get("authMethods", []))):
                                raise AssertionError("unexpected signed-out ACP handshake response")
                            caps = result.get("agentCapabilities", {})
                            if (caps.get("_meta", {}).get("antigravity", {}).get("systemPrompt", {}).get("append") is not True
                                    or caps.get("mcpCapabilities", {}).get("http") is not True):
                                raise AssertionError("pinned ACP did not advertise instruction append and HTTP MCP")
                            print(f"PASS pinned agy {version}: private stdio ACP 1 handshake; zero prompts")
                            return
                        if time.monotonic() >= deadline:
                            break
                raise AssertionError("pinned ACP initialize did not return a response")
            finally:
                if proc.poll() is None:
                    proc.kill()


if __name__ == "__main__":
    main()
