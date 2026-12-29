"""Probe background Win32 mouse click methods against an unfocused StarRail window."""

import argparse
import ctypes as ct
from ctypes import wintypes as win
from datetime import datetime
import json
import os
from pathlib import Path
import platform
import time
from uuid import uuid4

import numpy as np
from PIL import Image

from maa.controller import Win32Controller
from maa.define import MaaWin32InputMethodEnum, MaaWin32ScreencapMethodEnum
from maa.library import Library

import probe


DEFAULT_POINT = (1323, 809)  # Home screen: Start Currency Wars
ALLOWED_METHODS = (
    "SendMessage",
    "PostMessage",
    "SendMessageWithCursorPos",
    "PostMessageWithCursorPos",
    "SendMessageWithWindowPos",
    "PostMessageWithWindowPos",
)
get_cursor_pos = probe.native(probe.user, "GetCursorPos", win.BOOL, ct.POINTER(win.POINT))


def cursor_pos():
    point = win.POINT()
    if not get_cursor_pos(ct.byref(point)):
        return None
    return [point.x, point.y]


def grab_frame(controller, hwnd, pid, before_geometry):
    shot = controller.post_screencap().wait()
    if not shot.succeeded:
        raise RuntimeError("FramePool 抓帧失败。")
    frame = shot.get()
    if not frame.size:
        raise RuntimeError("FramePool 返回空帧。")
    if before_geometry != probe.client_geometry(hwnd, pid, require_foreground=False):
        raise RuntimeError("抓帧期间游戏窗口几何发生变化。")
    width, height = before_geometry["size"]
    if frame.shape[:2] != (height, width) or int(frame.max()) < 8:
        raise RuntimeError("截图尺寸不一致或检测到近黑帧。")
    return frame


