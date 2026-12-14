"""Offline Linux archive tests. Run with python3 -B -m unittest discover -s tests/FrameRelay."""
import base64
import hashlib
import json
import os
import pathlib
import sys
import tempfile
import unittest
import unittest.mock

if "frame_relay" not in sys.modules:
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "src" / "LumineDesk.Infrastructure" / "Advisor"))
import frame_relay as relay


def image(number):
    """Use distinct byte strings to detect reordering or substitution."""
    return b"\xff\xd8" + bytes([number]) * 128 + b"\xff\xd9"


def block(number, **flags):
    """Only a structured user image slot is resolvable."""
    return {"type": "lumine_frame", "sha256": hashlib.sha256(image(number)).hexdigest(), **flags}


def message(*blocks):
    """Send a model tool result containing text that looks like a reference."""
    return {"messages": [{"role": "tool", "content": json.dumps(block(3))},
                         {"role": "user", "content": list(blocks)}]}


@unittest.skipUnless(hasattr(os, "getuid"), "Linux archive permissions")
class RelayTests(unittest.TestCase):
    """Every test uses a private throwaway directory; never contact a gateway."""

    def setUp(self):
        """Mirror the original archive writer's page and manifest layout."""
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.store = relay.Archive(temp.name)
        self.dir = self.store.root / "20260101T000000Z-123456789abc"
        self.dir.mkdir(mode=0o700)
        (self.dir / "000000").mkdir(mode=0o700)
        self.manifest = self.dir / "frames.jsonl"
        self.manifest.touch(mode=0o600)

    def write(self, seq, complete=True):
        """Append a record, optionally deferring the newline to simulate a racing writer."""
        data = image(seq)
        relative = "000000/%09d.jpg" % seq
        path = self.dir / relative
        path.touch(mode=0o600)
        path.write_bytes(data)
        record = dict(seq=seq, file=relative, request_id="%032x" % seq, bytes=len(data),
                      sha256=hashlib.sha256(data).hexdigest())
        with self.manifest.open("a") as stream:
            stream.write(json.dumps(record) + ("\n" if complete else ""))
        return path

    def test_order_and_exact_data(self):
        """The gallery reuses an identical frame but keeps all labels and positions."""
        for seq in range(1, 21):
            self.write(seq)
        guide = {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64,AQID"}}
        ids = [8, 2, 8, 1, 20, 11, 4]
        request = message(guide, *(block(i) for i in ids), block(7, current=True))
        stats = self.store.assemble(request, self.fail)
        self.assertEqual(stats, {"frames": 8, "distinct": 7, "missing": 0})
        self.assertEqual(request["messages"][0]["content"], json.dumps(block(3)))
        content = request["messages"][1]["content"]
        self.assertEqual(content[0], guide)
        self.assertEqual([base64.b64decode(item["image_url"]["url"].split(",")[1]) for item in content[1:]],
                         [image(i) for i in ids + [7]])

    def test_deleted_changed_and_incomplete_files(self):
        """A cached record cannot authorize an altered image or escape the archive."""
        first = self.write(1)
        second = self.write(2, complete=False)
        ids = ["%032x" % i for i in (1, 2)]
        self.assertEqual(list(self.store.locate(ids)), ids[:1])
        with self.manifest.open("a") as stream:
            stream.write("\n")
        self.assertEqual(list(self.store.locate(ids)), ids)
        first.write_bytes(image(4))
        self.assertEqual(list(self.store.locate(ids)), ids[1:])
        first.unlink()
        first.symlink_to(second)
        self.assertEqual(list(self.store.locate(ids)), ids[1:])
        second.chmod(0o644)
        self.assertEqual(self.store.locate(ids), {})

    def test_missing_never_pulls_history(self):
        """The current image is mandatory, missing prior frames receive an explicit label."""
        self.write(1)
        prior = message(block(2), block(1, current=True))
        self.assertEqual(self.store.assemble(prior, self.fail)["missing"], 1)
        self.assertEqual(prior["messages"][1]["content"][0]["type"], "text")
        with unittest.mock.patch.object(relay.time, "monotonic", side_effect=[0, 5]):
            with self.assertRaises(FileNotFoundError):
                self.store.assemble(message(block(1), block(2, current=True)), self.fail)

    def test_waiting_only_once(self):
        """Only a never-archived live hold is allowed to request its exact bytes."""
        def request():
            return message(block(2, current=True, waiting=True), block(3, current=True, waiting=True))
        with unittest.mock.patch.object(relay.time, "monotonic", side_effect=[0, 5]):
            ask = unittest.mock.Mock(return_value=image(3))
            self.store.assemble(request(), ask)
            ask.assert_called_once_with(block(3)["sha256"])
        self.store.assemble(request(), self.fail)

    def test_no_redirect_or_error_body(self):
        """Do not forward authorization to a redirect, echo the request, or retry a POST."""
        with unittest.mock.patch.object(relay.http.client, "HTTPConnection") as factory:
            connection = factory.return_value
            connection.getresponse.return_value.status = 307
            self.assertEqual(relay.post("http://gateway.invalid/v1", "test", b"{}"), {"status": 307, "body": ""})
            factory.assert_called_once()
            connection.request.assert_called_once()
            connection.getresponse.return_value.read.assert_not_called()
            connection.close.assert_called_once()


if __name__ == "__main__":
    unittest.main()
