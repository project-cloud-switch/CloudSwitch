import importlib.util
import tempfile
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location(
    "kubernetes_guard", Path(__file__).parents[1] / "verify_kubernetes.py"
)
guard = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guard)


class KubernetesVerificationTests(unittest.TestCase):
    def setUp(self):
        self.manifest = (Path(__file__).parents[1].parent / "docker" / "k8s" / "cloudswitch.yaml").read_text(encoding="utf-8")

    def write(self, text):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name) / "manifest.yaml"
        path.write_text(text, encoding="utf-8")
        return path

    def test_accepts_complete_manifest(self):
        self.assertEqual(25, guard.verify(self.write(self.manifest)))

    def test_rejects_missing_required_deployment(self):
        with self.assertRaisesRegex(ValueError, "Required Deployment"):
            guard.verify(self.write(self.manifest.replace("name: api\n  namespace: cloudswitch", "name: removed-api\n  namespace: cloudswitch", 1)))

    def test_rejects_embedded_password(self):
        with self.assertRaisesRegex(ValueError, "Embedded secret"):
            guard.verify(self.write(self.manifest.replace("- name: ASPNETCORE_ENVIRONMENT\n              value: Development", "- name: DB_PASSWORD\n              value: plaintext-secret", 1)))


if __name__ == "__main__":
    unittest.main()
