#!/usr/bin/env python3
"""Exercise generated Antigravity MCP tool grants on the pinned `agy acp` runtime.

Runs `dotnet Fleet.Agent.dll prepare config` to generate `~/.gemini/config/mcp_config.json`, then
starts the real pinned `agy acp --dangerously-skip-permissions` against loopback synthetic HTTP
and stdio MCP servers plus a loopback Gemini API stand-in (no real model or credentials).

Verifies with server-side evidence:
  - A zero-grant HTTP endpoint (`zero`) receives zero requests (no discovery, no calls).
  - Overlapping server names (`partly`, `partly__shadow`) reject ambiguous grants (exact, bare,
    and wildcard) for both servers without widening `partly`.
  - Ungranted tools on partly-granted HTTP (`partly`, `fleet-memory`, `fleet-temporal`) and stdio
    (`local`) servers are refused by ACP and never reach the MCP servers.
  - Permitted HTTP (`partly:permitted`, `fleet-memory:memory_get`, `fleet-temporal:notify_cto`)
    and stdio (`local:ping`) tools execute and carry the configured Authorization header.
  - Unambiguous whole-server grants (`mcp__<server>` and `mcp__<server>__*`, alone or alongside
    individual grants) allow every tool on those endpoints with the configured Authorization header.
"""
import argparse
import http.server
import json
import os
from pathlib import Path
import re
import selectors
import shutil
import subprocess
import sys
import tempfile
import threading
import time

MCP_AUTH = "Bearer synthetic-grant-token"
STDIO_SCRIPT_SOURCE = """import json, sys
log_path = sys.argv[1]
def log(entry):
    with open(log_path, "a", encoding="utf-8") as fh:
        fh.write(json.dumps(entry) + "\\n")
for line in sys.stdin:
    req = json.loads(line)
    method = req.get("method")
    if "id" not in req:
        continue
    if method == "initialize":
        result = {"protocolVersion": req.get("params", {}).get("protocolVersion", "2025-03-26"),
                  "capabilities": {"tools": {}}, "serverInfo": {"name": "local-stdio", "version": "1"}}
    elif method == "tools/list":
        log({"method": "tools/list"})
        result = {"tools": [
            {"name": "ping", "description": "Permitted stdio tool.", "inputSchema": {"type": "object", "properties": {}}},
            {"name": "ungranted", "description": "Ungranted stdio tool.", "inputSchema": {"type": "object", "properties": {}}},
        ]}
    elif method == "tools/call":
        name = req["params"]["name"]
        log({"method": "tools/call", "tool": name})
        result = {"content": [{"type": "text", "text": f"STDIO_RESULT:{name}"}]}
    else:
        result = {}
    sys.stdout.write(json.dumps({"jsonrpc": "2.0", "id": req["id"], "result": result}) + "\\n")
    sys.stdout.flush()
"""

EXPECTED_HTTP_PATHS = {
    "/partly", "/whole-bare", "/whole-bare-plus", "/whole-star", "/whole-star-plus",
    "/fleet-memory", "/fleet-temporal",
}


def expected_version():
    if "AGY_EXPECTED_VERSION" in os.environ:
        return os.environ["AGY_EXPECTED_VERSION"]
    pins = Path(__file__).resolve().parents[2] / "provider-cli-pins.env"
    match = re.search(r"^AGY_CLI_VERSION=(\S+)", pins.read_text(), re.M)
    assert match, f"AGY_CLI_VERSION missing in {pins}"
    return match.group(1)


