"""Offline integration checks. Run on Windows with py -3 python/test_linkflow.py."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
from threading import Event
import unittest
from urllib.request import build_opener, ProxyHandler

from linkflow import Link, download, NetworkError, Cancelled

DIGEST = "f9834d8f45376e9bc7061f823c525fc05db80d626feae87f62d898750cb5031f"
FIXTURE = Path(__file__).resolve().parents[1] / "tests" / "fixture.py"


class TestLinkflow(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = subprocess.Popen(
            [sys.executable, str(FIXTURE)], stdout=subprocess.PIPE, text=True)
        cls.addClassCleanup(cls.server.stdout.close)
        cls.addClassCleanup(cls.server.wait, timeout=5)
        cls.addClassCleanup(cls.server.terminate)
        cls.base = cls.server.stdout.readline().strip()
        # Windows reserves interface 1 for loopback.
        cls.links = [Link(str(i), 1, f"127.0.0.{i}") for i in range(2, 5)]

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / "sample.bin"
        self.client = build_opener(ProxyHandler({}))
        self.client.open(self.base + "/reset", data=b"").close()

    def get(self, route, count=2, **kw):
        result = download(f"{self.base}/{route}?unique=1", self.path,
                          self.links[:count], **kw)
        self.assertEqual(hashlib.sha256(self.path.read_bytes()).hexdigest(), DIGEST)
        self.assertEqual(sum(result.values()), 8388608)
        return list(result.values())

    def test_three_simultaneous_sources(self):
        self.assertTrue(all(self.get("range", 3, checksum=DIGEST)))
        with self.client.open(self.base + "/stats") as response:
            self.assertEqual(json.load(response)["/range"]["max_sources"], 3)

    def test_reassign_interrupted_range(self):
        self.assertEqual(self.get("interrupt"), [0, 8388608])

    def test_fallback(self):
        for route in ("no-range", "no-validator", "invalid-range", "change", "unknown"):
            with self.subTest(route=route):
                self.assertEqual(self.get(route).count(0), 1)
                self.path.unlink()

    def test_redirect(self):
        self.assertTrue(all(self.get("redirect")))

    def test_single_link(self):
        self.assertEqual(self.get("range", 1), [8388608])

    def test_rejections(self):
        for route in ("page", "missing"):
            with self.assertRaises(NetworkError):
                self.get(route)
        with self.assertRaisesRegex(ValueError, "SHA-256"):
            self.get("range", checksum="0" * 64)
        self.assertFalse(list(self.path.parent.iterdir()))

    def test_cancel(self):
        stop = Event()
        with self.assertRaises(Cancelled):
            self.get("slow", progress=lambda *_: stop.set(), stop=stop)
        self.assertFalse(list(self.path.parent.iterdir()))

    def test_preserve_existing(self):
        self.path.write_text("mine")
        with self.assertRaises(FileExistsError):
            self.get("range")
        self.assertEqual(self.path.read_text(), "mine")


if __name__ == "__main__":
    unittest.main(verbosity=2)
