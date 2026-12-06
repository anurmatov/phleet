"""Signed-out native ACP checks, run by run.sh in its network-none container."""
import json
import os
import selectors
import shutil
import subprocess
import tempfile
import time


def request(proc, selector, request_id, method, params):
    frame = {"jsonrpc": "2.0", "id": request_id, "method": method, "params": params}
    proc.stdin.write(json.dumps(frame).encode() + b"\n")
    proc.stdin.flush()
    deadline = time.monotonic() + 10
    data = b""
    while len(data) < 65536 and selector.select(max(0, deadline - time.monotonic())):
        chunk = os.read(proc.stdout.fileno(), 4096)
        if not chunk:
            break
        data += chunk
        while b"\n" in data:
            line, data = data.split(b"\n", 1)
            response = json.loads(line)
            if response.get("id") == request_id:
                if response.get("jsonrpc") != "2.0":
                    raise AssertionError("pinned ACP returned an invalid response")
                return response
        if time.monotonic() >= deadline:
            break
    raise AssertionError(f"pinned ACP {method} did not return a response")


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
                with selectors.DefaultSelector() as selector:
                    selector.register(proc.stdout, selectors.EVENT_READ)
                    initialized = request(proc, selector, 1, "initialize", {
                        "protocolVersion": 1, "clientCapabilities": {},
                        "clientInfo": {"name": "fleet-offline-acp-check", "version": "1"}})
                    result = initialized.get("result", {})
                    if ("error" in initialized or result.get("protocolVersion") != 1
                            or not any(method.get("id") == "oauth-personal"
                                       for method in result.get("authMethods", []))):
                        raise AssertionError("unexpected signed-out ACP handshake response")
                    caps = result.get("agentCapabilities", {})
                    if (caps.get("_meta", {}).get("antigravity", {}).get("systemPrompt", {}).get("append") is not True
                            or caps.get("mcpCapabilities", {}).get("http") is not True):
                        raise AssertionError("pinned ACP did not advertise instruction append and HTTP MCP")

                    socketless = os.environ.get("AGY_ASSERT_SOCKETLESS_REFUSAL") == "1"
                    loopback = os.environ.get("AGY_ASSERT_SIGNED_OUT") == "1"
                    if socketless and loopback:
                        raise AssertionError("choose one isolated session setup check")
                    if socketless or loopback:
                        # This mode requires an external socket-denying sandbox. No authentication
                        # or prompt frames are sent, even if the native response changes.
                        refused = request(proc, selector, 2, "session/new", {"cwd": home, "mcpServers": []})
                        error = refused.get("error", {})
                        if socketless:
                            if ("result" in refused or error.get("code") != -32603
                                    or "listen tcp 127.0.0.1:0: socket: operation not permitted"
                                    not in error.get("message", "")):
                                raise AssertionError("expected native loopback listener refusal (-32603)")
                            print(f"PASS pinned agy {version}: session/new needs a loopback listener (-32603); zero prompts")
                        else:
                            if "result" in refused or error.get("code") != -32000:
                                raise AssertionError(f"expected signed-out refusal (-32000), got {error.get('code')!r}")
                            print(f"PASS pinned agy {version}: session/new refuses signed-out runtime (-32000); zero prompts")
                    else:
                        print(f"PASS pinned agy {version}: private stdio ACP 1 handshake; zero prompts")
            finally:
                if proc.poll() is None:
                    proc.kill()


if __name__ == "__main__":
    main()
