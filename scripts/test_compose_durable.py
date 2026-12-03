"""Resolve the opt-in durable overlay without starting a container."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

SERVER = Path(__file__).resolve().parents[1] / "server"


class ComposeDurable(unittest.TestCase):
    def config(self, directory, use_overlay=True, **settings):
        env = {k: v for k, v in os.environ.items()
               if not k.startswith(("TEAMFORGE_", "COMPOSE_"))}
        env.update(TEAMFORGE_AUTH_TOKEN="public-fixture")
        env.update(settings)
        files = ["-f", str(SERVER / "compose.yaml")]
        if use_overlay:
            files.extend(("-f", str(SERVER / "compose.durable.yaml")))
        return subprocess.run(
            ["docker", "compose", "--env-file", os.devnull, *files, "config", "--format", "json"],
            cwd=directory, env=env, capture_output=True, text=True, timeout=15, check=False,
        )

    def test_overlay_requires_explicit_paths_and_default_remains_in_memory(self):
        with tempfile.TemporaryDirectory() as temporary:
            result = self.config(temporary, use_overlay=False)
            self.assertEqual(result.returncode, 0, result.stderr)
            service = json.loads(result.stdout)["services"]["teamforge-server"]
            self.assertNotIn("TEAMFORGE_DURABLE_SESSION_DB", service["environment"])
            self.assertFalse(service.get("volumes"))
            self.assertEqual(Path(service["build"]["context"]), SERVER.parent)
            self.assertEqual(service["build"]["dockerfile"], "server/Dockerfile")
            settings = {"TEAMFORGE_DURABLE_STATE_DIR": temporary,
                        "TEAMFORGE_MANAGED_PROJECT_DIR": temporary}
            for missing in settings:
                with self.subTest(missing=missing):
                    result = self.config(temporary, **{k: v for k, v in settings.items() if k != missing})
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(missing, result.stderr)

    def test_only_sqlite_directory_is_writable_and_default_security_stays(self):
        with tempfile.TemporaryDirectory() as temporary:
            state = Path(temporary, "state")
            projects = Path(temporary, "approved-projects")
            state.mkdir()
            projects.mkdir()
            result = self.config(temporary, TEAMFORGE_DURABLE_STATE_DIR=str(state),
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
