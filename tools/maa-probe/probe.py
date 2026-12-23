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

from maa.controller import Win32Controller
from maa.define import MaaWin32InputMethodEnum, MaaWin32ScreencapMethodEnum
from maa.library import Library
from maa.toolkit import Toolkit
from PIL import Image


MAA_VERSION = "6.0.0"
CAPTURE_METHOD = MaaWin32ScreencapMethodEnum.DXGI_DesktopDup_Window
INPUT_METHOD = MaaWin32InputMethodEnum.Seize


class MonitorInfo(ct.Structure):
    _fields_ = [
        ("size", win.DWORD),
        ("monitor", win.RECT),
        ("work_area", win.RECT),
        ("flags", win.DWORD),
        ("device", win.WCHAR * 32),
    ]


def native(dll, name, result, *arguments):
    function = getattr(dll, name)
    function.restype = result
    function.argtypes = arguments
    return function


user = ct.WinDLL("user32", use_last_error=True)
kernel = ct.WinDLL("kernel32", use_last_error=True)
set_dpi_context = native(user, "SetThreadDpiAwarenessContext", win.HANDLE, win.HANDLE)
get_pid = native(user, "GetWindowThreadProcessId", win.DWORD, win.HWND, ct.POINTER(win.DWORD))
is_visible = native(user, "IsWindowVisible", win.BOOL, win.HWND)
is_minimized = native(user, "IsIconic", win.BOOL, win.HWND)
foreground = native(user, "GetForegroundWindow", win.HWND)
activate_window = native(user, "SetForegroundWindow", win.BOOL, win.HWND)
show_window = native(user, "ShowWindowAsync", win.BOOL, win.HWND, ct.c_int)
client_rect = native(user, "GetClientRect", win.BOOL, win.HWND, ct.POINTER(win.RECT))
client_to_screen = native(user, "ClientToScreen", win.BOOL, win.HWND, ct.POINTER(win.POINT))
window_dpi = native(user, "GetDpiForWindow", win.UINT, win.HWND)
monitor_from_window = native(user, "MonitorFromWindow", win.HANDLE, win.HWND, win.DWORD)
get_monitor = native(user, "GetMonitorInfoW", win.BOOL, win.HANDLE, ct.POINTER(MonitorInfo))
window_from_point = native(user, "WindowFromPoint", win.HWND, win.POINT)
root_window = native(user, "GetAncestor", win.HWND, win.HWND, win.UINT)
open_process = native(kernel, "OpenProcess", win.HANDLE, win.DWORD, win.BOOL, win.DWORD)
process_path = native(kernel, "QueryFullProcessImageNameW", win.BOOL,
                      win.HANDLE, win.DWORD, win.LPWSTR, ct.POINTER(win.DWORD))
close_handle = native(kernel, "CloseHandle", win.BOOL, win.HANDLE)


def star_rail_windows():
    windows = {}
    for window in Toolkit.find_desktop_windows():
        if not is_visible(window.hwnd):
            continue
        pid = win.DWORD()
        if not get_pid(window.hwnd, ct.byref(pid)):
            continue
        process = open_process(0x1000, False, pid.value)  # PROCESS_QUERY_LIMITED_INFORMATION
        if not process:
            continue
        try:
            path = ct.create_unicode_buffer(32768)
            length = win.DWORD(len(path))
            if process_path(process, 0, path, ct.byref(length)) and Path(path.value).name.lower() == "starrail.exe":
                windows[window.hwnd] = {
                    "hwnd": hex(window.hwnd),
                    "pid": pid.value,
                    "title": window.window_name,
                }
        finally:
            close_handle(process)
    return windows


def check_window_identity(hwnd, expected_pid):
    pid = win.DWORD()
    if not get_pid(hwnd, ct.byref(pid)) or pid.value != expected_pid:
        raise RuntimeError("所选游戏窗口已关闭或发生变化。")


def activate_game(hwnd, expected_pid):
    check_window_identity(hwnd, expected_pid)
    minimized = is_minimized(hwnd)
    if not minimized and foreground() == hwnd:
        return "already_foreground"

    if minimized and not show_window(hwnd, 9):  # SW_RESTORE
        raise RuntimeError("Windows 无法还原已最小化的游戏窗口。")
    if minimized and not wait_for_window(hwnd, expected_pid, lambda: not is_minimized(hwnd)):
        raise RuntimeError("等待游戏窗口还原超时。")
    activate_window(hwnd)
    if wait_for_window(hwnd, expected_pid, lambda: foreground() == hwnd and not is_minimized(hwnd)):
        return "activated"

    raise RuntimeError("Windows 未将游戏切到前台。请手动切回游戏，再重新抓帧。")


def wait_for_window(hwnd, expected_pid, is_ready):
    deadline = time.monotonic() + 2
    while time.monotonic() < deadline:
        check_window_identity(hwnd, expected_pid)
        if is_ready():
            return True
        time.sleep(0.05)
    return False


