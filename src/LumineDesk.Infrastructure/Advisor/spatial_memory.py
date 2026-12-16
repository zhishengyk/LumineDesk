"""Optional image retrieval for frame_relay. No HTTP, input control or model credentials."""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import time


def active_devices():
    """Use only the GPU assignment of a single unambiguous, same-user action service."""
    choices = set()
    for process in Path("/proc").glob("[0-9]*"):
        try:
            if process.stat().st_uid != os.getuid():
                continue
            args = (process / "cmdline").read_bytes().split(b"\0")
            if args[1:3] != [b"-m", b"sash.server"]:
                continue
            for item in (process / "environ").read_bytes().split(b"\0"):
                if item.startswith(b"CUDA_VISIBLE_DEVICES="):
                    devices = item.partition(b"=")[2].decode("ascii")
                    if re.fullmatch(r"[\w.-]+(?:,[\w.-]+)*", devices) and devices != "-1":
                        choices.add(devices)
        except (OSError, UnicodeError):
            continue
    if len(choices) != 1:
        raise RuntimeError("ambiguous GPU assignment")
    return choices.pop()


def has_detail(rgb):
    """Skip near-uniform transitions even when a small overlay or caption remains."""
    import cv2
    gray = cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY)
    counts = np.bincount(gray.ravel(), minlength=256).cumsum()
    low, high = np.searchsorted(counts, [gray.size * .05, gray.size * .95])
    return high - low >= 8


def encoder(root):
    """Keep extraction off the action loop. Cold start is asynchronous to the relay."""
    import cv2
    import torch
    from megaloc_model import MegaLoc
    from safetensors.torch import load_file

    cv2.setNumThreads(1)
    torch.set_num_threads(1)
    if torch.cuda.mem_get_info(0)[0] < 2 * 1024**3:
        raise RuntimeError("low GPU memory")
    with torch.device("meta"):
        model = MegaLoc()
    model.load_state_dict(load_file(str(root / "model.safetensors")), assign=True)
    model.eval().to(device="cuda:0", dtype=torch.float16)
    mean = torch.tensor([.485, .456, .406], device="cuda").view(1, 3, 1, 1)
    std = torch.tensor([.229, .224, .225], device="cuda").view(1, 3, 1, 1)

    @torch.inference_mode()
    def embed(jpeg):
        bgr = cv2.imdecode(np.frombuffer(jpeg, np.uint8), cv2.IMREAD_COLOR)
        rgb = cv2.resize(bgr, (322, 322), interpolation=cv2.INTER_AREA)[:, :, ::-1].copy()
        if not has_detail(rgb):
            return None
        img = torch.from_numpy(rgb).permute(2, 0, 1)[None].to("cuda").float().div_(255.)
        with torch.autocast("cuda", dtype=torch.float16):
            descriptor = model((img - mean) / std).float()
        return torch.nn.functional.normalize(descriptor, dim=1)[0].cpu().numpy()

    ramp = np.tile(np.arange(256, dtype=np.uint8), (256, 1))
    embed(cv2.imencode(".jpg", ramp)[1].tobytes())
    return embed


def run_id(value):
    return isinstance(value, str) and re.fullmatch("[a-f0-9]{32}", value) and value != "0" * 32


