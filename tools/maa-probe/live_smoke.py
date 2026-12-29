"""Foreground MaaFramework controller smoke test against local reference frames."""

import argparse
from contextlib import nullcontext
import ctypes as ct
from ctypes import wintypes as win
from datetime import datetime
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from threading import Event, Thread
import time
import unicodedata
from uuid import uuid4

import numpy as np
from PIL import Image, ImageOps

import probe
from ocr_worker import OcrWorker
from page_reader import PageReader, centered_panel_crop, centered_panel_y, page_label_regions


SIZE = probe.REFERENCE_SIZE
# Each pair covers two independent, static parts of a known page.
ANCHORS = {
    "home": ((45, 100, 211, 137), (1215, 793, 1431, 829)),
    "mode": ((77, 173, 181, 204), (1301, 789, 1427, 815)),
    "difficulty": ((88, 57, 165, 77), (1365, 795, 1453, 818)),
    "modifiers": ((401, 150, 567, 182), (1127, 808, 1200, 834)),
    "route": ((345, 273, 396, 297), (726, 791, 872, 815)),
    "investment": ((746, 69, 851, 99), (1393, 70, 1440, 99)),
    "board_overlay": ((614, 388, 707, 418), (728, 574, 875, 602)),
    "board": ((29, 36, 65, 72), (355, 27, 427, 49), (1333, 808, 1376, 832)),
    "abandon": ((621, 271, 680, 301), (590, 606, 695, 633)),
    "failed": ((688, 168, 909, 222), (768, 734, 835, 760)),
    "details": ((374, 151, 492, 181), (765, 737, 835, 762)),
    "return": ((636, 159, 696, 181), (735, 737, 866, 762)),
}

STEPS = (
    ("home", (1323, 809), ("mode",), 8),
    ("mode", (1365, 801), ("difficulty",), 10),
    ("difficulty", (1410, 806), ("modifiers",), 65),
    ("modifiers", (1163, 820), ("route",), 15),
    ("route", (800, 802), ("investment",), 20),
)
EXIT_STEPS = (
    ("board_overlay", (800, 588), ("board",), 10),
    ("board", (46, 54), ("abandon",), 8),
    ("abandon", (626, 620), ("failed",), 35),
    ("failed", (800, 748), ("details",), 12),
    ("details", (800, 750), ("return",), 12),
    ("return", (800, 750), ("home",), 20),
)
CARD_POINTS = ((365, 327), (800, 327), (1234, 327))
TITLES = tuple((x - 76, 316, x + 76, 338) for x, _ in CARD_POINTS)
MODIFIER_SLOTS = 4
MODIFIER_ICON_PREFIXES = ("之", "會")
BADGE_CENTERS = (532, 966, 1400)
BACKGROUND_CAPTURE_METHOD = probe.MaaWin32ScreencapMethodEnum.FramePool
BACKGROUND_INPUT_METHOD = probe.MaaWin32InputMethodEnum.SendMessageWithCursorPos
KEY_STATE = probe.native(probe.user, "GetAsyncKeyState", ct.c_short, ct.c_int)
GET_CURSOR_POS = probe.native(probe.user, "GetCursorPos", win.BOOL, ct.POINTER(win.POINT))


def cursor_position():
    point = win.POINT()
    return (point.x, point.y) if GET_CURSOR_POS(ct.byref(point)) else None


def wait_mouse_idle(idle_seconds, timeout_seconds, *, check_stop, cursor_fn=cursor_position,
                    key_fn=KEY_STATE, clock=time.monotonic, sleep=time.sleep, on_wait=None):
    def position():
        pos = cursor_fn()
        if pos is None:
            raise RuntimeError("无法读取光标位置，已取消本次点击。")
        return pos

    if idle_seconds <= 0:
        if key_fn(1) < 0 or key_fn(2) < 0:
            raise RuntimeError("鼠标按键正在按下，已取消本次点击。")
        return position()
    deadline = clock() + max(idle_seconds, timeout_seconds)
    last_pos = position()
    idle_since = clock()
    reported = False
    while True:
        check_stop()
        now = clock()
        pos = position()
        pressed = key_fn(1) < 0 or key_fn(2) < 0
        if pressed or pos != last_pos:
            last_pos = pos
            idle_since = now
            if not reported and on_wait is not None:
                reported = True
                on_wait(idle_seconds)
        elif now - idle_since >= idle_seconds:
            return pos
        if now >= deadline:
            raise RuntimeError("等待鼠标闲置超时，已停在当前页面。")
        sleep(0.05)


class StopRequested(RuntimeError):
    pass


class PageTimeout(RuntimeError):
    pass


def read_ocr(ocr, catalog, image, *mode):
    command = [str(ocr), "--maa-ocr"] if ocr.suffix.lower() == ".exe" else ["dotnet", str(ocr)]
    read = subprocess.run([*command, str(image), str(catalog), *mode],
                          capture_output=True, encoding="utf-8", timeout=25)
    if read.returncode:
        raise RuntimeError(read.stderr.strip() or "OCR 进程未能完成识别。")
    return json.loads(read.stdout)


def patch(image, box):
    return np.asarray(image.crop(box).convert("L"), dtype=np.int16)


def difference(image, box, sample):
    return float(np.abs(patch(image, box) - patch(sample, box)).mean())


def term_key(text):
    return "".join(char.upper() for char in unicodedata.normalize("NFKC", text)
                   if char.isalpha() or char.isdecimal())


def catalog_targets(names, requested, label):
    entries = {term_key(term): term for term in names}
    unknown = [term for term in requested if term_key(term) not in entries]
    if unknown:
        raise ValueError(f"{label}不在词库中：{'、'.join(unknown)}")
    return {entries[term_key(term)] for term in requested}


def confirmed_modifiers(raw, names):
    # An icon can still be read as a leading character.
    if len(raw) != MODIFIER_SLOTS:
        return None
    found = []
    for line in raw:
        key = term_key(line)
        candidates = {names[candidate] for candidate in (
            key, key[1:] if key.startswith(MODIFIER_ICON_PREFIXES) else key
        ) if candidate in names}
        if len(candidates) != 1:
            return None
        found.append(candidates.pop())
    return tuple(sorted(found))


