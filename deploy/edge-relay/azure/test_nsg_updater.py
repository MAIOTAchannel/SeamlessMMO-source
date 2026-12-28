import os
import runpy
import unittest
from pathlib import Path
from unittest.mock import Mock, patch


class UpdateConfirmationTests(unittest.TestCase):
    def setUp(self):
        self.main = runpy.run_path(
            str(Path(__file__).with_name("edge-relay-nsg-updater.py"))
        )["main"]
        self.desired_ip = "8.8.8.8"
        self.old_ip = "1.1.1.1"

    def run_update(self, observed_ips):
        def rule(ip):
            return {"properties": {"sourceAddressPrefix": ip, "provisioningState": "Succeeded"}}

        # Initial GET, PUT acknowledgement, then read-back observations.
        http = Mock(side_effect=[rule(self.old_ip), {}] + [rule(ip) for ip in observed_ips])
        with patch.dict(os.environ, {"NSG_ID": "/offline", "RULES": "test", "DRY_RUN": "0",
                                     "AZ_TENANT_ID": "test", "AZ_CLIENT_ID": "test",
                                     "AZ_CLIENT_SECRET": "test"}), patch.dict(self.main.__globals__, {
            "current_public_ip": lambda: self.desired_ip,
            "token": Mock(return_value="test"),
            "http": http,
            "time": Mock(),
            "log": Mock(),
        }):
            self.main()
        return [call.args[0] for call in http.call_args_list]

    def test_waits_for_new_source_after_stale_success(self):
        methods = self.run_update([self.old_ip, self.desired_ip])
        self.assertEqual(methods, ["GET", "PUT", "GET", "GET"])

    def test_reports_failure_if_old_source_persists(self):
        with self.assertRaisesRegex(RuntimeError, self.desired_ip.replace(".", r"\.")):
            self.run_update([self.old_ip] * 30)
