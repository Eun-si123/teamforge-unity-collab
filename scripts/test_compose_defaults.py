"""Test Compose security policy and build inputs without starting containers."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
COMPOSE = ROOT / "server" / "compose.yaml"


class ComposeDefaults(unittest.TestCase):
    def config(self, *, durable=False, **settings):
        env = {k: v for k, v in os.environ.items()
               if not k.startswith(("TEAMFORGE_", "COMPOSE_"))}
        env.update(settings)
        files = ["-f", str(COMPOSE)]
        if durable:
            files.extend(("-f", str(COMPOSE.with_name("compose.durable.yaml"))))
        with tempfile.TemporaryDirectory() as tmp:
            return subprocess.run(
                ["docker", "compose", "--env-file", os.devnull, *files, "config", "--format", "json"],
                cwd=tmp, env=env, capture_output=True, text=True, timeout=15, check=False)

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

    def test_connection_policy_matches_server_defaults_and_keeps_explicit_capacity(self):
        cases = (
            ({}, {}),
            ({"TEAMFORGE_MAX_RETAINED_TRANSFORMS": "",
              "TEAMFORGE_MAX_LOCKS_PER_CONNECTION": ""}, {}),
            ({"TEAMFORGE_MAX_RETAINED_TRANSFORMS": "600"},
             {"maxRetainedTransforms": 600}),
            ({"TEAMFORGE_MAX_LOCKS_PER_CONNECTION": "12"},
             {"maxLocksPerConnection": 12}),
            ({"TEAMFORGE_MAX_RETAINED_TRANSFORMS": "4096",
              "TEAMFORGE_MAX_LOCKS_PER_CONNECTION": "24"},
             {"maxRetainedTransforms": 4096, "maxLocksPerConnection": 24}),
        )
        reader = (
            "import { readFileSync } from 'node:fs';"
            "import { profileFromEnv } from './server/src/config.mjs';"
            "const env = JSON.parse(readFileSync(0, 'utf8'));"
            "process.stdout.write(JSON.stringify(["
            "profileFromEnv({}).connectionPolicy, profileFromEnv(env).connectionPolicy]));"
        )
        with tempfile.TemporaryDirectory() as temporary:
            for durable in (False, True):
                overlay = ({"TEAMFORGE_DURABLE_STATE_DIR": temporary,
                            "TEAMFORGE_MANAGED_PROJECT_DIR": temporary} if durable else {})
                for settings, explicit in cases:
                    with self.subTest(durable=durable, settings=settings):
                        service = self.service(durable=durable, TEAMFORGE_AUTH_TOKEN="public-test-fixture",
                                               **overlay, **settings)
                        native, container = json.loads(subprocess.run(
                            ["node", "--input-type=module", "-e", reader],
                            input=json.dumps(service["environment"]), text=True, capture_output=True,
                            cwd=ROOT, timeout=10, check=True).stdout)
                        # The container listens internally on all interfaces while the
                        # published host binding remains covered by the loopback test.
                        self.assertEqual(container, {**native, "host": "0.0.0.0", **explicit})

    def test_explicit_lan_and_port(self):
        service = self.service(TEAMFORGE_AUTH_TOKEN="public-test-fixture",
                               TEAMFORGE_PUBLISH_HOST="192.0.2.10", TEAMFORGE_PORT="6080")
        port, = service["ports"]
        self.assertEqual(port["host_ip"], "192.0.2.10")
        self.assertEqual(str(port["published"]), "6080")
        self.assertEqual(port["target"], 5080)


    def test_overlay_requires_explicit_paths_and_default_remains_in_memory(self):
        with tempfile.TemporaryDirectory() as temporary:
            result = self.config(TEAMFORGE_AUTH_TOKEN="public-fixture")
            self.assertEqual(result.returncode, 0, result.stderr)
            service = json.loads(result.stdout)["services"]["teamforge-server"]
            self.assertNotIn("TEAMFORGE_DURABLE_SESSION_DB", service["environment"])
            self.assertFalse(service.get("volumes"))
            self.assertEqual(Path(service["build"]["context"]), COMPOSE.parent.parent)
            self.assertEqual(service["build"]["dockerfile"], "server/Dockerfile")
            settings = {"TEAMFORGE_DURABLE_STATE_DIR": temporary,
                        "TEAMFORGE_MANAGED_PROJECT_DIR": temporary}
            for missing in settings:
                with self.subTest(missing=missing):
                    result = self.config(durable=True, TEAMFORGE_AUTH_TOKEN="public-fixture",
                                         **{k: v for k, v in settings.items() if k != missing})
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(missing, result.stderr)

    def test_only_sqlite_directory_is_writable_and_default_security_stays(self):
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary, "state")
            projects = Path(temporary, "approved-projects")
            state.mkdir()
            projects.mkdir()
            result = self.config(durable=True, TEAMFORGE_AUTH_TOKEN="public-fixture",
                                 TEAMFORGE_DURABLE_STATE_DIR=str(state),
                                 TEAMFORGE_MANAGED_PROJECT_DIR=str(projects))
            self.assertEqual(result.returncode, 0, result.stderr)
            service = json.loads(result.stdout)["services"]["teamforge-server"]
            self.assertTrue(service["read_only"])
            self.assertIn("ALL", service["cap_drop"])
            self.assertIn("no-new-privileges:true", service["security_opt"])
            self.assertEqual(service["ports"][0]["host_ip"], "127.0.0.1")
            self.assertEqual(service["environment"]["TEAMFORGE_AUTH_TOKEN"], "public-fixture")
            self.assertEqual(service["environment"]["TEAMFORGE_DURABLE_SESSION_DB"],
                             "/var/lib/teamforge/sessions.sqlite")
            self.assertEqual(service["environment"]["TEAMFORGE_COMPONENT_PROJECT_ROOT"],
                             "/var/lib/teamforge-projects")
            sqlite, project = service["volumes"]
            self.assertEqual((sqlite["type"], Path(sqlite["source"]), sqlite["target"]),
                             ("bind", state, "/var/lib/teamforge"))
            self.assertEqual((project["type"], Path(project["source"]), project["target"]),
                             ("bind", projects, "/var/lib/teamforge-projects"))
            self.assertFalse(sqlite.get("read_only", False))
            self.assertTrue(project["read_only"])
            for volume in service["volumes"]:
                self.assertIn("create_host_path", volume["bind"])
                self.assertFalse(volume["bind"]["create_host_path"])


if __name__ == "__main__":
    unittest.main()