def modifier_slot_crops(image):
    strip = image.crop((250, 799, 995, 839)).convert("RGB")
    pixels = np.asarray(strip)
    columns = np.flatnonzero((pixels[11:35].min(axis=2) > 125).any(axis=0))
    groups = np.split(columns, np.flatnonzero(np.diff(columns) > 23) + 1)
    if len(groups) > MODIFIER_SLOTS and groups[MODIFIER_SLOTS][0] - groups[MODIFIER_SLOTS - 1][-1] > 64:
        # Bright animation outside the four slots is separated from the last name.
        groups = groups[:MODIFIER_SLOTS]
    if len(groups) != MODIFIER_SLOTS:
        return None

    slots = []
    for index, group in enumerate(groups):
        if group[-1] - group[0] < 45:
            # A bright icon can be the only part above the discovery threshold.
            # Extend into the dim text but leave space before the next slot.
            end = groups[index + 1][0] if index + 1 < len(groups) else strip.width
            start = group[-1] + 4
            if end - start <= 21:
                return None
            slots.append((strip.crop((start, 2, end - 7, 35)), True))
            continue
        left = group[0]
        icon_gaps = np.flatnonzero(np.diff(group) > 5)
        if icon_gaps.size and 9 <= group[icon_gaps[0]] - left <= 24:
            left = group[icon_gaps[0] + 1]
        slots.append((strip.crop((max(0, left - 5), 0, group[-1] + 6, strip.height)), False))
    return slots


def modifier_ocr_canvas(slots, variant):
    # Put each variable-width slot on its own row so OCR cannot join adjacent names.
    canvas = Image.new("RGB", (900, 192 * MODIFIER_SLOTS))
    for index, (crop, faint) in enumerate(slots):
        scale = 3
        luminance = np.asarray(crop.convert("L"), dtype=np.float32)
        if faint:
            luminance = np.clip((np.asarray(crop, dtype=np.int16)[:, :, 1] - 54) * 8, 0, 255)
            scale = 5
        elif variant == "binary":
            luminance = (luminance > 120) * 255
        elif variant == "contrast":
            luminance = np.clip((luminance - 80) * 2.8, 0, 255)
        text = Image.fromarray(luminance.astype(np.uint8))
        canvas.paste(text.resize((text.width * scale, text.height * scale), Image.Resampling.LANCZOS),
                     (8, index * 192 + 8))
    return canvas


def enlarged_faint_modifier(crop):
    # Read a faint slot on its own and keep the neighboring icon out of the crop.
    pixels = np.asarray(crop, dtype=np.int16)[:, :-14, 1]
    img = Image.fromarray(np.clip((pixels - 54) * 8, 0, 255).astype(np.uint8))
    canvas = Image.new("L", (img.width * 5 + 32, img.height * 5 + 32))
    canvas.paste(img.resize((img.width * 5, img.height * 5), Image.Resampling.LANCZOS), (16, 16))
    return canvas


def modifier_slot_text(lines):
    slots = [[] for _ in range(MODIFIER_SLOTS)]
    for line in lines:
        index = int(line["y"] * MODIFIER_SLOTS)
        if 0 <= index < len(slots):
            slots[index].append(line["text"])
    return [texts[0] if len(texts) == 1 else "" for texts in slots]


def confirmation_window(default, samples, initial_confirmation):
    if samples:
        estimate = max(default * 0.75, max(samples) * 1.5 + 2)
    else:
        estimate = max(default, initial_confirmation * 3 + 2)
    return min(default * 1.5, estimate)


def has_unseen_badge(image, index):
    x = BADGE_CENTERS[index]
    crop = centered_panel_crop(image, (x - 16, 177, x + 16, 209)).convert("RGB")
    crop = crop.resize((32, 32), Image.Resampling.LANCZOS)
    red, green, blue = np.asarray(crop, dtype=np.int16).transpose(2, 0, 1)
    gold = (red >= 170) & (green >= 110) & (red >= green) & (green >= blue + 32)
    dark = (red < 100) & (green < 85) & (blue < 75)
    # The badge has a gold rim and a gold book on a dark disk.
    rim = (gold[:7], gold[-7:], gold[:, :7], gold[:, -7:])
    return all(edge.sum() >= 12 for edge in rim) and gold[9:23, 9:23].sum() >= 90 and dark.sum() >= 220


def exit_card_choice(cards, image, special):
    ordinary = [i for i, name in enumerate(cards) if term_key(name) not in special]
    for index in ordinary:
        if has_unseen_badge(image, index):
            return index, True
    return (ordinary[0], False) if ordinary else (None, False)


def complete_investments(cards):
    return len(cards) == len(TITLES) and len(set(cards)) == len(TITLES)


def selected_card(image):
    # A selected card has long white strokes on all four sides. Ignore short
    # highlights from the artwork, badge and cursor, and reject ambiguous frames.
    matches = []
    for index, (x, _) in enumerate(CARD_POINTS):
        def stroke(box, axis):
            area = np.asarray(centered_panel_crop(image, box).convert("L"))
            return area.mean(axis=axis).max() >= 220

        if (stroke((x - 135, 146, x + 135, 182), 1)
                and stroke((x - 135, 704, x + 135, 740), 1)
                and stroke((x - 210, 255, x - 180, 623), 0)
                and stroke((x + 180, 255, x + 210, 623), 0)):
            matches.append(index)
    return matches[0] if len(matches) == 1 else None


