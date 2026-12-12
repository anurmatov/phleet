#!/usr/bin/env python3
"""Release notes from the tagged commit, not the current default branch."""
import re
import subprocess
import sys


def git(*args):
    return subprocess.check_output(["git", *args], text=True)


def stable_version(tag):
    if re.fullmatch(r"v(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)", tag):
        return tuple(map(int, tag[1:].split(".")))
    return None


def notes(tag):
    version = stable_version(tag.split("-")[0])
    previous = [t for t in git("tag", "--merged", tag).splitlines()
                if (v := stable_version(t)) is not None and v < version]
    rev = f"{max(previous, key=stable_version)}..{tag}" if previous else tag
    parts = git("log", "--format=%s%x00%b%x00", rev).split("\0")
    sections = {name: [] for name in ("Breaking changes", "Features", "Fixes", "Other changes")}
    for subject, body in zip(parts[::2], parts[1::2]):
        match = re.fullmatch(r"([a-z]+)(?:\(([^)]+)\))?(!)?: (.+)", subject.strip())
        breaking = re.search(r"^BREAKING[ -]CHANGE:", body, re.MULTILINE)
        if not match and not breaking:
            continue
        kind, scope, bang, message = match.groups() if match else (None, None, None, subject.strip())
        section = ("Breaking changes" if bang or breaking else
                   {"feat": "Features", "fix": "Fixes"}.get(kind, "Other changes"))
        sections[section].append(f"- {scope + ': ' if scope else ''}{message}")
    return "\n\n".join(f"## {name}\n" + "\n".join(lines) for name, lines in sections.items() if lines)


if __name__ == "__main__":
    print(notes(sys.argv[1]) or "No Conventional Commits in this release.")
