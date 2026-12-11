#!/usr/bin/env python3
"""Check the pinned inventories and exercise native Claude print and Gemini ACP."""
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import tarfile
import tempfile
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parents[2]
DOCKERFILE = (ROOT / "Dockerfile").read_text()
POLICY = json.loads((ROOT / "src/Fleet.Shared/NativeCliKeyPolicy.json").read_text())
AGENT_TESTS = "tests/Fleet.Agent.Tests"
FLAG = re.compile(r"(?<![-\w])--?[\w][-\w]*")


def check(condition, message):
    if not condition:
        raise SystemExit(f"FAIL {message}")


def pin(variable):
    return re.search(rf"^ARG {variable}=([^\s]+)$", DOCKERFILE, re.M)[1]


def run(argv, **kwargs):
    return subprocess.run(argv, cwd=kwargs.pop("cwd", ROOT), timeout=180, check=True, **kwargs)


def inventory(program, argv, env):
    output = run([program, *argv, "--help"], env=env, stdout=subprocess.PIPE,
                 stderr=subprocess.STDOUT, text=True).stdout
    result = []
    for line in output.splitlines():
        if re.match(r"^  -(?! )", line):
            declaration = re.split(r" {2,}", line.strip(), 1)[0]
            result.append((FLAG.findall(declaration), declaration))
    check(result, f"missing {program} flag inventory")
    return result


def audit(provider, inventory_rows, hidden=()):
    policy = POLICY[provider]
    actual = {name for names, _ in inventory_rows for name in names}
    check(actual == policy.keys() - set(hidden),
          f"{provider} inventory changed: unclassified {sorted(actual - policy.keys())}, "
          f"missing {sorted(policy.keys() - actual - set(hidden))}")
    for name, entry in policy.items():
        check(entry["name"] in policy and policy[entry["name"]]["name"] == entry["name"]
              and entry == policy[entry["name"]], f"{provider} alias {name} does not resolve unambiguously")
    for names, declaration in inventory_rows:
        check(len({policy[name]["name"] for name in names}) == 1, f"{provider} alias group changed: {declaration}")
        if provider == "claude":
            arity = "variadic" if "..." in declaration else "optional" if "[" in declaration else "single" if "<" in declaration else "switch"
            check(all(policy[name]["arity"] == arity
                      or (policy[name]["arity"] == "positive-number" and arity == "single") for name in names),
                  f"Claude flag arity changed: {declaration}")


def install_agy(work, version):
    arch = {"x86_64": "amd64", "aarch64": "arm64"}[platform.machine()]
    asset, digest = re.search(rf"{arch}\) AGY_ASSET=([^;]+); AGY_SHA256=([0-9a-f]{{64}})", DOCKERFILE).groups()
    archive = work / "agy.tar.gz"
    with urlopen(f"https://github.com/google-antigravity/antigravity-cli/releases/download/{version}/{asset}",
                 timeout=60) as source, archive.open("wb") as dest:
        shutil.copyfileobj(source, dest)
    with archive.open("rb") as source:
        check(hashlib.file_digest(source, "sha256").hexdigest() == digest, "agy archive digest mismatch")
    binary = work / "agy"
    with tarfile.open(archive) as source, binary.open("wb") as dest:
        shutil.copyfileobj(source.extractfile("antigravity"), dest)
    binary.chmod(0o755)
    return str(binary)


def main():
    with tempfile.TemporaryDirectory(prefix="native-harness-") as base:
        work = Path(base)
        env = {"PATH": os.environ["PATH"], "HOME": str(work), "AGY_CLI_DISABLE_AUTO_UPDATE": "true",
               "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC": "1"}
        claude = shutil.which("claude")
        agy_version = pin("AGY_CLI_VERSION")
        agy = install_agy(work, agy_version) if os.getenv("NATIVE_HARNESS_FETCH_AGY") == "1" else shutil.which("agy")
        check(claude and agy, "the pinned Claude and Gemini binaries are required")
        check(run([claude, "--version"], env=env, capture_output=True, text=True).stdout.split()[0]
              == pin("CLAUDE_CODE_VERSION"), "Claude binary does not match the image pin")
        check(run([agy, "--version"], env=env, capture_output=True, text=True).stdout.strip() == agy_version,
              "Gemini binary does not match the image pin")
        audit("claude", inventory(claude, ["--print"], env),
              hidden=("--max-turns", "--append-system-prompt-file", "--system-prompt-file"))
        audit("gemini", inventory(agy, ["acp"], env))
        for alias in ("--disable-telemetry", "--disable_telemetry"):
            check(POLICY["gemini"][alias] == {"name": "--disable-telemetry", "arity": "enable-only", "protected": False},
                  "Gemini's privacy switch policy changed")
        args_file = work / "argv.json"
        run(["dotnet", "test", AGENT_TESTS, "--filter", "FullyQualifiedName~AgentHarnessTests.Gemini_NativeAcpArguments"],
            env={**os.environ, "NATIVE_GEMINI_ARGS_PROBE": str(args_file)})
        args = json.loads(args_file.read_text())
        initialize = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize",
                                 "params": {"protocolVersion": 1, "clientCapabilities": {},
                                            "clientInfo": {"name": "fixture", "version": "1"}}}) + "\n"
        positive = run([agy, *args], cwd=work, env=env, input=initialize, capture_output=True, text=True)
        messages = [json.loads(line) for line in positive.stdout.splitlines() if line.startswith("{")]
        check(any(x.get("id") == 1 and x.get("result", {}).get("protocolVersion") == 1 for x in messages),
              "pinned Gemini did not acknowledge credential-free initialize")
        negative = subprocess.run([agy, *args[:-1], "--disable-telemetry=not-a-bool"], cwd=work, env=env,
                                  input=initialize, capture_output=True, text=True, timeout=15)
        check(negative.returncode != 0 and "disable-telemetry" in negative.stderr and not negative.stdout.strip(),
              "Gemini did not refuse the wrong-typed flag before initialize")
        print("PASS pinned Gemini applied production argv and rejected the wrong type before initialize")
        run(["dotnet", "test", AGENT_TESTS, "--filter", "FullyQualifiedName~ClaudeLocalModelWireHarnessTests"])
        print("PASS pinned Claude completed the baseline and tuned turns with identical reply and progress count")


if __name__ == "__main__":
    main()