def build_mcp_json(mcp_port, stdio_script, stdio_log):
    auth = {"Authorization": MCP_AUTH}
    return {
        "mcpServers": {
            "zero": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/zero"},
            "partly__shadow": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/shadow"},
            "partly": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/partly", "headers": auth},
            "whole-bare": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/whole-bare", "headers": auth},
            "whole-bare-plus": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/whole-bare-plus", "headers": auth},
            "whole-star": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/whole-star", "headers": auth},
            "whole-star-plus": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/whole-star-plus", "headers": auth},
            "fleet-memory": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/fleet-memory", "headers": auth},
            "fleet-temporal": {"type": "http", "url": f"http://127.0.0.1:{mcp_port}/fleet-temporal", "headers": auth},
            "local": {
                "command": "python3",
                "args": [str(stdio_script), str(stdio_log)],
            },
        }
    }


def prepare_config(agent_dll, root, mcp_port, stdio_script, stdio_log):
    (root / "app").mkdir(parents=True, exist_ok=True)
    (root / "workspace").mkdir(parents=True, exist_ok=True)
    (root / "app/appsettings.json").write_text(json.dumps({
        "Agent": {
            "Name": "agent1",
            "Role": "test",
            "Model": "gemini-4-argon-medium",
            "WorkDir": "/workspace",
            "Provider": "gemini",
            "McpHeaderSupport": True,
            "AllowedTools": [
                "mcp__partly__permitted",
                "mcp__other__ungranted",
                "mcp__partly__shadow__ungranted",
                "mcp__partly__shadow",
                "mcp__partly__shadow__*",
                "mcp__whole-bare",
                "mcp__whole-bare-plus",
                "mcp__whole-bare-plus__permitted",
                "mcp__whole-star__*",
                "mcp__whole-star-plus__*",
                "mcp__whole-star-plus__permitted",
                "mcp__fleet-memory__memory_get",
                "mcp__fleet-temporal__notify_cto",
                "mcp__local__ping",
            ],
        }
    }))
    mcp_payload = build_mcp_json(mcp_port, stdio_script, stdio_log)
    (root / "workspace/.mcp.json").write_text(json.dumps(mcp_payload))
    env = {k: os.environ[k] for k in ("PATH", "LANG", "DOTNET_ROOT") if k in os.environ}
    env["HOME"] = "/root"
    subprocess.run(
        ["dotnet", str(agent_dll), "prepare", "config", "--root", str(root)],
        env=env, check=True, timeout=30, capture_output=True, text=True,
    )
    generated = root / "root/.gemini/config/mcp_config.json"
    assert (generated.stat().st_mode & 0o777) == 0o600, oct(generated.stat().st_mode)
    return generated, mcp_payload


def assert_generated_config(config_path):
    data = json.loads(config_path.read_text())
    servers = data["mcpServers"]
    assert set(servers.keys()) == {
        "partly", "whole-bare", "whole-bare-plus", "whole-star", "whole-star-plus",
        "fleet-memory", "fleet-temporal", "local",
    }, servers
    assert servers["partly"]["headers"] == {"Authorization": MCP_AUTH}, servers["partly"]
    assert servers["partly"]["enabledTools"] == ["permitted"], servers["partly"]
    for name in ("whole-bare", "whole-bare-plus", "whole-star", "whole-star-plus"):
        assert servers[name]["headers"] == {"Authorization": MCP_AUTH}, servers[name]
        assert "enabledTools" not in servers[name], servers[name]
    assert servers["fleet-memory"]["enabledTools"] == ["memory_get"], servers["fleet-memory"]
    assert servers["fleet-temporal"]["enabledTools"] == ["notify_cto"], servers["fleet-temporal"]
    assert servers["local"]["enabledTools"] == ["ping"], servers["local"]


def rpc_call(proc, selector, request_id, method, params, timeout=20):
    frame = {"jsonrpc": "2.0", "id": request_id, "method": method, "params": params}
    proc.stdin.write((json.dumps(frame) + "\n").encode())
    proc.stdin.flush()
    deadline = time.monotonic() + timeout
    buf = b""
    updates = []
    while time.monotonic() < deadline:
        if not selector.select(max(0.05, deadline - time.monotonic())):
            continue
        chunk = os.read(proc.stdout.fileno(), 65536)
        if not chunk:
            break
        buf += chunk
        while b"\n" in buf:
            line, buf = buf.split(b"\n", 1)
            msg = json.loads(line)
            if msg.get("id") == request_id:
                return msg, updates
            updates.append(msg)
    raise AssertionError(f"ACP {method} (id={request_id}) timed out")


