import os
import sys
import time
import unittest
from unittest.mock import Mock, patch

from PIL import Image

from ocr_worker import OcrWorker


# A real child and OS pipes exercise backpressure, EOF and cancellation without
# launching WPF, touching the desktop, or requiring the Windows OCR language pack.
SERVER = r"""
import json, struct, sys, time

scenario = sys.argv[1]
def send(message):
    print(json.dumps(message), flush=True)

if scenario == "startup_error":
    send({"error": "missing OCR"})
    sys.exit(1)
if scenario == "startup_blocked":
    time.sleep(10)
    sys.exit(1)
if scenario == "wrong_protocol":
    send({"ready": True, "protocol": 2})
    sys.exit(1)
send({"ready": True, "protocol": 1})
if scenario == "blocked_input":
    time.sleep(10)
    sys.exit(1)
pipe = sys.stdin.buffer
while header := pipe.read(9):
    mode, request_id, length = struct.unpack("<BII", header)
    data = pipe.read(length)
    assert len(data) == length and data.startswith(b"\x89PNG\r\n\x1a\n")
    width, height = struct.unpack(">II", data[16:24])
    if scenario == "blocked_output":
        time.sleep(10)
        sys.exit(1)
    if scenario == "early_exit":
        sys.exit(1)
    if scenario == "broken_json":
        print("?", flush=True)
        continue
    if scenario == "oversize":
        print("#" * (2 * 1024 * 1024), flush=True)
        continue
    if scenario == "error":
        send({"error": "read failed"})
        continue
    if scenario == "stale":
        request_id -= 1
    if scenario == "bad_result":
        result = {"lines": [{"text": "bad", "y": 1.7}]}
    elif mode == 1:
        result = {"lines": [{"text": f"{width}x{height}", "y": 0.5}]}
    else:
        assert mode == 2
        result = {"raw": ["青梅牛马"], "matched": ["青梅牛马"]}
    send({"id": request_id, "result": result})
"""


def make_worker(scenario):
    worker = OcrWorker("app.exe", "catalog.json", Mock(), timeout=5)
    worker.command = [sys.executable, "-X", "utf8", "-c", SERVER, scenario]
    return worker


class OcrWorkerTests(unittest.TestCase):
    def test_reuse_process_ordered_image_requests_and_clean_exit(self):
        with make_worker("ok") as worker:
            process = worker._process
            with Image.new("RGB", (500, 120)) as page, Image.new("L", (200, 40)) as strip:
                self.assertEqual(worker.read(page, "page")["lines"], [{"text": "500x120", "y": 0.5}])
                self.assertEqual(worker.read(strip, "investments")["matched"], ["青梅牛马"])
                self.assertEqual(worker.read(strip, "page")["lines"][0]["text"], "200x40")
            self.assertIs(worker._process, process)
            self.assertEqual(worker.calls, 3)
            self.assertGreater(worker.seconds, 0)
        self.assertEqual(process.returncode, 0)
        self.assertTrue(process.stdin.closed and process.stdout.closed)

    def test_stop_before_start_does_not_spawn(self):
        worker = make_worker("ok")
        worker.check_stop.side_effect = InterruptedError("stop")
        with patch("ocr_worker.subprocess.Popen") as launch, self.assertRaises(InterruptedError):
            with worker:
                self.fail("entered stopped worker")
        launch.assert_not_called()

    def test_startup_rejects_invalid_server_and_propagates_engine_errors(self):
        for scenario, reason in (("startup_error", "missing OCR"), ("wrong_protocol", "协议")):
            with self.subTest(scenario=scenario):
                worker = make_worker(scenario)
                with self.assertRaisesRegex(RuntimeError, reason):
                    with worker:
                        self.fail("entered unready server")
                self.assertIsNone(worker._process)

    def test_unresponsive_startup_times_out_and_is_reaped(self):
        worker = make_worker("startup_blocked")
        worker.timeout = 0.2
        start = time.monotonic()
        with self.assertRaisesRegex(RuntimeError, "超时"):
            with worker:
                self.fail("entered unready server")
        self.assertLess(time.monotonic() - start, 3)
        self.assertIsNone(worker._process)

    def test_invalid_local_requests_do_not_consume_an_id(self):
        for timeout in (0, -1, float("nan"), float("inf")):
            with self.assertRaises(ValueError):
                OcrWorker("app.exe", "catalog.json", Mock(), timeout=timeout)
        with make_worker("ok") as worker, Image.new("L", (5, 5)) as frame:
            with self.assertRaises(ValueError):
                worker.read(None)
            with self.assertRaises(ValueError):
                worker.read(frame, "ambiguous")
            self.assertEqual(worker.calls, 0)
            self.assertEqual(worker.read(frame)["lines"][0]["text"], "5x5")

    def test_invalid_response_aborts_session_without_reusing_late_data(self):
        for scenario, reason in [
            ("stale", "序号"), ("error", "read failed"), ("bad_result", "结果格式"),
            ("broken_json", "响应格式"), ("oversize", "过长"), ("early_exit", "提前退出"),
        ]:
            with self.subTest(scenario=scenario), make_worker(scenario) as worker, Image.new("L", (4, 4)) as frame:
                process = worker._process
                with self.assertRaisesRegex(RuntimeError, reason):
                    worker.read(frame)
                self.assertIsNotNone(process.poll())
                with self.assertRaisesRegex(RuntimeError, "未启动"):
                    worker.read(frame)

    def test_timeout_interrupts_a_blocked_write(self):
        # A poorly compressible frame exceeds the pipe buffer even after PNG encoding.
        with make_worker("blocked_input") as worker, Image.frombytes("L", (768, 768), os.urandom(768 * 768)) as frame:
            process = worker._process
            worker.timeout = 0.3
            start = time.monotonic()
            with self.assertRaisesRegex(RuntimeError, "超时"):
                worker.read(frame)
            self.assertLess(time.monotonic() - start, 3)
            self.assertIsNotNone(process.poll())

    def test_stop_interrupts_a_blocked_read_without_swallowing_the_stop_reason(self):
        with make_worker("blocked_output") as worker, Image.new("RGB", (64, 64)) as frame:
            process = worker._process
            worker.check_stop.side_effect = [None, None, None, InterruptedError("stop")]
            start = time.monotonic()
            with self.assertRaisesRegex(InterruptedError, "stop"):
                worker.read(frame)
            self.assertLess(time.monotonic() - start, 3)
            self.assertIsNotNone(process.poll())


if __name__ == "__main__":
    unittest.main()