class Gallery:
    """Per-run FP16 descriptors on disk. Never store image bytes or advice here."""

    def __init__(self, root):
        self.root = root / "megaloc-322-v1"
        self.root.mkdir(mode=0o700, exist_ok=True)
        if self.root.is_symlink() or self.root.stat().st_uid != os.getuid() or self.root.stat().st_mode & 0o077:
            raise ValueError("index permissions")
        self.dtype = np.dtype([("frame", "<i4"), ("sha", "S64"), ("vector", "<f2", 8448)])
        self.runs = {}
        self.last = None
        self.scope = None

    def file(self, run):
        if not run_id(run):
            raise ValueError("bad run")
        path = self.root / (run + ".bin")
        if path.is_symlink() or (path.exists() and (not path.is_file() or path.stat().st_uid != os.getuid()
                                                   or path.stat().st_mode & 0o077)):
            raise ValueError("bad index")
        return path

    def load(self, run):
        path = self.file(run)
        rows = np.fromfile(path, self.dtype) if path.exists() else np.empty(0, self.dtype)
        if len(rows) and np.any(np.diff(rows["frame"]) < 0):
            rows = rows[np.argsort(rows["frame"], kind="stable")]
        # Chunk allocation avoids copying the entire gallery for each new observation.
        matrix = np.empty((len(rows) + 128, 8448), np.float32)
        matrix[:len(rows)] = rows["vector"]
        self.runs[run] = (rows["frame"].tolist(), rows["sha"].tolist(), matrix)

    def append(self, run, frame, digest, vector):
        ids, hashes, matrix = self.runs[run]
        if ids and (frame <= ids[-1] or digest == hashes[-1]):
            return
        record = np.array([(frame, digest, vector)], dtype=self.dtype)
        # Some archive mounts ignore the process umask. Create explicitly as owner-only.
        fd = os.open(self.file(run), os.O_APPEND | os.O_CREAT | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
        with os.fdopen(fd, "ab") as stream:
            if os.fstat(fd).st_mode & 0o077:
                os.fchmod(fd, 0o600)
            if stream.tell() % self.dtype.itemsize:
                raise ValueError("truncated index")
            stream.write(record.tobytes())
        if len(ids) == len(matrix):
            matrix.resize((len(matrix) + 128, 8448), refcheck=False)
        matrix[len(ids)] = vector
        ids.append(frame)
        hashes.append(digest)

    def query(self, request, vector):
        """Keep visual scores separate from the optional short-range order prior."""
        run, frame = request["run"], request["frameId"]
        digest = request["sha"].encode("ascii")
        if not run_id(run) or type(frame) is not int or not 0 < frame <= 2147483647:
            raise ValueError("bad coordinates")
        if not re.fullmatch(b"[0-9a-f]{64}", digest) or not np.isfinite(vector).all():
            raise ValueError("bad descriptor")
        scope = frozenset(r for r in request["runs"] if run_id(r)) | {run}
        if (run, scope) != self.scope:
            self.last = None
            self.scope = None
            self.runs = {r: data for r, data in self.runs.items() if r in scope}
            for other in sorted(scope - self.runs.keys()):
                self.load(other)
            self.scope = run, scope
        best = None
        count = 0
        for other, (ids, hashes, matrix) in self.runs.items():
            size = len(ids)
            if other == run:
                import bisect
                size = bisect.bisect_right(ids, frame - 100)
            if not size:
                continue
            count += size
            raw = matrix[:size] @ vector
            scores = np.where(np.isfinite(raw), raw, -np.inf)
            if self.last and self.last[1] == other and 0 < frame - self.last[0] <= 300:
                prev = self.last[2]
                for j in range(max(0, prev - 5), min(size, prev + 6)):
                    scores[j] += .12 * (1 - abs(j - prev) / 6.)
            j = int(scores.argmax())
            # Gate the combined score: a nearby prior match may support a changed viewpoint.
            if scores[j] < .50:
                continue
            if best is None or scores[j] > best[0]:
                best = (float(scores[j]), other, j, float(raw[j]))
        result = {"indexed": count, "status": "no_match"}
        if best is not None:
            combined, other, j, raw = best
            ids, hashes, _ = self.runs[other]
            self.last = frame, other, j
            result.update(status="match", run=other, frameId=ids[j], score=round(raw, 4),
                          orderBonus=round(combined - raw, 4),
                          sha=hashes[j].decode("ascii"), previous=ids[j - 1] if j else None,
                          following=ids[j + 1] if j + 1 < len(ids) and (other != run or ids[j + 1] < frame) else None)
        else:
            self.last = None
        self.append(run, frame, digest, vector)
        return result


def serve():
    global np
    os.umask(0o077)
    root = Path(sys.argv[1])
    os.environ.update(CUDA_VISIBLE_DEVICES=active_devices(), OMP_NUM_THREADS="1", OPENBLAS_NUM_THREADS="1",
                      MKL_NUM_THREADS="1", TORCH_HOME=str(root / "torch"))
    sys.path.insert(0, str(root / "deps"))
    import numpy as np
    gallery = Gallery(root)
    embed = encoder(root)
    print('{"ready":true}', flush=True)
    for line in sys.stdin.buffer:
        try:
            request = json.loads(line)
            jpeg = base64.b64decode(request.pop("jpeg"), validate=True)
            if hashlib.sha256(jpeg).hexdigest() != request["sha"]:
                raise ValueError("unverified")
            start = time.monotonic()
            vector = embed(jpeg)
            mid = time.monotonic()
            if vector is None:
                gallery.last = None
                response = {"status": "low_detail"}
            else:
                response = gallery.query(request, vector)
            response.update(embedMs=round((mid - start) * 1000, 1),
                            lookupMs=round((time.monotonic() - mid) * 1000, 1))
        except Exception as exc:
            response = {"status": "unavailable", "reason": type(exc).__name__}
        print(json.dumps(response), flush=True)


if __name__ == "__main__":
    serve()
