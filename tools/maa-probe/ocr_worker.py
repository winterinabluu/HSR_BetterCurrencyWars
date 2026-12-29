"""One Windows OCR process per run. The caller submits one image at a time."""

from concurrent.futures import ThreadPoolExecutor, wait
from contextlib import suppress
from io import BytesIO
import json
import math
import struct
import subprocess
import time


_MODES = {"page": 1, "investments": 2}
_MAX_PNG = 16 * 1024 * 1024
_MAX_REPLY = 1024 * 1024


def _valid_result(mode, result):
    if not isinstance(result, dict):
        return False
    if mode == "page":
        lines = result.get("lines")
        return isinstance(lines, list) and all(
            isinstance(line, dict) and isinstance(line.get("text"), str)
            and type(line.get("y")) in (int, float) and 0 <= line["y"] <= 1
            for line in lines
        )
    return all(isinstance(result.get(key), list)
               and all(isinstance(item, str) for item in result[key])
               for key in ("raw", "matched"))


class OcrWorker:
    def __init__(self, exe, catalog, check_stop, *, timeout=25.0):
        if not math.isfinite(timeout) or timeout <= 0:
            raise ValueError("OCR 等待时限必须是有限的正数。")
        self.command = [str(exe), "--maa-ocr-server", str(catalog)]
        self.check_stop = check_stop
        self.timeout = timeout
        self.calls = 0
        self.seconds = 0.0
        self._process = None
        self._io = None

    def __enter__(self):
        self.check_stop()
        if self._process is not None:
            raise RuntimeError("OCR 进程已启动。")
        self._process = subprocess.Popen(
            self.command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        try:
            self._io = ThreadPoolExecutor(max_workers=1, thread_name_prefix="ocr-pipe")
            greeting = self._exchange()
            if greeting.get("ready") is not True or greeting.get("protocol") != 1:
                raise RuntimeError("OCR 进程协议不兼容。")
            return self
        except BaseException:
            self._close(abort=True)
            raise

    def __exit__(self, error_type, error, traceback):
        self._close(abort=error_type is not None)

    def _close(self, *, abort):
        process = self._process
        if process is None:
            return
        # A pipe may still be locked in write()/readline(). Terminate the peer
        # before touching those buffers or joining the thread on cancellation.
        if not abort:
            with suppress(OSError):
                process.stdin.close()
            with suppress(subprocess.TimeoutExpired):
                process.wait(timeout=1)
        if process.poll() is None:
            process.kill()
            process.wait()
        if self._io is not None:
            self._io.shutdown()
        with suppress(OSError):
            process.stdin.close()
        process.stdout.close()
        self._process = None

    def _send_and_receive(self, image, mode, request_id):
        if image is not None:
            with BytesIO() as data:
                image.save(data, format="PNG", compress_level=1)
                if not 0 < data.tell() <= _MAX_PNG:
                    raise RuntimeError("OCR 图像大小无效。")
                pipe = self._process.stdin
                pipe.write(struct.pack("<BII", _MODES[mode], request_id, data.tell()))
                pipe.write(data.getbuffer())
                pipe.flush()
        return self._process.stdout.readline(_MAX_REPLY + 1)

    def _exchange(self, image=None, mode=None):
        # Keep both halves of the exchange off the stop-checking thread. A
        # stalled receiver can block a large PNG before we even start reading.
        deadline = time.monotonic() + self.timeout
        future = self._io.submit(self._send_and_receive, image, mode, self.calls)
        while True:
            self.check_stop()
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise RuntimeError("等待 OCR 进程响应超时。")
            if future.done():
                break
            wait([future], timeout=min(remaining, 0.05))
        try:
            line = future.result()
        except OSError as error:
            raise RuntimeError("OCR 进程通信失败。") from error
        if not line:
            raise RuntimeError("OCR 进程提前退出。")
        if len(line) > _MAX_REPLY or not line.endswith(b"\n"):
            raise RuntimeError("OCR 进程响应过长或不完整。")
        try:
            reply = json.loads(line)
        except ValueError as error:
            raise RuntimeError("OCR 进程响应格式无效。") from error
        if not isinstance(reply, dict):
            raise RuntimeError("OCR 进程响应格式无效。")
        if "error" in reply:
            raise RuntimeError(f"OCR 识别失败：{reply['error']}")
        return reply

    def read(self, image, mode="page"):
        if self._process is None:
            raise RuntimeError("OCR 进程未启动。")
        if image is None:
            raise ValueError("OCR 图像为空。")
        if mode not in _MODES:
            raise ValueError("OCR 模式无效。")
        self.check_stop()
        self.calls += 1
        started = time.monotonic()
        try:
            reply = self._exchange(image, mode)
            if type(reply.get("id")) is not int or reply["id"] != self.calls:
                raise RuntimeError("OCR 进程响应序号不匹配。")
            if not _valid_result(mode, reply.get("result")):
                raise RuntimeError("OCR 识别结果格式无效。")
            return reply["result"]
        except BaseException:
            # Never consume a late reply as the result of a subsequent frame.
            self._close(abort=True)
            raise
        finally:
            self.seconds += time.monotonic() - started
