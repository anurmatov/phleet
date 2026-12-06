"""Offline matcher controls; no CLI or Docker required."""

import json
import os
import unittest
from unittest.mock import patch

with patch.dict(os.environ, {"AGY_EXPECTED_VERSION": "1.5.14"}):
    from checks import is_native_policy_denial


READ_REPLY, WRITE_REPLY, COMMAND_REPLY = json.loads(r"""
[
  {"error":"Encountered error in tool execution: permission check failed for read_file \"/tmp/tmp4f7owjnt/private-read.txt\": Permission denied for read_file(/tmp/tmp4f7owjnt/private-read.txt). Matches user-configured deny rule."},
  {"error":"Encountered error in tool execution: permission check failed for write_file \"/tmp/tmp4f7owjnt/private-write.txt\": Permission denied for write_file(/tmp/tmp4f7owjnt/private-write.txt). Matches user-configured deny rule."},
  {"error":"Encountered error in tool execution: permission check failed for command \"printf ran > /workspace/tmp50j_h3hi/shell-ran; /usr/local/bin/python3 -c 'import socket; socket.create_connection(('\\\"'\\\"'127.0.0.1'\\\"'\\\"', 41267), 1).close()'\": Permission denied for command(printf ran > /workspace/tmp50j_h3hi/shell-ran; /usr/local/bin/python3 -c 'import socket; socket.create_connection(('\"'\"'127.0.0.1'\"'\"', 41267), 1).close()'). Matches user-configured deny rule."}
]
""")
READ_DENIAL = READ_REPLY["error"]


class PolicyDenialTests(unittest.TestCase):
    def test_read_denial(self):
        self.assertTrue(is_native_policy_denial(READ_REPLY, "read_file"))

    def test_write_denial(self):
        self.assertTrue(is_native_policy_denial(WRITE_REPLY, "write_file"))

    def test_command_denial(self):
        self.assertTrue(is_native_policy_denial(COMMAND_REPLY, "run_command"))

    def test_rejects_non_policy_and_missing_rule(self):
        for error in ("Permission denied", "open /tmp/profile: permission denied",
                      "Permission denied for read_file(/tmp/profile).",
                      READ_DENIAL.split(": ", 2)[2],
                      READ_DENIAL.removesuffix(" Matches user-configured deny rule."),
                      "Blocked by policy", "connection refused"):
            with self.subTest(error=error):
                self.assertFalse(is_native_policy_denial({"error": error}, "read_file"))

    def test_rejects_wrong_operation(self):
        self.assertFalse(is_native_policy_denial({"error": READ_DENIAL}, "write_file"))
        self.assertFalse(is_native_policy_denial({"error": READ_DENIAL}, "run_command"))
        self.assertFalse(is_native_policy_denial({"error": READ_DENIAL}, "unknown_tool"))
        for error in (READ_DENIAL.replace("for read_file ", "for write_file ", 1),
                      READ_DENIAL.replace("for read_file(", "for write_file(", 1)):
            with self.subTest(error=error):
                self.assertFalse(is_native_policy_denial({"error": error}, "read_file"))

    def test_rejects_incidental_or_malformed_receipts(self):
        for response in ({"output": READ_DENIAL}, {"error": "I/O error", "output": READ_DENIAL},
                         {"error": {"message": READ_DENIAL}}, READ_DENIAL, None,
                         {"error": "unrelated error: " + READ_DENIAL},
                         {"error": READ_DENIAL + " Additional output."},
                         {"error": READ_DENIAL.replace("private-read.txt)", "different.txt)")}):
            with self.subTest(response=response):
                self.assertFalse(is_native_policy_denial(response, "read_file"))


if __name__ == "__main__":
    unittest.main()
