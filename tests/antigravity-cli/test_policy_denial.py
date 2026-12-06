"""Offline matcher controls; no CLI or Docker required."""

import os
import unittest
from unittest.mock import patch

with patch.dict(os.environ, {"AGY_EXPECTED_VERSION": "1.5.14"}):
    from checks import is_native_policy_denial


READ_DENIAL = "Permission denied for read_file(/tmp/profile). Matches user-configured deny rule."


class PolicyDenialTests(unittest.TestCase):
    def test_read_denial(self):
        self.assertTrue(is_native_policy_denial({"error": READ_DENIAL}, "read_file"))

    def test_write_denial(self):
        error = "Permission denied for write_file(/tmp/profile). Matches user-configured deny rule."
        self.assertTrue(is_native_policy_denial({"error": error}, "write_file"))

    def test_command_denial(self):
        error = "Permission denied for command(printf ran; python3 -c 'print(1)'). Matches user-configured deny rule."
        self.assertTrue(is_native_policy_denial({"error": error}, "run_command"))

    def test_rejects_non_policy_and_missing_rule(self):
        for error in ("Permission denied", "open /tmp/profile: permission denied",
                      "Permission denied for read_file(/tmp/profile).",
                      "Blocked by policy", "connection refused"):
            with self.subTest(error=error):
                self.assertFalse(is_native_policy_denial({"error": error}, "read_file"))

    def test_rejects_wrong_operation(self):
        self.assertFalse(is_native_policy_denial({"error": READ_DENIAL}, "write_file"))
        self.assertFalse(is_native_policy_denial({"error": READ_DENIAL}, "run_command"))
        self.assertFalse(is_native_policy_denial({"error": READ_DENIAL}, "unknown_tool"))

    def test_rejects_incidental_or_malformed_receipts(self):
        for response in ({"output": READ_DENIAL}, {"error": "I/O error", "output": READ_DENIAL},
                         {"error": {"message": READ_DENIAL}}, READ_DENIAL, None,
                         {"error": "unrelated error: " + READ_DENIAL},
                         {"error": READ_DENIAL + " Additional output."}):
            with self.subTest(response=response):
                self.assertFalse(is_native_policy_denial(response, "read_file"))


if __name__ == "__main__":
    unittest.main()
