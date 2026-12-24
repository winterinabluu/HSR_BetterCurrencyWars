# A1 · 游戏客户区截图

探针使用 MaaFramework 6.0.0，在 Windows x64 上枚举由 `StarRail.exe` 持有的窗口。选定窗口后，使用 `DXGI_DesktopDup_Window` 保存一帧原始尺寸截图。它记录 `Seize` 作为本次控制器配置，发送的输入次数为零。

MaaPiCli 用于后续运行 Pipeline。A1 单独使用 Python 绑定，便于把窗口句柄、客户区、显示器、DPI 和原始帧尺寸写入同一条记录。依赖锁以 Windows x64 和 Python 3.14 为基准。

在仓库根目录用 PowerShell 运行。

```powershell
python -m venv artifacts/maa-probe-venv
$probePython = '.\artifacts\maa-probe-venv\Scripts\python.exe'
& $probePython -m pip install -r tools/maa-probe/requirements.txt
& $probePython -X utf8 tools/maa-probe/probe.py --list
```

只有一个游戏窗口时，直接运行 `--capture`。有多个时，从列表选择窗口，把 `0x1234` 替换成对应句柄。

```powershell
& $probePython -X utf8 tools/maa-probe/probe.py --capture
# 有多个窗口时，使用下面的命令指定窗口。
& $probePython -X utf8 tools/maa-probe/probe.py --hwnd 0x1234
```

启动截图时，探针会尝试还原并激活所选窗口。Windows 拒绝切换前台或客户区存在可检测的遮挡时，探针会停止并报告原因。

每次抓帧使用 `%LocalAppData%\BetterCurrencyWars\maa-probe` 下的独立目录。用 `capture.json` 核对窗口信息和截图尺寸，再打开 `screen.png`，确认与当时的游戏画面一致。探针会检查前台状态、客户区内五个采样点、抓帧前后的几何和近黑帧。截图可能含 UID，验收原图留在本机。

## 前台实机试跑

`live_smoke.py` 使用与截图探针相同的 MaaFramework 控制器。单步只点击一次首页的「开始货币战争」，并用新帧确认进入模式选择页。提供 `--rounds 2` 时运行两轮未命中演练，每轮进入游戏后放弃并结算。试跑遇到未知投资卡或无法确认换页时停止。游戏失焦、窗口移动或按下 F8 时也会停止。

样本文件是本机 JSON，键为 `live_smoke.py` 中的页面名，值为对应的 1600×900 原始 PNG 绝对路径。单步只需要 `home` 和 `mode`，两轮演练使用全部页面样本。投资页参考帧里的卡片必须是已确认可正常进入备战页的普通投资。

可用 `ordinaryInvestments` 补录本机采集的普通投资。每项包含 `image`（PNG 路径）及 `cardIndex`（从左到右为 0、1、2）。要从已确认的页面接着试跑，可以加 `--resume investment` 等参数，具体页面见 `--help`。

```powershell
& $probePython -X utf8 tools/maa-probe/live_smoke.py artifacts/maa-live-samples.json
& $probePython -X utf8 tools/maa-probe/live_smoke.py artifacts/maa-live-samples.json --rounds 2
```

每次试跑将动作前后的截图和 `events.jsonl` 保存在独立目录。点击已提交和页面已切换分别记录。`--rounds` 验证控制器和未命中退出路径。

### 词缀 OCR 与停页

诊断复用应用的 Windows 简中 OCR。进入词条页后，最多读取五张新截图，记录原始文字与词库命中，连续两帧一致时确认命中。可用 `--target-modifier` 指定某个词缀。这个模式在词条页结束，便于人工对照。

```powershell
dotnet build tools/maa-probe/OcrProbe/OcrProbe.csproj
$ocr = 'tools/maa-probe/OcrProbe/bin/Debug/net10.0-windows10.0.19041.0/OcrProbe.dll'
& $probePython -X utf8 tools/maa-probe/live_smoke.py artifacts/maa-live-samples.json --modifier-ocr $ocr
```

