"""Confirm opening pages by their visible labels in the current frame."""

from PIL import Image


def centered_panel_y(image, y):
    center = image.height / 2
    return round(center + (y - center) * image.info.get("center_y_scale", 1))


def centered_panel_crop(image, box):
    left, top, right, bottom = box
    return image.crop((left, centered_panel_y(image, top), right, centered_panel_y(image, bottom)))


PAGE_LABELS = {
    "home": (
        ((20, 70, 440, 157), ("货币战争",)),
        ((1205, 788, 1441, 834), ("开始货币战争", "开始货币找争")),
    ),
    "mode": (
        ((67, 168, 191, 209), ("标准博弈",)),
        ((1291, 784, 1437, 820), ("进入标准博弈", "开始标准博弈")),
    ),
    "difficulty": (
        ((85, 46, 194, 86), ("入画奇航",)),
        ((1355, 790, 1463, 823), ("开始对局",)),
    ),
    "modifiers": (
        ((391, 145, 577, 217), ("本场对局首领",)),
        ((1117, 803, 1210, 839), ("下一步",)),
    ),
    "route": (
        ((600, 245, 1000, 344), ("位面", "第一位面")),
        ((716, 786, 882, 820), ("点击空白处继续", "点击空白继续")),
    ),
    "investment": (
        ((716, 59, 881, 109), ("投资环境", "资环境")),
        ((550, 790, 720, 846), ("剩余次数1", "剩余次数0", "剩餘次数1", "剩餘次数0")),
    ),
    "board_overlay": (
        ((590, 350, 1020, 440), ("本局奇遇",)),
        ((718, 569, 885, 607), ("点击空白处继续", "点击空处继续", "点击空白继续")),
    ),
    "board": (
        ((15, 20, 570, 90), ("备战阶段",)),
        ((1288, 785, 1450, 855), ("商店",)),
    ),
    "abandon": (
        ((520, 345, 1090, 531), ("当前进度",)),
        ((580, 601, 705, 638), ("放弃并结算",)),
    ),
    "failed": (
        ((600, 140, 1000, 260), ("挑战失败", "挑找失败")),
        ((758, 729, 845, 765), ("下一步",)),
    ),
    "details": (
        ((364, 146, 502, 186), ("对局未完成",)),
        ((755, 732, 845, 767), ("下一页", "下首")),
    ),
    "return": (
        ((500, 120, 1050, 230), ("总经济",)),
        ((725, 732, 876, 767), ("返回货币战争",)),
    ),
}


def page_label_regions(frame, page):
    for index, (box, aliases) in enumerate(PAGE_LABELS.get(page, ())):
        centered = page in ("abandon", "board_overlay", "details", "return") or (page == "failed" and index == 1)
        if centered:
            left, top, right, bottom = box
            box = left, centered_panel_y(frame, top), right, centered_panel_y(frame, bottom)
        yield box, aliases


class PageReader:
    def __init__(self, read, normalize, report):
        self.read = read
        self.normalize = normalize
        self.report = report
        self.frame = None
        self.results = {}

    def matches(self, frame, page):
        if frame is not self.frame:
            self.frame = frame
            self.results.clear()
        if page not in self.results:
            self.results[page] = self._read(frame, page)
        return self.results[page]

    def _read(self, frame, page):
        labels = tuple(page_label_regions(frame, page))
        crops = []
        for box, _ in labels:
            crop = frame.crop(box).convert("RGB")
            scale = 2 if crop.width >= 300 else 3
            crops.append(crop.resize((crop.width * scale, crop.height * scale), Image.Resampling.LANCZOS))
        gap = 32
        canvas = Image.new("RGB", (max(crop.width for crop in crops), sum(crop.height + gap for crop in crops)))
        bands = []
        top = 0
        for crop in crops:
            canvas.paste(crop, (0, top))
            bands.append((top, top + crop.height))
            top += crop.height + gap
        lines = self.read(canvas)
        recognized = [
            [self.normalize(line["text"]) for line in lines if low <= line["y"] * canvas.height < high]
            for low, high in bands
        ]
        if page == "board_overlay":
            # The cursor can split the continue prompt into two OCR lines.
            prompt = recognized[1]
            if "点击空" in prompt and "处继续" in prompt:
                prompt.append("点击空处继续")
        confirmed = all(any(text in aliases for text in texts) for (_, aliases), texts in zip(labels, recognized))
        if not confirmed:
            self.report("page_ocr_miss", page=page, labels=recognized)
        return confirmed