def client_geometry(hwnd, expected_pid):
    check_window_identity(hwnd, expected_pid)
    if is_minimized(hwnd) or not is_visible(hwnd) or foreground() != hwnd:
        raise RuntimeError("游戏窗口未完整显示在前台。请切回游戏后再抓帧。")

    rect, origin = win.RECT(), win.POINT()
    if not client_rect(hwnd, ct.byref(rect)) or not client_to_screen(hwnd, ct.byref(origin)):
        raise RuntimeError("无法读取游戏客户区。")
    width, height = rect.right, rect.bottom
    if width <= 0 or height <= 0:
        raise RuntimeError("游戏客户区为空。")

    info = MonitorInfo(size=ct.sizeof(MonitorInfo))
    dpi = window_dpi(hwnd)
    if not dpi or not get_monitor(monitor_from_window(hwnd, 2), ct.byref(info)):
        raise RuntimeError("无法读取游戏窗口的显示器或 DPI。")
    bounds = info.monitor
    if not (bounds.left <= origin.x and bounds.top <= origin.y
            and origin.x + width <= bounds.right and origin.y + height <= bounds.bottom):
        raise RuntimeError("请把游戏客户区完整移入一块显示器。")

    for x, y in ((1, 1), (9, 1), (5, 5), (1, 9), (9, 9)):
        point = win.POINT(origin.x + width * x // 10, origin.y + height * y // 10)
        hit = window_from_point(point)
        if not hit or root_window(hit, 2) != hwnd:  # GA_ROOT
            raise RuntimeError("客户区采样点被其他窗口遮挡。")

    return {"origin": [origin.x, origin.y], "size": [width, height], "display": info.device, "dpi": dpi}


def capture(hwnd, report, directory, capture_method=CAPTURE_METHOD):
    before = client_geometry(hwnd, report["window"]["pid"])
    report["client"] = before
    controller = Win32Controller(hwnd, capture_method, INPUT_METHOD, INPUT_METHOD)
    if not controller.set_screenshot_use_raw_size(True):
        raise RuntimeError("无法启用 MaaFramework 原始尺寸截图。")

    if not controller.post_connection().wait().succeeded:
        raise RuntimeError("MaaFramework 无法绑定窗口，请核对窗口状态和截图后端。")
    if before != client_geometry(hwnd, report["window"]["pid"]):
        raise RuntimeError("绑定期间窗口位置或尺寸发生变化，已停止抓帧。")
    shot = controller.post_screencap().wait()
    if not shot.succeeded:
        raise RuntimeError("MaaFramework 抓帧失败。")
    frame = shot.get()
    if not frame.size:
        raise RuntimeError("MaaFramework 返回空帧。")

    report["frameSize"] = [frame.shape[1], frame.shape[0]]
    if before != client_geometry(hwnd, report["window"]["pid"]):
        raise RuntimeError("抓帧期间窗口位置或尺寸发生变化，当前帧已作废。")
    if report["frameSize"] != before["size"]:
        raise RuntimeError("截图尺寸与游戏客户区不一致。")
    image = directory / "screen.png"
    Image.fromarray(frame[:, :, ::-1]).save(image)
    report["image"] = str(image)
    if int(frame.max()) < 8:
        raise RuntimeError("检测到近黑帧，请核对游戏画面和截图后端。")


def main():
    parser = argparse.ArgumentParser(description="A1 · MaaFramework 客户区截图诊断")
    selection = parser.add_mutually_exclusive_group(required=True)
    selection.add_argument("--list", action="store_true", help="列出 StarRail 窗口")
    selection.add_argument("--capture", action="store_true", help="激活唯一的 StarRail 窗口并抓帧")
    selection.add_argument("--hwnd", type=lambda value: int(value, 0), help="指定游戏窗口句柄")
    parser.add_argument("--frame-pool", action="store_true", help="使用 FramePool 抓帧，输入方式维持原配置")
    args = parser.parse_args()

    capture_method = MaaWin32ScreencapMethodEnum.FramePool if args.frame_pool else CAPTURE_METHOD
    report = {"stage": "A1", "timestamp": datetime.now().astimezone().isoformat(timespec="seconds"),
              "python": platform.python_version(), "screencap": capture_method.name,
              "inputBackend": INPUT_METHOD.name, "inputCount": 0}
    directory = None
    try:
        version = Library.version()
        report["maaFramework"] = version
        if version.removeprefix("v") != MAA_VERSION:
            raise RuntimeError(f"需要 MaaFramework {MAA_VERSION}，实际加载 {version}。")
        if not set_dpi_context(-4):  # DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            raise RuntimeError("无法启用每显示器 DPI 感知。")
        windows = star_rail_windows()
        if args.list:
            report["windows"] = list(windows.values())
        else:
            hwnd = args.hwnd
            if args.capture:
                if len(windows) > 1:
                    raise RuntimeError("找到多个 StarRail 窗口，请运行 --list 并用 --hwnd 指定窗口。")
                if not windows:
                    raise RuntimeError("未找到 StarRail 游戏窗口，请先打开游戏。")
                hwnd = next(iter(windows))
            window = windows.get(hwnd)
            if window is None:
                raise RuntimeError("指定句柄不属于当前可见的 StarRail 窗口，请先运行 --list。")
            report["window"] = window
            directory = Path(os.environ["LOCALAPPDATA"]) / "BetterCurrencyWars" / "maa-probe" / uuid4().hex
            directory.mkdir(parents=True)
            report["diagnosticDirectory"] = str(directory)
            report["activation"] = "pending"
            report["activation"] = activate_game(hwnd, window["pid"])
            capture(hwnd, report, directory, capture_method)
        report["status"] = "ok"
    except (OSError, RuntimeError, ValueError) as error:
        if report.get("activation") == "pending":
            report["activation"] = "failed"
        report.update(status="failed", error=str(error))

    output = json.dumps(report, ensure_ascii=False, indent=2)
    if directory is not None and directory.is_dir():
        (directory / "capture.json").write_text(output + "\n", encoding="utf-8")
    print(output)
    return int(report["status"] == "failed")


if __name__ == "__main__":
    raise SystemExit(main())