试跑支持 16:9、16:10 全画幅，以及在较高客户区内上下居中的 16:9 画面。检测到上下黑边时优先按实际内容区映射。16:10 保留整帧，投资卡和居中结算面板按中心位置校正。若 DXGI 无法抓帧，可在 WPF 中勾选「前台兼容抓帧（FramePool · 测试版）」，也可在命令行指定 `--frame-pool`，继续使用前台输入和窗口检查。实际 Windows 远程桌面会话仍待验收。

### 投资目标与刷新

指定一个或多个词库内的投资环境，从货币战争首页或投资页启动。首批命中即停。首批三张都确认读到、没有命中且剩余一次时，才点击刷新。刷新前会复读三张卡和次数，刷新后确认次数归零，再按原目标判断。未指定轮数时，`matched`、`miss` 和 `unknown` 都停在投资页。

带 `--rounds 2` 时，只有 `miss` 才会触发结算重开。流程使用 OCR 识别的卡名，跳过页面配置中列出的特殊投资，再优先选带未解锁书本角标的普通卡。多张符合时从左到右选，读不到角标时按同一顺序选择普通卡。选卡前复核卡名、优先选择和确认按钮状态。结算回到首页且未到轮数上限，才开始下一轮。

```powershell
& $probePython -X utf8 tools/maa-probe/live_smoke.py artifacts/maa-live-samples.json --investment-ocr $ocr --target-investment 青梅牛马 --target-investment 黄金时代
& $probePython -X utf8 tools/maa-probe/live_smoke.py artifacts/maa-live-samples.json --investment-ocr $ocr --target-investment 青梅牛马 --rounds 2
```

## 运行模式

### 前台开局筛选

从货币战争首页运行 `--opening-ocr`。默认用实时帧中的页面标题和按钮确认页面，与 WPF 的识别方式相同。需要对照原有探针时，可传入完整的本机参考帧清单。可重复指定 `--target-modifier`、`--exclude-modifier` 和 `--target-investment`。默认命中任意目标词缀即可，加上 `--require-all-modifiers` 后需要全部命中。任何排除项命中都淘汰本轮。只设词缀条件时，命中停在词条页。设置投资目标时，词缀条件通过后才检查投资，首批明确未命中且还有一次机会时刷新一次。

```powershell
& $probePython -X utf8 tools/maa-probe/live_smoke.py --opening-ocr $ocr --target-modifier 同步行动 --exclude-modifier 沉重脚步 --target-investment 青梅牛马 --rounds 2
```

明确未命中时走普通投资、退出结算、返回首页。目标词缀和排除项使用当前已采样的四槽词条布局，连续两次读全并一致后才判定。词条或投资结果不确定时停在当前页。默认尝试 1 轮，可用 `--rounds` 设置为 1 到 999。JSON 结果的 `opening.outcome` 为 `matched`、`unknown` 或 `miss`，日志保存每轮的 OCR 和动作。

前台模式是首版稳定模式的目标。先验证 `DXGI_DesktopDup_Window + Seize` 的点击、换页和重开。

后台模式（测试版）已提供 `probe.py --background`（`FramePool + Null` 抓帧，支持 `--frames` / `--interval-ms`）、`bg_input_probe.py`（失焦单步消息点击对比与光标偏移检查）以及 `live_smoke.py --opening-ocr ... --background`（`FramePool + SendMessageWithCursorPos` + 键盘 `Null`，默认点击前等待鼠标静止 `0.8s`，可通过 `--idle-seconds` 调整）。

2026-12-24 实机验证（星穹铁道失焦且 5 个采样点被 MuMu 模拟器遮挡）：`FramePool` 连续抓帧成功且不抢焦点；`SendMessage` / `PostMessage` 无法触发切页；`SendMessageWithCursorPos` 在 2 轮开局闭环中 19/19 次点击均确认换页，光标恢复偏移全部为 `[0, 0]` px。WPF 界面已接入「后台模式（测试版）」开关。
