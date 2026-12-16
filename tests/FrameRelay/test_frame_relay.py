"""Offline Linux archive tests. Run with python3 -B -m unittest discover -s tests/FrameRelay."""
import base64
import hashlib
import io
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


class GatewayTests(unittest.TestCase):
    """Exercise the model request independently of archive filesystem permissions."""

    def test_cancel_only_interrupts_the_pending_gateway_socket(self):
        """No orphan response or extra acknowledgement when the cancel line races a reply."""
        import socket
        reader, writer = socket.socketpair()
        with reader, writer:
            for cancelled in (False, True, False):
                client, server = socket.socketpair()
                with client, server:
                    client.settimeout(1)
                    connection = relay.http.client.HTTPConnection("gateway.invalid")
                    connection.sock = client
                    connection.request("POST", "/", b"")
                    server.recv(2048)
                    if cancelled:
                        writer.sendall(b'{"cancel":true}\n')
                    else:
                        server.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK")
                    result = relay.receive(connection, reader)
                    self.assertEqual(result["status"], 499 if cancelled else 200)
                    if cancelled:
                        self.assertEqual(reader.recv(512), b'{"cancel":true}\n')
                    else:
                        self.assertEqual(result["body"], "OK")
                    connection.close()

    def test_max_effort_timeout_is_local_to_the_connection(self):
        """Preserve the effort in the body, with no transport hints in the gateway JSON."""
        header = dict(root="unused", baseUrl="http://gateway.invalid/v1", model="test")
        for effort, seconds in (("max", 240), ("low", 100)):
            payload = dict(model="test", stream=False, messages=[], reasoning_effort=effort)
            request = dict(payload=payload, timeoutSeconds=seconds)
            source = io.BytesIO(relay.encode(header) + b"\n" + relay.encode(request) + b"\n")
            with unittest.mock.patch.object(relay, "Archive") as archive, \
                    unittest.mock.patch.object(relay.sys, "stdin", buffer=source), \
                    unittest.mock.patch.object(relay, "send") as send, \
                    unittest.mock.patch.object(relay.http.client, "HTTPConnection") as connect:
                archive.return_value.assemble.return_value = {}
                response = connect.return_value.getresponse.return_value
                response.status, response.read.return_value = 200, b"{}"
                relay.serve()
                connect.assert_called_once_with("gateway.invalid", None, timeout=seconds)
                self.assertEqual(json.loads(connect.return_value.request.call_args.args[2]), payload)
                self.assertEqual(send.call_args_list[0].args[0]["maxEffort"], effort == "max")
                self.assertEqual(send.call_args_list[-1].args[0]["status"], 200)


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

    def test_spatial_order_and_scope(self):
        """Only a verified prior run can add one reference, before the live comparison."""
        for number in (1, 2, 3):
            self.write(number)
        engine = relay.Spatial({})
        scope = dict(run="a" * 32, frameId=552, runs=["b" * 32])
        for run, frame, digest, expected in (
                ("b" * 32, 42, block(1)["sha256"], "match"),
                ("a" * 32, 10, block(3)["sha256"], "already_shown"),
                ("c" * 32, 42, block(1)["sha256"], "unavailable"),
                ("a" * 32, 552, block(1)["sha256"], "unavailable"),
                ("a" * 32, 556, block(1)["sha256"], "unavailable"),
                ("b" * 32, 42, block(9)["sha256"], "missing")):
            payload = message(block(2), dict(type="text", text="live"), block(3, current=True))
            match = dict(run=run, frameId=frame, score=.72, sha=digest, previous=1, following=52, status="match")
            with unittest.mock.patch.object(engine, "query", return_value=match):
                result = self.store.assemble(payload, self.fail, engine, scope)
            self.assertEqual(expected, result["spatial"]["status"])
            self.assertNotIn("sha", result["spatial"])
            content = payload["messages"][-1]["content"]
            self.assertEqual("live", content[-2]["text"])
            images = [base64.b64decode(x["image_url"]["url"].split(",")[1])
                      for x in content if x["type"] == "image_url"]
            self.assertEqual(([image(1)] if expected == "match" else []) + [image(2), image(3)], images)
            self.assertEqual(len(images), result["frames"])

    def test_spatial_failure_keeps_current(self):
        """A cold, missing, or hung model cannot block live evidence or change the prompt."""
        self.write(3)
        engine = relay.Spatial({})
        for scope in (None, dict(run="a" * 32, frameId=552, runs=[])):
            payload = message(block(3, current=True))
            with unittest.mock.patch.object(engine, "query", side_effect=TimeoutError()) as query:
                result = self.store.assemble(payload, self.fail, engine, scope)
                self.assertEqual(query.call_count, int(scope is not None))
            self.assertEqual(result["frames"], 1)
            self.assertEqual(result["missing"], 0)
            self.assertEqual("image_url", payload["messages"][-1]["content"][0]["type"])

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

    def test_intervention_preview_replaces_only_its_own_image(self):
        """One private preview, never triggered by ordinary gameplay frames."""
        preview = self.store.root / "latest-intervention.jpg"
        for seq in (1, 2, 3):
            self.write(seq)
            self.store.assemble(message(block(seq, current=True, intervention=seq != 2)), self.fail)
            self.assertEqual(preview.read_bytes(), image(1 if seq == 2 else seq))
            self.assertEqual(preview.stat().st_mode & 0o077, 0)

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

    def test_live_append_does_not_scan_old_sessions(self):
        """When the live frame is late, poll its writer before scanning old history."""
        old = self.store.root / "20251201T000000Z-000000000000"
        old.mkdir(mode=0o700)
        (old / "frames.jsonl").touch(mode=0o600)
        with unittest.mock.patch.object(self.store, "scan", wraps=self.store.scan) as scans:
            with unittest.mock.patch.object(relay.time, "sleep", side_effect=lambda _: self.write(1)):
                self.store.assemble(message(block(1, current=True)), self.fail)
            self.assertEqual([call.args[1] for call in scans.call_args_list], [self.dir, self.dir])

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

    def test_paused_samples_survive_reconnect_by_run_id_and_digest(self):
        """No bulk history upload, no alternate frames, no copy of a repeated sample."""
        run = "f" * 32
        sample = block(3, current=True, waiting=True, run=run, frameId=17721)
        ask = unittest.mock.Mock(return_value=image(3))
        payload = message(block(4, current=True, waiting=True, run=run, frameId=17720), sample)
        with unittest.mock.patch.object(relay.time, "monotonic", side_effect=[0, 5]):
            stats = self.store.assemble(payload, ask)
        self.assertEqual((stats["keyframeId"], stats["keySaved"], stats["missing"]), (17721, True, 1))
        ask.assert_called_once_with(sample["sha256"])
        self.assertNotIn(run, json.dumps(payload))
        cold = relay.Archive(self.store.root)
        self.assertEqual(cold.locate_paused(run, [17720, 17721, 17722]), {"17721": sample["sha256"]})
        self.assertEqual(cold.locate_paused("e" * 32, [17721]), {})
        self.assertTrue(cold.assemble(message(dict(sample, frameId=17722)), self.fail)["keySaved"])
        saved = cold.keys / run / "17721.jpg"
        self.assertTrue(saved.samefile(cold.keys / run / "17722.jpg"))
        self.assertTrue(relay.private(saved))
        self.assertEqual(saved.read_bytes(), image(3))
        self.write(1)
        replay = message(block(3), block(1, current=True))
        self.assertEqual(cold.assemble(replay, self.fail)["missing"], 0)
        data = replay["messages"][1]["content"][0]["image_url"]["url"]
        self.assertEqual(base64.b64decode(data.split(",")[1]), image(3))
        self.assertFalse(cold.save_keyframe(run, 17721, block(1)["sha256"], image(1)))
        self.assertEqual(saved.read_bytes(), image(3))
        saved.write_bytes(image(2))
        self.assertEqual(cold.locate_paused(run, [17721]), {})
        self.assertEqual(cold.assemble(message(block(3), block(1, current=True)), self.fail)["missing"], 1)

    def test_invalid_or_unwritable_locations_do_not_break_a_live_request(self):
        """Fail closed on invalid names and unsafe folders, continue vision with verified bytes."""
        run = "d" * 32
        for name, frame in (("../", 2), ("0" * 32, 2), (run, True), (run, -1), (run, "1"), (run, 2**31)):
            self.assertFalse(self.store.save_keyframe(name, frame, block(2)["sha256"], image(2)))
        self.assertFalse(self.store.keys.exists())
        self.store.keys.symlink_to(self.dir)
        self.write(1)
        stats = self.store.assemble(message(block(1, current=True, waiting=True, run=run, frameId=3)), self.fail)
        self.assertFalse(stats["keySaved"])
        self.assertEqual(stats["missing"], 0)
        self.assertFalse((self.dir / run).exists())

    def test_lookup_in_a_fresh_worker_needs_no_inference_index(self):
        """The wire lookup returns only requested, verified digests for a paused-only session."""
        run = "a" * 32
        digest = block(4)["sha256"]
        self.assertTrue(self.store.save_keyframe(run, 9, digest, image(4)))
        header = dict(root=str(self.store.root))
        lookup = dict(locate=[], paused=[8, 9], run=run)
        source = io.BytesIO(relay.encode(header) + b"\n" + relay.encode(lookup) + b"\n")
        with unittest.mock.patch.object(relay.sys, "stdin", buffer=source), unittest.mock.patch.object(relay, "send") as send:
            relay.serve()
            send.assert_called_once_with(dict(found={}, paused={"9": digest}))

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
