"""Private stdin/stdout worker on the frame host. No listener, downloads or persistent secrets."""
import base64
import hashlib
import http.client
import json
import os
import pathlib
import re
import stat
import sys
import time
import urllib.parse


def private(path, directory=False):
    """Require user-owned regular files and directories. Do not follow symlinks."""
    try:
        info = path.lstat()
        kind = stat.S_ISDIR if directory else stat.S_ISREG
        return kind(info.st_mode) and info.st_uid == os.getuid() and not info.st_mode & 0o077
    except OSError:
        return False


def valid_jpeg(data, digest):
    """Check the exact bytes from the inference request, without recoding."""
    return (4 <= len(data) <= 8388608 and data.startswith(b"\xff\xd8") and data.endswith(b"\xff\xd9")
            and hashlib.sha256(data).hexdigest() == digest)


class Archive:
    """Incremental in-memory manifest index for the lifetime of this SSH connection."""

    def __init__(self, root):
        self.root = pathlib.Path(root)
        self.offsets = {}
        self.by_id = {}
        self.by_hash = {}
        self.waiting = {}

    def scan(self, index, session):
        """Keep an incomplete trailing line for the next scan."""
        with index.open("rb") as file:
            info = os.fstat(file.fileno())
            inode, offset = self.offsets.get(index, (None, 0))
            if inode == info.st_ino and offset <= info.st_size:
                file.seek(offset)
            offset = file.tell()
            for line in file:
                if not line.endswith(b"\n"):
                    break
                offset += len(line)
                try:
                    row = json.loads(line)
                    rid, digest = row["request_id"], row["sha256"]
                    seq, size = row["seq"], row["bytes"]
                    if not (re.fullmatch("[0-9a-f]{32}", rid) and re.fullmatch("[0-9a-f]{64}", digest)
                            and type(seq) is int and 1 <= seq <= 999999999
                            and type(size) is int and 4 <= size <= 8388608):
                        continue
                    relative = "%06d/%09d.jpg" % ((seq - 1) // 1000, seq)
                    if relative != row["file"]:
                        continue
                    record = (session / relative, size, digest)
                    self.by_id[rid] = record
                    self.by_hash[digest] = record
                except (ValueError, KeyError, TypeError):
                    continue
            self.offsets[index] = (info.st_ino, offset)

    def refresh(self, wanted, table):
        """New sessions sort first. Avoid rereading previously indexed manifests."""
        if not self.root.is_absolute() or not private(self.root, True):
            raise ValueError("archive")
        if wanted.issubset(table):
            return
        for session in sorted(self.root.iterdir(), reverse=True):
            if not re.fullmatch("[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}", session.name):
                continue
            index = session / "frames.jsonl"
            if not private(session, True) or not private(index):
                continue
            try:
                self.scan(index, session)
            except OSError:
                continue
            if wanted.issubset(table):
                break

    def read(self, record):
        """Revalidate files even when the offset and record are cached."""
        if record is None:
            return None
        path, size, digest = record
        session = path.parent.parent
        if not (private(self.root, True) and private(session, True) and private(session / "frames.jsonl")
                and private(path.parent, True) and private(path)):
            return None
        try:
            with path.open("rb") as file:
                data = file.read(size + 1)
            if len(data) == size and valid_jpeg(data, digest):
                return data
        except OSError:
            pass
        return None

    def locate(self, ids):
        """Only return digests for validated request ids, never JPEG bytes or paths."""
        self.refresh(set(ids), self.by_id)
        return {rid: self.by_id[rid][2] for rid in ids if self.read(self.by_id.get(rid)) is not None}

    def assemble(self, payload, ask):
        """Resolve typed blocks only. Tool outputs, URLs, guide images and text stay opaque."""
        blocks = [(msg["content"], i, item) for msg in payload["messages"]
                  if msg.get("role") == "user" and isinstance(msg.get("content"), list)
                  for i, item in enumerate(msg["content"])
                  if isinstance(item, dict) and item.get("type") == "lumine_frame"]
        latest = next(item for _, _, item in reversed(blocks) if item.get("current") is True)
        live = latest["sha256"]
        wanted = {item["sha256"] for _, _, item in blocks}
        if not all(re.fullmatch("[0-9a-f]{64}", key) for key in wanted):
            raise ValueError("bad frame reference")
        # The inference service archives asynchronously after sending its response.
        deadline = time.monotonic() + (0.35 if latest.get("waiting") else 4.0)
        self.refresh(wanted.difference(self.waiting), self.by_hash)
        while live not in self.by_hash and live not in self.waiting and time.monotonic() < deadline:
            time.sleep(0.05)
            self.refresh({live}, self.by_hash)
        if live not in self.by_hash and live not in self.waiting and latest.get("waiting") is True:
            data = ask(live)
            if not valid_jpeg(data, live):
                raise ValueError("bad waiting frame")
            # Keep only a small volatile cache of frames taken while inference was suspended.
            while self.waiting and sum(map(len, self.waiting.values())) + len(data) > 16 * 1024 * 1024:
                del self.waiting[next(iter(self.waiting))]
            self.waiting[live] = data

        images = {}
        for key in wanted:
            data = self.read(self.by_hash.get(key)) or self.waiting.get(key)
            if data is not None:
                images[key] = {"type": "image_url", "image_url": {
                    "url": "data:image/jpeg;base64," + base64.b64encode(data).decode("ascii")}}
        if live not in images:
            raise FileNotFoundError("live frame")
        missing = 0
        for content, i, item in blocks:
            image = images.get(item["sha256"])
            if image is None:
                missing += 1
                image = {"type": "text", "text": "[This historical frame is unavailable.]"}
            content[i] = image
        return {"frames": len(blocks), "distinct": len(images), "missing": missing}


def encode(obj):
    """Use compact UTF-8 without changing field order."""
    return json.dumps(obj, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8")


def post(endpoint, key, body):
    """Only call the configured Chat Completions gateway. Never follow redirects or proxy settings."""
    target = urllib.parse.urlsplit(endpoint)
    if (target.scheme not in ("http", "https") or not target.hostname or target.username is not None
            or target.query or target.fragment or "\\" in endpoint):
        raise ValueError("endpoint")
    connector = http.client.HTTPSConnection if target.scheme == "https" else http.client.HTTPConnection
    connection = connector(target.hostname, target.port, timeout=100)
    headers = {"Content-Type": "application/json; charset=utf-8"}
    if key:
        if "\r" in key or "\n" in key:
            raise ValueError("invalid authorization")
        headers["Authorization"] = "Bearer " + key
    try:
        connection.request("POST", target.path.rstrip("/") + "/chat/completions", body, headers)
        response = connection.getresponse()
        return {"status": response.status, "body": response.read().decode("utf-8-sig")
                if 200 <= response.status < 300 else ""}
    finally:
        connection.close()


def send(value):
    """A single line per response. Diagnostics never contain the request or credentials."""
    sys.stdout.buffer.write(encode(value) + b"\n")
    sys.stdout.buffer.flush()


def ask_for_wait(digest):
    """Only an unarchived live observation during a hold may be requested."""
    send({"need": digest})
    return base64.b64decode(json.loads(sys.stdin.buffer.readline())["jpeg"], validate=True)


def serve():
    """Serve one trusted process until stdin closes. No replay after an ambiguous gateway error."""
    header = json.loads(sys.stdin.buffer.readline())
    archive = Archive(header["root"])
    for line in sys.stdin.buffer:
        try:
            req = json.loads(line)
            if "locate" in req:
                send({"found": archive.locate(req["locate"])})
                continue
            payload = req["payload"]
            if payload["model"] != header["model"] or payload["stream"] is not False:
                raise ValueError("wrong destination")
            stats = archive.assemble(payload, ask_for_wait)
            body = encode(payload)
            send({"assembled": len(body), **stats})
            send(post(header["baseUrl"], req.get("apiKey"), body))
        except FileNotFoundError:
            send({"error": "missing_frame"})
        except Exception:
            send({"error": "relay_unavailable"})
        finally:
            line = req = payload = body = None


if __name__ == "__main__":
    serve()
