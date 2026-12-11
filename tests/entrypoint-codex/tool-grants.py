#!/usr/bin/env python3
"""Exercise generated tool grants with the pinned app-server and a disposable HTTP MCP server."""
import http.server
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import sys
import tempfile
import threading
import time

REPO = Path(__file__).resolve().parents[2]
AGENT = Path(sys.argv[1]).resolve()
PIN = re.search(r"^ARG CODEX_CLI_VERSION=(\S+)", (REPO / "Dockerfile").read_text(), re.M)[1]
assert subprocess.check_output(["codex", "--version"], text=True).strip() == f"codex-cli {PIN}"
CALLS = []
TOOLS = [{"name": name, "description": "synthetic tool", "inputSchema": {"type": "object"}}
         for name in ("permitted", "ungranted")]


class Mcp(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        msg = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        method = msg["method"]
        if "id" not in msg:
            self.send_response(202)
            self.end_headers()
            return
        if method == "initialize":
            result = {"protocolVersion": msg["params"]["protocolVersion"], "capabilities": {"tools": {}},
                      "serverInfo": {"name": "synthetic-mcp", "version": "1"}}
        elif method == "tools/list":
            result = {"tools": TOOLS}
        elif method == "tools/call":
            CALLS.append((self.path, msg["params"]["name"], self.headers.get("X-Test-Grant")))
            result = {"content": [{"type": "text", "text": "synthetic result"}]}
        else:
            result = {"resources": [], "resourceTemplates": [], "prompts": []}
        body = json.dumps({"jsonrpc": "2.0", "id": msg["id"], "result": result}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def run(root, port):
    home = root / "root"
    (root / "app").mkdir()
    (root / "workspace").mkdir()
    home.mkdir()
    (root / "app/appsettings.json").write_text(json.dumps({"Agent": {
        "Name": "agent1", "Role": "test", "WorkDir": str(root), "Provider": "codex",
        "McpHeaderSupport": True, "AllowedTools": ["mcp__one__permitted", "mcp__other__ungranted", "mcp__one__shadow__ungranted"],
    }}))
    (root / "app/codex-root.toml").write_text("check_for_update_on_startup = false\n")
    (root / "workspace/.mcp.json").write_text(json.dumps({"mcpServers": {
        "zero": {"url": f"http://127.0.0.1:{port}/zero"},
        "one__shadow": {"url": f"http://127.0.0.1:{port}/shadow"},
        "one": {"url": f"http://127.0.0.1:{port}/one", "headers": {"X-Test-Grant": "synthetic"}},
    }}))
    env = {k: os.environ[k] for k in ("PATH", "LANG") if k in os.environ}
    env.update(HOME=str(home), CODEX_HOME=str(home / ".codex"), NO_PROXY="127.0.0.1")
    subprocess.run(["dotnet", str(AGENT), "prepare", "config", "--root", str(root)],
                   env=env, check=True, timeout=15)

    with subprocess.Popen(["codex", "app-server", "--listen", "stdio://"], cwd=root, env=env,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                          text=True) as app:
        received = queue.Queue()
        def collect():
            for line in app.stdout:
                received.put(json.loads(line))
        reader = threading.Thread(target=collect, daemon=True)
        reader.start()

        def send(msg):
            app.stdin.write(json.dumps({"jsonrpc": "2.0", **msg}) + "\n")
            app.stdin.flush()

        def call(id, method, params):
            send(dict(id=id, method=method, params=params))
            deadline = time.monotonic() + 10
            while True:
                reply = received.get(timeout=max(0, deadline - time.monotonic()))
                if reply.get("id") == id:
                    return reply

        try:
            assert "result" in call(1, "initialize", {"clientInfo": {"name": "mcp-grants", "version": "1"},
                                                        "capabilities": {"experimentalApi": True}})
            send({"method": "initialized"})
            thread = call(2, "thread/start", {"ephemeral": True})
            assert "result" in thread, thread
            thread_id = thread["result"]["thread"]["id"]
            status = call(3, "mcpServerStatus/list", {})
            servers = {server["name"]: list(server["tools"]) for server in status["result"]["data"]}
            assert servers.get("zero") == [], servers
            assert servers.get("one") == ["permitted"], servers
            assert servers.get("one__shadow") == [], servers

            def invoke(id, server, tool):
                return call(id, "mcpServer/tool/call", {"threadId": thread_id, "server": server,
                                                       "tool": tool, "arguments": {}})

            for id, server in ((4, "zero"), (5, "one"), (6, "one__shadow")):
                denied = invoke(id, server, "ungranted")
                assert "error" in denied or denied.get("result", {}).get("isError") is True, denied
            allowed = invoke(7, "one", "permitted")
            assert "result" in allowed and not allowed["result"].get("isError"), allowed
            assert CALLS == [("/one", "permitted", "synthetic")], CALLS
        finally:
            app.kill()
            app.wait(timeout=5)
            reader.join(timeout=5)


with tempfile.TemporaryDirectory(prefix="codex-grants-") as scratch:
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Mcp) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            run(Path(scratch), server.server_port)
        finally:
            server.shutdown()
            worker.join()
print(f"PASS Codex {PIN}: zero grants denied, one exact grant callable with header")