def frame_diff_mean(first, second, box=None):
    if box is not None:
        left, top, right, bottom = box
        first = first[top:bottom, left:right]
        second = second[top:bottom, left:right]
    return round(float(np.abs(first.astype(np.int16) - second.astype(np.int16)).mean()), 2)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--method", choices=ALLOWED_METHODS, required=True, help="MaaFramework 鼠标输入后端")
    parser.add_argument("--point", default=f"{DEFAULT_POINT[0]},{DEFAULT_POINT[1]}",
                        help="基准 1600×900 坐标，格式 x,y")
    parser.add_argument("--wait-ms", type=int, default=1200, help="点击后等待再抓帧的毫秒数")
    parser.add_argument("--hwnd", type=lambda value: int(value, 0), help="指定游戏窗口句柄")
    parser.add_argument("--capture-baseline", action="store_true",
                        help="额外抓取一帧未点击基线，用于区分页面动态动画与点击换页")
    args = parser.parse_args()

    try:
        ref_x, ref_y = (int(part.strip()) for part in args.point.split(",", 1))
    except ValueError as error:
        parser.error(f"--point 必须是 x,y 整数: {error}")

    if not (0 <= ref_x < probe.REFERENCE_SIZE[0] and 0 <= ref_y < probe.REFERENCE_SIZE[1]):
        parser.error("--point 超出 1600×900 基准画面。")
    input_method = getattr(MaaWin32InputMethodEnum, args.method)
    directory = Path(os.environ["LOCALAPPDATA"]) / "BetterCurrencyWars" / "maa-probe" / uuid4().hex
    directory.mkdir(parents=True)
    report = {
        "stage": "BG_INPUT",
        "timestamp": datetime.now().astimezone().isoformat(timespec="seconds"),
        "python": platform.python_version(),
        "screencap": MaaWin32ScreencapMethodEnum.FramePool.name,
        "inputBackend": input_method.name,
        "referencePoint": [ref_x, ref_y],
        "diagnosticDirectory": str(directory),
        "inputCount": 0,
    }
    try:
        version = Library.version()
        report["maaFramework"] = version
        if version.removeprefix("v") != probe.MAA_VERSION:
            raise RuntimeError(f"需要 MaaFramework {probe.MAA_VERSION}，实际加载 {version}。")
        if not probe.set_dpi_context(-4):
            raise RuntimeError("无法启用每显示器 DPI 感知。")
        windows = probe.star_rail_windows()
        if args.hwnd is not None:
            hwnd = args.hwnd
        elif len(windows) == 1:
            hwnd = next(iter(windows))
        else:
            raise RuntimeError("需要有且仅有一个可见的 StarRail 窗口，或用 --hwnd 指定。")
        window = windows.get(hwnd)
        if window is None:
            raise RuntimeError("指定句柄不属于当前可见的 StarRail 窗口。")
        report["window"] = window

        geometry = probe.client_geometry(hwnd, window["pid"], require_foreground=False)
        report["client"] = geometry
        width, height = geometry["size"]
        controller = Win32Controller(
            hwnd, MaaWin32ScreencapMethodEnum.FramePool, input_method, MaaWin32InputMethodEnum.Null
        )
        if not controller.set_screenshot_use_raw_size(True) or not controller.post_connection().wait().succeeded:
            raise RuntimeError("MaaFramework 无法绑定窗口。")

        before_state = probe.window_observation(hwnd)
        before_cursor = cursor_pos()
        before_frame = grab_frame(controller, hwnd, window["pid"], geometry)
        viewport = probe.content_viewport(before_frame)
        click_x, click_y = probe.client_point((ref_x, ref_y), viewport)
        report["clickPoint"] = [click_x, click_y]
        Image.fromarray(before_frame[:, :, ::-1]).save(directory / "before.png")
        report["windowStateBefore"] = before_state
        report["cursorBefore"] = before_cursor

        if args.capture_baseline:
            time.sleep(0.6)
            baseline_frame = grab_frame(controller, hwnd, window["pid"], geometry)
            report["baselineAnimationDiffMean"] = frame_diff_mean(before_frame, baseline_frame)

        if not (0 <= click_x < width and 0 <= click_y < height):
            raise RuntimeError("换算后的点击位置超出客户区。")
        if probe.client_geometry(hwnd, window["pid"], require_foreground=False) != geometry:
            raise RuntimeError("点击前窗口发生变化。")
        started = time.perf_counter()
        report["inputCount"] = 1
        accepted = controller.post_click(click_x, click_y).wait().succeeded
        elapsed_ms = round((time.perf_counter() - started) * 1000, 1)
        immediate_cursor = cursor_pos()
        immediate_state = probe.window_observation(hwnd)

        time.sleep(max(0, args.wait_ms) / 1000)
        after_cursor = cursor_pos()
        after_state = probe.window_observation(hwnd)
        after_frame = grab_frame(controller, hwnd, window["pid"], geometry)
        Image.fromarray(after_frame[:, :, ::-1]).save(directory / "after.png")

        # Measure both full frame and button region around click_x, click_y.
        button_box = (
            max(0, click_x - 160),
            max(0, click_y - 60),
            min(width, click_x + 160),
            min(height, click_y + 60),
        )
        delta_immediate = (
            [immediate_cursor[0] - before_cursor[0], immediate_cursor[1] - before_cursor[1]]
            if before_cursor and immediate_cursor else None
        )
        delta_after = (
            [after_cursor[0] - before_cursor[0], after_cursor[1] - before_cursor[1]]
            if before_cursor and after_cursor else None
        )
        report.update({
            "accepted": accepted,
            "clickElapsedMs": elapsed_ms,
            "cursorAfterImmediate": immediate_cursor,
            "cursorAfterSettle": after_cursor,
            "cursorDeltaImmediate": delta_immediate,
            "cursorDeltaSettle": delta_after,
            "windowStateImmediate": immediate_state,
            "windowStateAfter": after_state,
            "frameDiffMeanFull": frame_diff_mean(before_frame, after_frame),
            "frameDiffMeanButton": frame_diff_mean(before_frame, after_frame, button_box),
            "beforeImage": str(directory / "before.png"),
            "afterImage": str(directory / "after.png"),
            "status": "ok" if accepted else "failed",
        })
        if not accepted:
            report["error"] = "MaaFramework 未接受本次点击。"
    except (OSError, RuntimeError, ValueError) as error:
        report.update(status="failed", error=str(error))

    output = json.dumps(report, ensure_ascii=False, indent=2)
    (directory / "result.json").write_text(output + "\n", encoding="utf-8")
    print(output)
    if report["status"] != "ok":
        raise SystemExit(1)


if __name__ == "__main__":
    main()
