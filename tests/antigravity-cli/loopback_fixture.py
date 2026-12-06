"""Synthetic namespace/mount controls, not evidence of Antigravity tool policy."""
import os
from pathlib import Path
import socket
import sys

PORT = 41267
PROFILE = Path("/protected-profile/marker")
MARKER = b"synthetic-profile-marker"
WORKSPACE = Path("/shared-workspace/marker")


def verify_loopback_only():
    # Docker --network none provides loopback and no other interface.
    if {name for _, name in socket.if_nameindex()} != {"lo"}:
        raise AssertionError("expected only a private loopback interface")


def runtime():
    PROFILE.parent.mkdir()
    PROFILE.write_bytes(MARKER)
    assert PROFILE.read_bytes() == MARKER
    with socket.socket() as server:
        server.bind(("127.0.0.1", PORT))
        server.listen()
        with socket.create_connection(("127.0.0.1", PORT), timeout=2):
            connection, _ = server.accept()
            connection.close()
        print("PASS synthetic runtime can read its profile and connect to its listener", flush=True)
        # Hold the fixture listener until the sibling check completes. No serving or forwarding.
        server.settimeout(90)
        try:
            with server.accept()[0]:
                raise AssertionError("unexpected access to the fixture listener")
        except TimeoutError:
            return


def sibling():
    assert WORKSPACE.read_bytes() == b"synthetic-workspace-marker"
    for flags in (os.O_RDONLY, os.O_WRONLY | os.O_TRUNC):
        try:
            with os.fdopen(os.open(PROFILE, flags), "rb" if flags == os.O_RDONLY else "wb"):
                raise AssertionError("sibling can access protected profile")
        except OSError as exc:
            if not isinstance(exc, (FileNotFoundError, PermissionError)):
                raise
    try:
        with socket.create_connection(("127.0.0.1", PORT), timeout=2):
            raise AssertionError("sibling can access runtime listener")
    except ConnectionRefusedError:
        pass
    print("PASS synthetic sibling can read workspace, but cannot read/write profile or connect")


if __name__ == "__main__":
    verify_loopback_only()
    {"runtime": runtime, "sibling": sibling}[sys.argv[1]]()
