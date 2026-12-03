"""Test Compose security policy and build inputs without starting containers."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

COMPOSE = Path(__file__).resolve().parents[1] / "server" / "compose.yaml"


class ComposeDefaults(unittest.TestCase):
    def config(self, **settings):
        env = {k: v for k, v in os.environ.items()
               if not k.startswith(("TEAMFORGE_", "COMPOSE_"))}
        env.update(settings)
        with tempfile.TemporaryDirectory() as tmp:
            return subprocess.run(
                ["docker", "compose", "--env-file", os.devnull,
                 "-f", str(COMPOSE), "config", "--format", "json"],
                cwd=tmp, env=env, capture_output=True, text=True, check=False)

    def service(self, **settings):
        result = self.config(**settings)
        self.assertEqual(result.returncode, 0, result.stderr)
        return json.loads(result.stdout)["services"]["teamforge-server"]

    def test_requires_explicit_credential(self):
        for settings in ({}, {"TEAMFORGE_AUTH_TOKEN": ""}):
            result = self.config(**settings)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("TEAMFORGE_AUTH_TOKEN", result.stderr)

    def test_loopback_and_least_privilege(self):
        service = self.service(TEAMFORGE_AUTH_TOKEN="public-test-fixture")
        port, = service["ports"]
        self.assertEqual(port["host_ip"], "127.0.0.1")
        self.assertEqual(str(port["published"]), "5080")
        self.assertEqual(port["target"], 5080)
        self.assertEqual(service["environment"]["TEAMFORGE_AUTH_TOKEN"], "public-test-fixture")
        self.assertTrue(service["read_only"])
        self.assertIn("ALL", service["cap_drop"])
        self.assertIn("no-new-privileges:true", service["security_opt"])

    def test_build_context_allows_only_declared_image_inputs(self):
        service = self.service(TEAMFORGE_AUTH_TOKEN="public-test-fixture")
        context = Path(service["build"]["context"])
        self.assertEqual(context, COMPOSE.parent.parent)
        dockerfile = context / service["build"]["dockerfile"]
        self.assertEqual(dockerfile, COMPOSE.parent / "Dockerfile")
        ignore_file = dockerfile.with_name(dockerfile.name + ".dockerignore")
        patterns = [line.strip() for line in ignore_file.read_text(
            encoding="utf-8").splitlines() if line.strip() and not line.lstrip().startswith("#")]
        self.assertEqual(patterns, [
            "**",
            "!server/", "!server/package.json", "!server/package-lock.json",
            "!server/LICENSE", "!server/THIRD_PARTY_NOTICES.md", "!server/src/", "!server/src/**",
            "!project-peer/", "!project-peer/src/", "!project-peer/src/**",
            "**/.env", "**/.env.*", "**/node_modules", "**/node_modules/**",
        ], "Deny by default; apply the nested local-file exclusions after allowing source")

    def test_explicit_lan_and_port(self):
        service = self.service(TEAMFORGE_AUTH_TOKEN="public-test-fixture",
                               TEAMFORGE_PUBLISH_HOST="192.0.2.10", TEAMFORGE_PORT="6080")
        port, = service["ports"]
        self.assertEqual(port["host_ip"], "192.0.2.10")
        self.assertEqual(str(port["published"]), "6080")
        self.assertEqual(port["target"], 5080)


if __name__ == "__main__":
    unittest.main()