class Run:
    worker = None
    saved_frames = 0

    def __init__(self, hwnd, pid, samples, ordinary_titles, root, capture_method=probe.CAPTURE_METHOD,
                 *, stop=None, stream_events=False, live_ocr=None, catalog=None,
                 input_method=probe.INPUT_METHOD, require_foreground=True,
                 mouse_idle_seconds=0.8, idle_timeout_seconds=30.0):
        self.hwnd = hwnd
        self.pid = pid
        self.samples = samples
        self.ordinary_titles = ordinary_titles
        self.root = root
        self.round = 1
        self.input_count = 0
        self.completed_rounds = 0
        self.stop = stop
        self.stream_events = stream_events
        self.require_foreground = require_foreground
        self.input_method = input_method
        self.mouse_idle_seconds = mouse_idle_seconds
        self.idle_timeout_seconds = idle_timeout_seconds
        self.page_reader = None
        self.transition_times = {} if live_ocr is not None else None
        self.initial_confirmation = None
        if live_ocr is not None:
            self.page_reader = PageReader(
                lambda canvas: self.read_page_labels(canvas, live_ocr, catalog), term_key, self.event)
        self.window_geometry = probe.client_geometry(hwnd, pid, require_foreground=require_foreground)
        keyboard_method = input_method if require_foreground else probe.MaaWin32InputMethodEnum.Null
        self.controller = probe.Win32Controller(hwnd, capture_method, input_method, keyboard_method)
        if not self.controller.set_screenshot_use_raw_size(True) or not self.controller.post_connection().wait().succeeded:
            raise RuntimeError("无法以原始尺寸绑定 MaaFramework 控制器。")

    def event(self, event, **fields):
        row = {"time": datetime.now().astimezone().isoformat(), "round": self.round, "event": event, **fields}
        with (self.root / "events.jsonl").open("a", encoding="utf-8") as stream:
            stream.write(json.dumps(row, ensure_ascii=False) + "\n")
        if self.stream_events:
            print(json.dumps(row, ensure_ascii=False), flush=True)

    def check_stop(self):
        if (self.stop is not None and self.stop.is_set()) or KEY_STATE(0x77):
            raise StopRequested("已停止。")

    def save_page_frame(self, image, filename, pages, *, action=None, frame_point=None):
        image.save(self.root / filename)
        self.saved_frames += 1
        if not getattr(self, "stream_events", False):
            return
        regions = []
        if self.page_reader is not None:
            for page in pages:
                label_page = "investment" if page == "confirm_ready" else page
                regions.extend({"box": box, "label": aliases[0]} for box, aliases in page_label_regions(image, label_page))
        self.event("frame_saved", file=filename, action=action, regions=regions, framePoint=frame_point)

    def live_frame(self):
        self.check_stop()
        geometry = probe.client_geometry(self.hwnd, self.pid, require_foreground=self.require_foreground)
        if geometry != self.window_geometry:
            raise RuntimeError("游戏窗口位置、尺寸、显示器或 DPI 已变化，已停止。")
        job = self.controller.post_screencap().wait()
        if not job.succeeded or geometry != probe.client_geometry(
            self.hwnd, self.pid, require_foreground=self.require_foreground
        ):
            raise RuntimeError("截图失败或窗口位置发生变化。")
        pixels = job.get()
        width, height = geometry["size"]
        if pixels.shape[:2] != (height, width) or int(pixels.max()) < 8:
            raise RuntimeError("截图尺寸与客户区不一致或截图为黑帧。")
        geometry["content"] = probe.content_viewport(pixels)
        top, _, content_height = geometry["content"]
        image = Image.fromarray(pixels[top:top + content_height, :, ::-1]).resize(SIZE, Image.Resampling.LANCZOS)
        image.info["center_y_scale"] = round(width * SIZE[1] / SIZE[0]) / content_height
        return image, geometry

    def matches(self, image, page):
        if page == "confirm_ready":
            return (self.matches(image, "investment")
                    and patch(image, (795, 816, 805, 826)).mean() > 145)
        if page == "board":
            if self.matches(image, "board_overlay"):
                return False
        if self.page_reader is not None:
            return self.page_reader.matches(image, page)
        if page in ("failed", "details", "return"):
            anchor, button = ANCHORS[page]
            sample = self.samples[page]
            expected = patch(sample, button) < 90
            actual = patch(image, button) < 90
            return (difference(image, anchor, sample) <= 24
                    and expected.any()
                    and (expected & actual).sum() >= 0.78 * (expected | actual).sum())
        return all(difference(image, box, self.samples[page]) <= 24 for box in ANCHORS[page])

    def read_page_labels(self, canvas, ocr, catalog):
        self.check_stop()
        if self.worker is not None:
            return self.worker.read(canvas, "page")["lines"]
        scratch = self.root / "page-ocr.png"
        canvas.save(scratch)
        try:
            result = read_ocr(ocr, catalog, scratch, "page")
        finally:
            scratch.unlink(missing_ok=True)
        self.check_stop()
        return result["lines"]

    def observe(self, pages, seconds):
        end = time.monotonic() + seconds
        previous = None
        while True:
            captured = time.monotonic()
            image, geometry = self.live_frame()
            matches = [page for page in pages if self.matches(image, page)]
            if time.monotonic() >= end:
                break
            current = matches[0] if len(matches) == 1 else None
            observation = (current, geometry)
            if current is not None and observation == previous:
                self.frame_deadline = min(end, captured + 2.5)
                self.event("recognized", page=current)
                return current, image, geometry
            previous = observation
            time.sleep(0.25)
            if time.monotonic() >= end:
                break
        filename = f"round-{self.round}-action-{self.input_count}-timeout-{uuid4().hex[:8]}.png"
        self.save_page_frame(image, filename, pages)
        self.event("page_timeout", file=filename, expected=list(pages), completedRounds=self.completed_rounds)
        raise PageTimeout(f"等待 {', '.join(pages)} 超时。")

    def settle(self, seconds, ready_page=None):
        started = time.monotonic()
        deadline = started + seconds
        previous = None
        stable = 0
        while time.monotonic() < deadline:
            image, _ = self.live_frame()
            # The encounter title can appear while input is still locked. Require
            # a minimum delay and three stable views before shortening the wait.
            if self.worker is not None and ready_page and time.monotonic() - started >= seconds / 2:
                area = (230, 789, 1220, 852) if ready_page == "modifiers" else ANCHORS["board"][-1]
                if self.matches(image, ready_page):
                    stable = stable + 1 if previous is not None and difference(image, area, previous) < 2 else 1
                    previous = image
                    if stable >= 3:
                        self.event("settled", page=ready_page, limit=seconds,
                                   seconds=round(time.monotonic() - started, 3))
                        return
                else:
                    previous = None
            time.sleep(0.25)

    def wait_for_mouse_idle(self):
        return wait_mouse_idle(
            self.mouse_idle_seconds,
            self.idle_timeout_seconds,
            check_stop=self.check_stop,
            on_wait=lambda seconds: self.event("mouse_idle_wait", idleSeconds=seconds),
        )

    def advance(self, page, point, next_pages, seconds, verify=None, *, verify_retries=0,
                retry_board_exit=False, allow_late_overlay=False, centered_panel=False):
        background = not getattr(self, "require_foreground", True)
        timings = getattr(self, "transition_times", None)
        mouse_retries = 0
        while True:
            if background:
                idle_position = self.wait_for_mouse_idle()
            observation_start = time.monotonic()
            source_pages = (page, "board_overlay") if allow_late_overlay else (page,)
            current, image, geometry = self.observe(source_pages, 5)
            if current == "board_overlay" and allow_late_overlay:
                self.event("late_board_overlay", previous=page, completedRounds=self.completed_rounds)
                self.advance(*EXIT_STEPS[0], centered_panel=True)
                self.settle(2, "board")
                return self.advance(page, point, next_pages, seconds, verify,
                                    verify_retries=verify_retries, retry_board_exit=retry_board_exit)
            if timings is not None and self.initial_confirmation is None:
                self.initial_confirmation = time.monotonic() - observation_start
                self.event("initial_confirmation", page=page, seconds=round(self.initial_confirmation, 3))
            verified = True if verify is None else verify(image)
            # None means OCR was inconclusive. A confirmed change stops immediately.
            if verified is None:
                if verify_retries == 0:
                    if page == "modifiers":
                        raise RuntimeError("点击前无法复核全部敌人词条，已停在词条页。")
                    raise RuntimeError("点击前无法复核全部投资卡，已停在投资页。")
                verify_retries -= 1
                continue
            if not verified:
                raise RuntimeError("点击前页面内容发生变化，已停在当前页面。")
            action = self.input_count + 1
            target = (point[0], centered_panel_y(image, point[1])) if centered_panel else point
            self.save_page_frame(image, f"{action:02d}-{page}-before.png", (page,), action=action, frame_point=target)
            x, y = probe.client_point(target, geometry["content"])
            geometry = {name: value for name, value in geometry.items() if name != "content"}
            origin = geometry["origin"]
            if not background:
                break
            if geometry != probe.client_geometry(self.hwnd, self.pid, require_foreground=False):
                raise RuntimeError("点击前游戏窗口位置或尺寸发生变化。")
            cursor_before = cursor_position()
            if cursor_before is None:
                raise RuntimeError("无法读取光标位置，已停止。")
            if cursor_before == idle_position and KEY_STATE(1) >= 0 and KEY_STATE(2) >= 0:
                break
            mouse_retries += 1
            self.event("mouse_recheck", page=page, attempt=mouse_retries)
            if mouse_retries >= 3:
                raise RuntimeError("复核期间鼠标持续活动，已停在当前页面。")
        if not background:
            hit = probe.window_from_point(win.POINT(origin[0] + x, origin[1] + y))
            if (KEY_STATE(1) < 0 or KEY_STATE(2) < 0
                    or not hit or probe.root_window(hit, 2) != self.hwnd
                    or geometry != probe.client_geometry(self.hwnd, self.pid)):
                raise RuntimeError("鼠标正在操作，或点击前窗口、点位发生变化。")
        self.check_stop()
        if time.monotonic() >= getattr(self, "frame_deadline", float("inf")):
            raise RuntimeError("点击前画面已过期，已取消本次点击。")
        self.input_count = action
        click_start = time.monotonic()
        accepted = self.controller.post_click(x, y).wait().succeeded
        input_seconds = time.monotonic() - click_start
        extra = {}
        if background:
            cursor_after = cursor_position()
            delta = (
                [cursor_after[0] - cursor_before[0], cursor_after[1] - cursor_before[1]]
                if cursor_before is not None and cursor_after is not None else None
            )
            extra = {"cursorBefore": cursor_before, "cursorAfter": cursor_after, "cursorDelta": delta}
        self.event("input_result", action=action, page=page, point=(x, y), accepted=accepted,
                   inputSeconds=round(input_seconds, 3), **extra)
        if not accepted:
            raise RuntimeError("MaaFramework 点击失败。")
        time.sleep(0.2)
        transition = (page, next_pages)
        samples = timings.get(transition, []) if timings is not None else []
        wait_seconds = confirmation_window(seconds, samples, self.initial_confirmation) if timings is not None else seconds
        self.event("confirmation_window", action=action, previous=page, expected=list(next_pages),
                   seconds=round(wait_seconds, 3), previousSamples=len(samples))
        try:
            next_page, after, _ = self.observe(next_pages, wait_seconds)
            if timings is not None:
                timings[transition] = [*samples[-3:], time.monotonic() - click_start]
        except PageTimeout:
            if not retry_board_exit:
                raise
            next_page, after, _ = self.observe(("abandon", "board"), 5)
            if next_page == "board":
                self.event("board_exit_retry", action=action, page=next_page,
                           completedRounds=self.completed_rounds)
                return self.advance(page, point, next_pages, seconds,
                                    verify=lambda frame: not self.matches(frame, "abandon"))
        self.save_page_frame(after, f"{action:02d}-{next_page}-after.png", (next_page,), action=action)
        self.event("page_confirmed", action=action, previous=page, page=next_page,
                   confirmationSeconds=round(time.monotonic() - click_start, 3))
        return next_page

    def stop_on_modifier_hit(self, ocr, catalog, target):
        names = {term_key(name): name for name in json.loads(catalog.read_text(encoding="utf-8-sig"))["modifiers"]}
        if target and term_key(target) not in names:
            raise ValueError("指定的目标词缀不在词库中。")
        start, _, _ = self.observe(("home", "mode", "difficulty", "modifiers"), 6)
        for step in STEPS[:3]:
            if step[0] == start:
                start = self.advance(*step)
        self.settle(8)
        previous = []
        for index in range(1, 6):
            _, image, _ = self.observe(("modifiers",), 6)
            matched = self.modifier_ocr(ocr, catalog, image, str(index), names)
            if matched and matched == previous and (not target or names[term_key(target)] in matched):
                self.event("matched_stop", matched=matched, target=target, inputs=self.input_count)
                return
            previous = matched
        raise RuntimeError("五次 OCR 内未获得连续两帧一致的目标命中，已停在词条页。")

    def read_crop(self, ocr, catalog, image, path, mode):
        if self.worker is not None:
            return self.worker.read(image, mode)
        image.save(path)
        return read_ocr(ocr, catalog, path, mode)

    def modifier_ocr(self, ocr, catalog, image, frame, names):
        if self.worker is None:
            image.save(self.root / f"modifiers-{frame}.png")
        slots = modifier_slot_crops(image)
        if slots is None:
            self.event("modifier_ocr", frame=frame, raw=[], matched=[])
            return None
        faint_text = {}
        for variant in ("contrast", "binary", "grayscale"):
            canvas = modifier_ocr_canvas(slots, variant)
            path = self.root / f"modifier-slots-{frame}-{variant}.png"
            self.check_stop()
            raw = modifier_slot_text(self.read_crop(ocr, catalog, canvas, path, "page")["lines"])
            self.check_stop()
            for index, (crop, faint) in enumerate(slots):
                if not faint or term_key(raw[index]) in names:
                    continue
                if index not in faint_text:
                    slot_path = self.root / f"modifier-slot-{frame}-{index + 1}.png"
                    lines = self.read_crop(ocr, catalog, enlarged_faint_modifier(crop), slot_path, "page")["lines"]
                    self.check_stop()
                    faint_text[index] = lines[0]["text"] if len(lines) == 1 else ""
                if term_key(faint_text[index]) in names:
                    raw[index] = faint_text[index]
            matched = confirmed_modifiers(raw, names)
            self.event("modifier_ocr", frame=frame, variant=variant, raw=raw, matched=matched or [])
            if matched is not None:
                return matched
        return None

    def read_modifiers(self, ocr, catalog, names):
        previous = None
        for attempt in range(1, 6):
            _, image, _ = self.observe(("modifiers",), 6)
            current = self.modifier_ocr(ocr, catalog, image, f"{self.round}-{attempt}", names)
            if current is not None and current == previous:
                return current
            previous = current
        return None

    def recognize_investments(self, ocr, catalog, image, label):
        strip = self.root / f"{label}-titles.png"
        titles = centered_panel_crop(image, (180, 309, 1420, 341)).resize((2480, 64), Image.Resampling.LANCZOS)
        result = self.read_crop(ocr, catalog, titles, strip, "investments")
        if len(result["raw"]) != len(TITLES):
            return {**result, "matched": []}
        if complete_investments(result["matched"]):
            return result

        known = {term_key(name): name for name in result["matched"]}
        cards = []
        for index, (line, (x, _)) in enumerate(zip(result["raw"], CARD_POINTS)):
            name = known.get(term_key(line))
            if name is None:
                crop = ImageOps.autocontrast(centered_panel_crop(image, (x - 60, 313, x + 62, 340)).convert("L"))
                detail = self.root / f"{label}-title-{index}.png"
                enlarged = crop.resize((crop.width * 3, crop.height * 3), Image.Resampling.LANCZOS)
                retried = self.read_crop(ocr, catalog, enlarged, detail, "investments")
                if len(retried["raw"]) == 1 and len(retried["matched"]) == 1:
                    name = retried["matched"][0]
                    result["raw"][index] = retried["raw"][0]
            if name is not None:
                cards.append(name)
        result["matched"] = cards
        return result

    def read_investments(self, ocr, catalog, stage, *, allow_unstable=False):
        previous = []
        for attempt in range(1, 6):
            _, image, _ = self.observe(("investment",), 6)
            if self.worker is None:
                image.save(self.root / f"{stage}-{attempt}.png")
            result = self.recognize_investments(ocr, catalog, image, f"{stage}-{attempt}")
            self.event("investment_ocr", phase=stage, frame=attempt, **result)
            names = [term_key(line) for line in result["raw"]]
            if names == previous and len(names) == 3 and all(names):
                return result
            previous = names
        if allow_unstable:
            return None
        raise RuntimeError("投资卡标题 OCR 未能连续两次稳定读出三张卡。")

    def refresh_investments(self, ocr, catalog, targets):
        start, _, _ = self.observe(("home", "mode", "difficulty", "modifiers", "route", "investment"), 6)
        for step in STEPS[:3]:
            if step[0] == start:
                start = self.advance(*step)
        if start == "modifiers":
            self.settle(8)
            start = self.advance(*STEPS[3])
        if start == "route":
            self.advance(*STEPS[4])
        return self.check_investments(ocr, catalog, targets, allow_unstable=False)

    def check_investments(self, ocr, catalog, targets, *, allow_unstable=True):
        before = self.read_investments(ocr, catalog, f"round-{self.round}-before_refresh",
                                       allow_unstable=allow_unstable)
        if before is None:
            return self.investment_outcome("unknown", [], [], refreshed=False)
        if not complete_investments(before["matched"]):
            return self.investment_outcome("unknown", [], before["matched"], refreshed=False)
        hits = [term for term in before["matched"] if term in targets]
        if hits:
            return self.investment_outcome("matched", hits, before["matched"], refreshed=False)
        if self.read_refresh_count(ocr, catalog, "before_refresh") == 0:
            return self.investment_outcome("miss", [], before["matched"], refreshed=False)

        attempt = 0

        def verify_refresh(image):
            nonlocal attempt
            if self.matches(image, "confirm_ready"):
                raise RuntimeError("投资页已有选中的卡，已停止刷新。")
            attempt += 1
            current = self.recognize_investments(ocr, catalog, image, f"round-{self.round}-refresh-click-{attempt}")
            self.event("investment_refresh_ocr", attempt=attempt, **current)
            if not complete_investments(current["matched"]):
                return None
            if current["matched"] != before["matched"] or self.read_refresh_count(ocr, catalog, "refresh_click", image) != 1:
                raise RuntimeError("点击前投资卡或剩余刷新次数已变化，已停在投资页。")
            return True

        self.advance("investment", (560, 820), ("investment",), 12,
                     verify=verify_refresh, verify_retries=2)
        self.settle(2)
        after = self.read_investments(ocr, catalog, f"round-{self.round}-after_refresh",
                                      allow_unstable=allow_unstable)
        if self.read_refresh_count(ocr, catalog, "after_refresh") != 0:
            raise RuntimeError("未确认刷新次数已用尽，已停在投资页。")
        if after is None:
            return self.investment_outcome("unknown", [], [], refreshed=True)
        if not complete_investments(after["matched"]):
            return self.investment_outcome("unknown", [], after["matched"], refreshed=True)
        hits = [term for term in after["matched"] if term in targets]
        outcome = "matched" if hits else "miss"
        return self.investment_outcome(outcome, hits, after["matched"], refreshed=True)

    def investment_outcome(self, outcome, hits, cards, refreshed):
        result = {"outcome": outcome, "matched": hits, "cards": cards, "refreshed": refreshed}
        self.event("investment_result", **result, inputs=self.input_count)
        return result

    def read_refresh_count(self, ocr, catalog, phase, image=None):
        if image is None:
            _, image, _ = self.observe(("investment",), 5)
        strip = self.root / f"round-{self.round}-refresh-count-{phase}.png"
        count_image = image.crop((580, 800, 714, 841)).resize((536, 164), Image.Resampling.LANCZOS)
        raw = self.read_crop(ocr, catalog, count_image, strip, "investments")["raw"]
        count = re.search(r"剩[余餘]次数([01])$", "".join(char for line in raw for char in line if char.isalnum()))
        self.event("refresh_count_ocr", raw=raw, phase=phase)
        if not count:
            raise RuntimeError("无法确认投资页剩余刷新次数，已停在投资页。")
        return int(count[1])

    def reroll(self, count, resume):
        start, _, _ = self.observe((resume,) if resume else ("home", "mode"), 5)
        for current in range(1, count + 1):
            self.round = current
            start_index = next((i for i, step in enumerate(STEPS) if step[0] == start), len(STEPS)) if current == 1 else 0
            for step in STEPS[start_index:]:
                if step[0] == "modifiers" and start_index < 3:
                    # The title and Next can render before the encounter animation releases input.
                    self.settle(8)
                self.advance(*step)
            if current == 1 and any(step[0] == start for step in EXIT_STEPS):
                next_page = start
            else:
                next_page = self.finish_investment()
            self.return_home(next_page)

    def reroll_investments(self, ocr, catalog, targets, count, special):
        for current in range(1, count + 1):
            self.round = current
            result = self.refresh_investments(ocr, catalog, targets)
            if result["outcome"] != "miss":
                return result

            if not self.exit_investment(ocr, catalog, result["cards"], special):
                return {**result, "outcome": "unknown", "reason": "no_ordinary_card"}
        return result

    def exit_investment(self, ocr, catalog, cards, special):
        _, image, _ = self.observe(("investment",), 5)
        index, unseen = exit_card_choice(cards, image, special)
        if index is None:
            self.event("investment_exit_blocked", cards=cards, reason="no_ordinary_card")
            return False

        attempt = 0

        def verify_card(image):
            nonlocal attempt
            if self.matches(image, "confirm_ready"):
                return False
            attempt += 1
            current = self.recognize_investments(ocr, catalog, image, f"round-{self.round}-exit-card-click-{attempt}")
            self.event("investment_exit_ocr", attempt=attempt, **current)
            if not complete_investments(current["matched"]):
                return None
            return current["matched"] == cards and exit_card_choice(cards, image, special)[0] == index

        self.event("investment_exit_card", name=cards[index], index=index, unseen_badge=unseen)
        def verify_selected(image):
            current = self.recognize_investments(ocr, catalog, image, f"round-{self.round}-selected")
            self.event("investment_selected_ocr", index=index, **current)
            return current["matched"] == cards

        self.return_home(self.confirm_investment(index, verify_card, verify_retries=2,
                                                 verify_selected=verify_selected))
        return True

    def run_openings(self, ocr, catalog, modifier_names, required, excluded, require_all, targets, count, special):
        for self.round in range(1, count + 1):
            for step in STEPS[:3]:
                self.advance(*step)
            self.settle(8, "modifiers")

            modifiers = ()
            modifier_match = True
            verify_modifiers = None
            if required or excluded:
                modifiers = self.read_modifiers(ocr, catalog, modifier_names)
                if modifiers is None:
                    return self.opening_outcome("unknown", "modifiers", reason="unconfirmed_modifiers")
                hits = required.intersection(modifiers)
                banned = excluded.intersection(modifiers)
                modifier_match = not banned and (not required or (hits == required if require_all else bool(hits)))
                self.event("modifier_result", passed=modifier_match, hits=sorted(hits), excluded=sorted(banned),
                           modifiers=modifiers)
                if modifier_match and not targets:
                    return self.opening_outcome("matched", "modifiers", modifiers=modifiers)

                def verify_modifiers(image):
                    current = self.modifier_ocr(ocr, catalog, image, f"{self.round}-click", modifier_names)
                    return None if current is None else current == modifiers

            self.advance(*STEPS[3], verify=verify_modifiers, verify_retries=2 if verify_modifiers else 0)
            self.advance(*STEPS[4])
            if modifier_match:
                investment = self.check_investments(ocr, catalog, targets)
                if investment["outcome"] != "miss":
                    return self.opening_outcome(investment["outcome"], "investment",
                                                modifiers=modifiers, investment=investment)
                cards = investment["cards"]
            else:
                read = self.read_investments(ocr, catalog, f"round-{self.round}-exit", allow_unstable=True)
                cards = read["matched"] if read else []
                if not complete_investments(cards):
                    return self.opening_outcome("unknown", "investment", modifiers=modifiers,
                                                reason="unconfirmed_exit_cards")

            if not self.exit_investment(ocr, catalog, cards, special):
                return self.opening_outcome("unknown", "investment", modifiers=modifiers, reason="no_ordinary_card")
        return self.opening_outcome("miss", "home", reason="round_limit")

    def opening_outcome(self, outcome, page, **details):
        result = {"outcome": outcome, "page": page, "round": self.round, **details}
        self.event("opening_result", **result, inputs=self.input_count)
        return result

    def return_home(self, page):
        exit_index = next(i for i, step in enumerate(EXIT_STEPS) if step[0] == page)
        for step in EXIT_STEPS[exit_index:]:
            retry_board_exit = step[0] == "board" and self.page_reader is not None
            self.advance(*step, retry_board_exit=retry_board_exit, allow_late_overlay=step[0] == "board",
                         centered_panel=step[0] != "board")
            if step[0] == "board_overlay":
                self.settle(2, "board")
        self.completed_rounds += 1

    def finish_investment(self):
        _, image, _ = self.observe(("investment",), 5)
        ordinary = [i for i, box in enumerate(TITLES) if self.ordinary_card(image, box)]
        if not ordinary:
            image.save(self.root / "unknown-investments.png")
            raise RuntimeError("当前投资卡未命中已采样的普通卡，停在投资页。")
        index = ordinary[0]
        return self.confirm_investment(index, lambda frame: self.ordinary_card(frame, TITLES[index]))

    def confirm_investment(self, index, verify, *, verify_retries=0, verify_selected=None):
        self.advance("investment", CARD_POINTS[index], ("confirm_ready",), 8,
                     verify=verify, verify_retries=verify_retries, centered_panel=True)
        def confirm(frame):
            return selected_card(frame) == index and (verify_selected is None or verify_selected(frame))

        # The bottom button is viewport-anchored even on a full 16:10 frame.
        self.advance("confirm_ready", (900, 821), ("board_overlay", "board"), 20, verify=confirm)
        self.settle(3, "board")
        page, _, _ = self.observe(("board_overlay", "board"), 5)
        return page

    def ordinary_card(self, image, box):
        crop = centered_panel_crop(image, box).convert("L")
        title = np.asarray(crop.resize((box[2] - box[0], box[3] - box[1]), Image.Resampling.LANCZOS)) > 205
        if not title.any():
            return False
        for reference in self.ordinary_titles:
            for shift in range(-3, 4):
                aligned = np.roll(reference, shift, axis=1)
                if (title & aligned).sum() >= 0.85 * (title | aligned).sum():
                    return True
        return False


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("samples", nargs="?", type=Path,
                        help="Optional reference images for opening OCR; required for legacy diagnostics")
    parser.add_argument("--rounds", type=int, help="Opening round limit (1–999); legacy diagnostics only allow 1 or 2")
    parser.add_argument("--resume", choices=("modifiers", "route", "investment", *(step[0] for step in EXIT_STEPS)),
                        help="Resume a reroll test from a verified checkpoint")
    parser.add_argument("--frame-pool", action="store_true")
    parser.add_argument("--background", action="store_true",
                        help="后台测试版模式：FramePool + SendMessageWithCursorPos，不激活窗口，点击前等待鼠标闲置")
    parser.add_argument("--idle-seconds", type=float, default=0.8,
                        help="后台模式下点击前要求鼠标闲置的秒数（0–10，默认 0.8）")
    parser.add_argument("--modifier-ocr", type=Path, help="OCR probe DLL; stop on a repeatable hit from the opening catalog")
    parser.add_argument("--target-modifier", action="append", default=[], help="Catalog modifier to match; repeat with --opening-ocr")
    parser.add_argument("--exclude-modifier", action="append", default=[], help="Reject a round with this modifier; repeat as needed")
    parser.add_argument("--require-all-modifiers", action="store_true", help="Require every target modifier instead of any")
    parser.add_argument("--opening-ocr", type=Path, help="OCR probe DLL for the combined foreground task, starting at the home page")
    parser.add_argument("--investment-ocr", type=Path, help="Check specified investments, refreshing once on a confirmed miss")
    parser.add_argument("--target-investment", action="append", default=[], help="Catalog target, repeat to match any of several names")
    parser.add_argument("--catalog", type=Path, default=Path("src/CurrencyWars.App/Profiles/terms.zh-CN.json"))
    parser.add_argument("--profile", type=Path, default=Path(__file__).resolve().parents[2]
                        / "src/CurrencyWars.App/Profiles/opening.zh-CN.json")
    parser.add_argument("--diagnostics-root", type=Path,
                        default=Path(os.environ["LOCALAPPDATA"]) / "BetterCurrencyWars" / "maa-probe")
    parser.add_argument("--wpf", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.samples is None and not args.opening_ocr:
        parser.error("reference samples are required for legacy diagnostics")
    request = None
    stop = None
    if args.wpf:
        if not args.opening_ocr:
            parser.error("--wpf requires --opening-ocr")
        request = json.loads(sys.stdin.readline())
        args.target_modifier = request["required"]
        args.exclude_modifier = request["excluded"]
        args.target_investment = request["investments"]
        args.require_all_modifiers = request["requireAll"]
        args.rounds = request["rounds"]
        if request.get("background"):
            args.background = True
        stop = Event()

        def watch_parent():
            try:
                os.read(sys.stdin.fileno(), 1)
            finally:
                stop.set()

        Thread(target=watch_parent, daemon=True).start()
    if not 0.0 <= args.idle_seconds <= 10.0:
        parser.error("--idle-seconds must be between 0 and 10")
    if args.rounds is not None and not 1 <= args.rounds <= (999 if args.opening_ocr else 2):
        parser.error("--rounds must be 1–999 for --opening-ocr, or 1–2 for diagnostics")
    if args.opening_ocr:
        if args.modifier_ocr or args.investment_ocr or args.resume:
            parser.error("--opening-ocr starts from home and cannot be combined with diagnostics or --resume")
        if not (args.target_modifier or args.exclude_modifier or args.target_investment):
            parser.error("--opening-ocr requires at least one target or exclusion")
        if args.require_all_modifiers and not args.target_modifier:
            parser.error("--require-all-modifiers requires --target-modifier")
    elif args.exclude_modifier or args.require_all_modifiers or len(args.target_modifier) > 1:
        parser.error("multiple targets, exclusions and all-match modifier rules require --opening-ocr")
    if args.modifier_ocr and (args.rounds or args.resume):
        parser.error("--modifier-ocr is a stop-at-modifiers run")
    if args.target_modifier and not (args.modifier_ocr or args.opening_ocr):
        parser.error("--target-modifier requires --modifier-ocr or --opening-ocr")
    if args.investment_ocr and (args.modifier_ocr or args.resume):
        parser.error("--investment-ocr cannot be combined with modifier diagnostics or --resume")
    if not args.opening_ocr and bool(args.investment_ocr) != bool(args.target_investment):
        parser.error("--investment-ocr and --target-investment must be used together")
    if args.resume and not args.rounds:
        parser.error("--resume requires --rounds")
    root = args.diagnostics_root / uuid4().hex
    root.mkdir(parents=True)
    result = {"directory": str(root), "status": "failed"}
    run = None
    try:
        if request is not None:
            args.catalog = root / "terms.json"
            args.catalog.write_text(json.dumps(request["catalog"], ensure_ascii=False), encoding="utf-8")
            print(json.dumps({"event": "diagnostics", "directory": str(root)}, ensure_ascii=False), flush=True)
        targets = required = excluded = set()
        modifier_names = {}
        if args.opening_ocr or args.investment_ocr:
            terms = json.loads(args.catalog.read_text(encoding="utf-8-sig"))
            targets = catalog_targets(terms["investments"], args.target_investment, "目标投资")
            if args.opening_ocr:
                modifier_names = {term_key(name): name for name in terms["modifiers"]}
                required = catalog_targets(terms["modifiers"], args.target_modifier, "目标词缀")
                excluded = catalog_targets(terms["modifiers"], args.exclude_modifier, "排除词缀")
                if required & excluded:
                    raise ValueError("同一个词缀不能同时设为目标和排除项。")
        special = set()
        if args.opening_ocr or (args.investment_ocr and args.rounds):
            special = {term_key(term) for term in json.loads(
                args.profile.read_text(encoding="utf-8-sig"))["specialInvestments"]}
            if not special or "" in special:
                raise ValueError("页面配置的特殊投资名称无效。")
        samples = {}
        if args.samples is not None:
            sources = json.loads(args.samples.read_text(encoding="utf-8-sig"))
            if args.opening_ocr or args.rounds:
                pages = ANCHORS
            elif args.investment_ocr:
                pages = ("home", "mode", "difficulty", "modifiers", "route", "investment")
            elif args.modifier_ocr:
                pages = ("home", "mode", "difficulty", "modifiers")
            else:
                pages = ("home", "mode")
            for page in pages:
                with Image.open(sources[page]) as sample:
                    if sample.size != SIZE:
                        raise RuntimeError(f"{page} 参考帧必须是 1600×900。")
                    samples[page] = sample.convert("RGB")
        if stop is not None and stop.is_set():
            raise StopRequested("已停止。")
        if probe.Library.version().removeprefix("v") != probe.MAA_VERSION or not probe.set_dpi_context(-4):
            raise RuntimeError("MaaFramework 版本或 DPI 初始化失败。")
        windows = probe.star_rail_windows()
        if len(windows) != 1:
            raise RuntimeError("需要有且仅有一个可见的 StarRail 窗口。")
        hwnd, window = next(iter(windows.items()))
        if not args.background:
            probe.activate_game(hwnd, window["pid"])
        ordinary_titles = []
        if args.rounds and not (args.opening_ocr or args.investment_ocr):
            ordinary_titles.extend(patch(samples["investment"], box) > 205 for box in TITLES)
            for extra in sources.get("ordinaryInvestments", []):
                index = extra["cardIndex"]
                if not isinstance(index, int) or not 0 <= index < len(TITLES):
                    raise ValueError("ordinaryInvestments 的 cardIndex 必须是 0、1 或 2。")
                with Image.open(extra["image"]) as sample:
                    if sample.size != SIZE:
                        raise ValueError("普通投资参考帧必须是 1600×900。")
                    ordinary_titles.append(patch(sample, TITLES[index]) > 205)
        capture_method = BACKGROUND_CAPTURE_METHOD if (args.background or args.frame_pool) else probe.CAPTURE_METHOD
        input_method = BACKGROUND_INPUT_METHOD if args.background else probe.INPUT_METHOD
        run = Run(hwnd, window["pid"], samples, ordinary_titles, root, capture_method,
                  stop=stop, stream_events=args.wpf,
                  live_ocr=args.opening_ocr if args.samples is None else None, catalog=args.catalog,
                  input_method=input_method, require_foreground=not args.background,
                  mouse_idle_seconds=args.idle_seconds)
        run.event("run_mode", mode="background" if args.background else "foreground",
                  screencap=capture_method.name, input=input_method.name,
                  idleSeconds=args.idle_seconds if args.background else 0)
        run.event("screenshot_backend", method=capture_method.name)
        if args.opening_ocr:
            run.event("page_recognition", method="live_ocr" if args.samples is None else "references")
        if args.opening_ocr:
            count = args.rounds or 1
            run.event("opening_settings", required=sorted(required), excluded=sorted(excluded),
                      require_all=args.require_all_modifiers, investments=sorted(targets), max_rounds=count)
            started = time.monotonic()
            worker = OcrWorker(args.opening_ocr, args.catalog, run.check_stop) if args.wpf else None
            try:
                with worker if worker is not None else nullcontext():
                    run.worker = worker
                    result["opening"] = run.run_openings(args.opening_ocr, args.catalog, modifier_names, required,
                                                         excluded, args.require_all_modifiers, targets, count, special)
            finally:
                if worker is not None:
                    run.event("performance", ocrCalls=worker.calls, ocrSeconds=round(worker.seconds, 3),
                              elapsedSeconds=round(time.monotonic() - started, 3), savedFrames=run.saved_frames)
        elif args.investment_ocr:
            run.event("investment_targets", targets=sorted(targets))
            if args.rounds:
                result["investment"] = run.reroll_investments(args.investment_ocr, args.catalog,
                                                             targets, args.rounds, special)
            else:
                result["investment"] = run.refresh_investments(args.investment_ocr, args.catalog, targets)
        elif args.modifier_ocr:
            run.stop_on_modifier_hit(args.modifier_ocr, args.catalog, next(iter(args.target_modifier), None))
        elif args.rounds:
            run.reroll(args.rounds, args.resume)
        else:
            run.advance(*STEPS[0])
        result["status"] = "ok"
    except StopRequested as error:
        result.update(status="stopped", error=str(error))
    except (KeyError, OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        result["error"] = str(error)
    if run:
        result.update(inputCount=run.input_count, completedRounds=run.completed_rounds)
    if args.wpf:
        try:
            pending_result = root / "result.tmp"
            pending_result.write_text(json.dumps(result, ensure_ascii=False), encoding="utf-8")
            pending_result.replace(root / "result.json")
        except OSError:
            # The parent still receives the outcome when a local result cannot be saved.
            pass
    print(json.dumps(result, ensure_ascii=False))
    return int(result["status"] != "ok")


if __name__ == "__main__":
    raise SystemExit(main())