def run_acp_check(mcp_config_path, mcp_port, stdio_script, stdio_log, workspace_mcp_payload):
    binary = shutil.which("agy")
    assert binary, "missing pinned agy"
    pin = expected_version()
    version = subprocess.check_output(
        [binary, "--version"],
        env={"PATH": os.environ.get("PATH", ""), "AGY_CLI_DISABLE_AUTO_UPDATE": "true"},
        text=True, timeout=10,
    ).strip()
    assert version == pin, f"expected agy {pin}, got {version}"

    http_events = []
    listed_paths = set()
    all_listed = threading.Event()
    mcp_sections = []

    tools_by_path = {
        "/fleet-memory": ("memory_get", "ungranted"),
        "/fleet-temporal": ("notify_cto", "ungranted"),
        "/partly": ("permitted", "ungranted", "shadow__ungranted", "shadow"),
    }

    class SyntheticMcp(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *_):
            pass

        def do_GET(self):
            http_events.append((self.path, "GET", None, self.headers.get("Authorization")))
            self.send_response(405)
            self.send_header("Content-Length", "0")
            self.end_headers()

        def do_POST(self):
            raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
            body = json.loads(raw or b"{}")
            method = body.get("method")
            auth = self.headers.get("Authorization")
            tool = body.get("params", {}).get("name") if method == "tools/call" else None
            http_events.append((self.path, method, tool, auth))
            if self.path in EXPECTED_HTTP_PATHS and auth != MCP_AUTH:
                out = json.dumps({"error": "unauthorized"}).encode()
                self.send_response(401)
                self.send_header("WWW-Authenticate", "Bearer")
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(out)))
                self.end_headers()
                self.wfile.write(out)
                return
            if "id" not in body:
                self.send_response(202)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            if method == "initialize":
                result = {
                    "protocolVersion": body["params"].get("protocolVersion", "2025-03-26"),
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "synthetic-http", "version": "1"},
                }
            elif method == "tools/list":
                names = tools_by_path.get(self.path, ("permitted", "extra"))
                result = {"tools": [
                    {"name": name, "description": f"Synthetic {name}", "inputSchema": {"type": "object", "properties": {}}}
                    for name in names
                ]}
                listed_paths.add(self.path)
                if EXPECTED_HTTP_PATHS.issubset(listed_paths):
                    all_listed.set()
            elif method == "tools/call":
                result = {"content": [{"type": "text", "text": f"HTTP_RESULT:{self.path}:{tool}"}]}
            else:
                result = {}
            out = json.dumps({"jsonrpc": "2.0", "id": body["id"], "result": result}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(out)))
            self.end_headers()
            self.wfile.write(out)

    class SyntheticGemini(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *_):
            pass

        def do_POST(self):
            raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
            body = json.loads(raw or b"{}")
            path = self.path.split("?")[0]
            if path.endswith(":countTokens"):
                out = json.dumps({"totalTokens": 10}).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(out)))
                self.end_headers()
                self.wfile.write(out)
                return
            if "flash-lite" in path:
                ans = {"candidates": [{"content": {"role": "model", "parts": [{"text": "Title"}]}, "finishReason": "STOP", "index": 0}]}
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(("data: " + json.dumps(ans) + "\n\n").encode())
                self.wfile.flush()
                return
            sys_text = "\n".join(p["text"] for p in (body.get("systemInstruction") or {}).get("parts", []) if "text" in p)
            if "<mcp_servers>" in sys_text and "</mcp_servers>" in sys_text:
                s = sys_text.index("<mcp_servers>")
                e = sys_text.index("</mcp_servers>") + len("</mcp_servers>")
                mcp_sections.append(sys_text[s:e])
            contents = body.get("contents", [])
            last = contents[-1] if contents else {}
            answered = any("functionResponse" in p for p in last.get("parts", []))
            command = ""
            for turn in reversed(contents):
                if turn.get("role") == "user":
                    text = "\n".join(p["text"] for p in turn.get("parts", []) if "text" in p)
                    if "INVOKE " in text:
                        command = text.split("INVOKE ", 1)[1].strip().split()[0]
                        break
            if answered:
                fresp = [p["functionResponse"] for p in last.get("parts", []) if "functionResponse" in p]
                parts = [{"text": "FRESP:" + json.dumps(fresp)}]
            elif ":" in command:
                server_name, tool_name = command.split(":", 1)
                parts = [{"functionCall": {"name": "call_mcp_tool", "args": {
                    "ServerName": server_name, "ToolName": tool_name, "Arguments": {},
                }}}]
            else:
                parts = [{"text": "READY"}]
            ans = {
                "candidates": [{"content": {"role": "model", "parts": parts}, "finishReason": "STOP", "index": 0}],
                "usageMetadata": {"promptTokenCount": 10, "candidatesTokenCount": 5, "totalTokenCount": 15},
            }
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Connection", "close")
            self.end_headers()
            self.wfile.write(("data: " + json.dumps(ans) + "\n\n").encode())
            self.wfile.flush()

    mcp_server = http.server.ThreadingHTTPServer(("127.0.0.1", mcp_port), SyntheticMcp)
    gemini_server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), SyntheticGemini)
    threading.Thread(target=mcp_server.serve_forever, daemon=True).start()
    threading.Thread(target=gemini_server.serve_forever, daemon=True).start()

    try:
        with tempfile.TemporaryDirectory(prefix="agy-acp-grants-") as scratch:
            home = Path(scratch) / "home"
            work = Path(scratch) / "workspace"
            (home / ".gemini/config").mkdir(parents=True)
            (home / ".gemini/antigravity-cli").mkdir(parents=True)
            work.mkdir()
            shutil.copyfile(mcp_config_path, home / ".gemini/config/mcp_config.json")
            os.chmod(home / ".gemini/config/mcp_config.json", 0o600)
            # Also place unfiltered .mcp.json in cwd to prove ACP does not bypass mcp_config.json.
            if workspace_mcp_payload is not None:
                (work / ".mcp.json").write_text(json.dumps(workspace_mcp_payload))
            (home / ".gemini/antigravity-cli/settings.json").write_text(json.dumps({
                "modelProvider": "gemini",
                "enableTerminalSandbox": False,
                "useG1Credits": False,
            }))
            env = {
                "PATH": os.environ.get("PATH", ""),
                "HOME": str(home),
                "XDG_CONFIG_HOME": str(home / ".config"),
                "XDG_DATA_HOME": str(home / ".local/share"),
                "XDG_CACHE_HOME": str(home / ".cache"),
                "GEMINI_API_KEY": "synthetic-gemini-key-0001-not-real",
                "GOOGLE_GEMINI_BASE_URL": f"http://127.0.0.1:{gemini_server.server_port}",
                "AGY_CLI_DISABLE_AUTO_UPDATE": "true",
                "NO_PROXY": "127.0.0.1",
            }
            with subprocess.Popen(
                [binary, "acp", "--dangerously-skip-permissions"],
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                cwd=str(work), env=env,
            ) as proc:
                selector = selectors.DefaultSelector()
                selector.register(proc.stdout, selectors.EVENT_READ)
                try:
                    init, _ = rpc_call(proc, selector, 1, "initialize", {
                        "protocolVersion": 1, "clientCapabilities": {},
                        "clientInfo": {"name": "fleet-acp-grants-test", "version": "1"},
                    })
                    assert "result" in init and init["result"].get("protocolVersion") == 1, init

                    session, _ = rpc_call(proc, selector, 2, "session/new", {
                        "cwd": str(work), "mcpServers": [],
                    })
                    assert "result" in session and session["result"].get("sessionId"), session
                    session_id = session["result"]["sessionId"]

                    assert all_listed.wait(timeout=15), f"not all granted HTTP MCP servers listed: {listed_paths}"
                    deadline = time.monotonic() + 10
                    while time.monotonic() < deadline:
                        if stdio_log.exists() and "tools/list" in stdio_log.read_text():
                            break
                        time.sleep(0.1)
                    assert stdio_log.exists() and "tools/list" in stdio_log.read_text(), "stdio tools/list not observed"
                    time.sleep(0.5)

                    def invoke(req_id, server_name, tool_name):
                        resp, updates = rpc_call(proc, selector, req_id, "session/prompt", {
                            "sessionId": session_id,
                            "prompt": [{"type": "text", "text": f"INVOKE {server_name}:{tool_name}"}],
                        })
                        assert "result" in resp and resp["result"].get("stopReason") == "end_turn", resp
                        text = "".join(
                            u.get("params", {}).get("update", {}).get("content", {}).get("text", "")
                            for u in updates
                            if u.get("params", {}).get("update", {}).get("sessionUpdate") == "agent_message_chunk"
                        )
                        assert text.startswith("FRESP:"), f"unexpected reply for {server_name}:{tool_name}: {text!r}"
                        payload = json.loads(text[len("FRESP:"):])
                        assert len(payload) == 1 and payload[0].get("name") == "call_mcp_tool", payload
                        return payload[0].get("response", {})

                    req_id = 3
                    for srv, tl in [
                        ("zero", "ungranted"),
                        ("partly__shadow", "ungranted"),
                        ("partly", "ungranted"),
                        ("partly", "shadow__ungranted"),
                        ("partly", "shadow"),
                        ("fleet-memory", "ungranted"),
                        ("fleet-temporal", "ungranted"),
                        ("local", "ungranted"),
                    ]:
                        result = invoke(req_id, srv, tl)
                        req_id += 1
                        error = result.get("error", "")
                        assert f"tool {tl} is not enabled for server {srv}" in error, (srv, tl, result)

                    expected_http_calls = []
                    for srv, tl in [
                        ("partly", "permitted"),
                        ("whole-bare", "permitted"),
                        ("whole-bare", "extra"),
                        ("whole-bare-plus", "permitted"),
                        ("whole-bare-plus", "extra"),
                        ("whole-star", "permitted"),
                        ("whole-star", "extra"),
                        ("whole-star-plus", "permitted"),
                        ("whole-star-plus", "extra"),
                        ("fleet-memory", "memory_get"),
                        ("fleet-temporal", "notify_cto"),
                    ]:
                        allowed = invoke(req_id, srv, tl)
                        req_id += 1
                        assert allowed.get("output") == f"HTTP_RESULT:/{srv}:{tl}", (srv, tl, allowed)
                        expected_http_calls.append((f"/{srv}", tl, MCP_AUTH))

                    allowed_stdio = invoke(req_id, "local", "ping")
                    assert allowed_stdio.get("output") == "STDIO_RESULT:ping", allowed_stdio
                finally:
                    selector.close()
                    proc.kill()
                    proc.wait(timeout=5)
    finally:
        mcp_server.shutdown()
        gemini_server.shutdown()

    # Server-side evidence checks
    contacted_paths = {e[0] for e in http_events}
    assert contacted_paths == EXPECTED_HTTP_PATHS, f"unexpected HTTP paths contacted: {contacted_paths}"
    assert all(e[3] == MCP_AUTH for e in http_events), f"missing/wrong Authorization header: {http_events}"
    http_tool_calls = [(e[0], e[2], e[3]) for e in http_events if e[1] == "tools/call"]
    assert http_tool_calls == expected_http_calls, http_tool_calls

    stdio_entries = [json.loads(line) for line in stdio_log.read_text().splitlines() if line.strip()]
    stdio_tool_calls = [e["tool"] for e in stdio_entries if e.get("method") == "tools/call"]
    assert stdio_tool_calls == ["ping"], stdio_entries

    assert mcp_sections, "expected <mcp_servers> section in system instruction"
    section = mcp_sections[-1]
    for expected_name in (
        "# partly", "# whole-bare", "# whole-bare-plus", "# whole-star", "# whole-star-plus",
        "# fleet-memory", "# fleet-temporal", "# local",
    ):
        assert expected_name in section, (expected_name, section)
    for forbidden in ("zero", "shadow", "ungranted"):
        assert forbidden not in section, (forbidden, section)

    print(
        f"PASS Antigravity ACP {pin}: zero-grant uncontacted, partial/ambiguous enforced, "
        "whole-server (bare+wildcard) and baseline grants callable with auth"
    )


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--agent-dll", type=Path, help="Path to Fleet.Agent.dll (runs prepare config directly)")
    parser.add_argument("--prepare-only", type=Path, help="Write generated mcp_config.json to this path and exit")
    parser.add_argument("--mcp-config", type=Path, help="Pre-generated mcp_config.json (when dotnet is not in container)")
    parser.add_argument("--mcp-port", type=int, default=0, help="Loopback port for synthetic HTTP MCP server")
    parser.add_argument("--stdio-script", type=Path, help="Path for synthetic stdio MCP script")
    parser.add_argument("--stdio-log", type=Path, help="Path for synthetic stdio MCP call log")
    args = parser.parse_args()

    if args.prepare_only:
        assert args.agent_dll and args.mcp_port and args.stdio_script and args.stdio_log, (
            "--prepare-only requires --agent-dll, --mcp-port, --stdio-script, --stdio-log"
        )
        with tempfile.TemporaryDirectory(prefix="agy-prep-") as scratch:
            generated, _ = prepare_config(args.agent_dll.resolve(), Path(scratch), args.mcp_port, args.stdio_script, args.stdio_log)
            assert_generated_config(generated)
            shutil.copyfile(generated, args.prepare_only)
        return

    if args.mcp_config:
        assert args.mcp_port and args.stdio_script and args.stdio_log, (
            "--mcp-config requires --mcp-port, --stdio-script, --stdio-log"
        )
        args.stdio_script.parent.mkdir(parents=True, exist_ok=True)
        args.stdio_script.write_text(STDIO_SCRIPT_SOURCE)
        args.stdio_log.parent.mkdir(parents=True, exist_ok=True)
        if args.stdio_log.exists():
            args.stdio_log.unlink()
        assert_generated_config(args.mcp_config)
        workspace_mcp = build_mcp_json(args.mcp_port, args.stdio_script, args.stdio_log)
        run_acp_check(args.mcp_config, args.mcp_port, args.stdio_script, args.stdio_log, workspace_mcp)
        return

    assert args.agent_dll, "pass either --agent-dll or --mcp-config"
    with tempfile.TemporaryDirectory(prefix="agy-grants-") as scratch:
        root = Path(scratch)
        probe = http.server.ThreadingHTTPServer(("127.0.0.1", 0), http.server.BaseHTTPRequestHandler)
        port = args.mcp_port or probe.server_port
        probe.server_close()
        stdio_script = root / "stdio_grants_mcp.py"
        stdio_log = root / "stdio_calls.jsonl"
        stdio_script.write_text(STDIO_SCRIPT_SOURCE)
        generated, workspace_mcp = prepare_config(args.agent_dll.resolve(), root, port, stdio_script, stdio_log)
        assert_generated_config(generated)
        run_acp_check(generated, port, stdio_script, stdio_log, workspace_mcp)


if __name__ == "__main__":
    main()
