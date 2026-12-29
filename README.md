# 货币战争开局助手

Windows 桌面工具，适用于《崩坏：星穹铁道》简体中文客户端的「货币战争 → 标准博弈」。程序在前台读取游戏画面，通过 Windows 简体中文 OCR 识别页面，并用鼠标推进开局。

## 使用

0.3.0 在每次 WPF 刷取期间复用一个简中 OCR 进程。运行结束时可在最近动作查看总耗时、OCR 次数及耗时、保存的诊断帧数。命令行单图诊断继续可用。

0.2.2 起，难度页需要同时看到「入画奇航」和「开始对局」。后台复核期间如果检测到鼠标活动，会重新等待和识别。程序在确认投资前检查卡名和唯一选中边框，遇到画面过期、窗口移动或选中位置不一致会停下。超过四项的「全部命中」会先提示确认。截图诊断会激活游戏窗口。

1. 打开货币战争首页，确认可以看到「开始货币战争」。实机验收使用 1600×900 客户区，游戏窗口需完整放在同一块屏幕内。
2. 展开目标词条、排除词条或目标投资环境的下拉框，搜索并勾选至少一个目标或排除项。
3. 点击「开始刷开局」。工具会尝试激活游戏。游戏失焦、窗口位置变化或页面无法确认时会停止。点击「停止」或按 **F8** 可以停在当前进度。

目标词条默认任意一项命中，可以改为全部命中。排除词条命中任意一项即淘汰本轮。填写投资环境后，词条条件和投资目标都满足才算命中。投资按卡片上的完整名称识别，命中时停在选择页，保留给你选卡。只筛词条时，命中就停在词条页。

首批投资明确未命中且还有一次刷新机会时，工具刷新一次再检查。整轮未命中时会选择普通投资，从备战页退出结算，再回到首页。任一投资卡无法确认时，工具会提示识别不确定并停在投资页。识别超时或达到轮数上限都会停止。

### 首次准备

需要 Windows 简体中文 OCR 和 Python 3.14 x64。在 PowerShell 中创建本机环境，再安装程序旁 `Maa` 目录中的依赖。源码运行可继续使用 [探针运行说明](tools/maa-probe/README.md) 中的仓库 `artifacts` 环境。

```powershell
$maaData = Join-Path $env:LOCALAPPDATA 'BetterCurrencyWars'
python -m venv (Join-Path $maaData 'maa-probe-venv')
& (Join-Path $maaData 'maa-probe-venv/Scripts/python.exe') -m pip install -r Maa/requirements.txt
```

## 词条库

下拉框可以离线使用。展开「词条库」可开启启动时自动同步，也可以点「立即同步」从本项目 GitHub 仓库拉取更新。内置词条库第 2 版采自米游社「开拓者笔记」的[投资环境](https://bbs.mihoyo.com/sr/wiki/channel/map/209/239?bbs_presentation_style=no_header)和[词缀](https://bbs.mihoyo.com/sr/wiki/channel/map/209/245?bbs_presentation_style=no_header)频道，取数日期为 2026-12-22。第 3 版根据本机录帧补录「仙舟舰队邀请」，并在 [B 站 Wiki](https://wiki.biligame.com/sr/%E4%BB%99%E8%88%9F%E8%88%B0%E9%98%9F%E9%82%80%E8%AF%B7) 核对名称。遇到资料站尚未收录的名称，可以在对应分类里添加并保存。手动补充和已选词条会在同步后保留。

## 诊断和适配

「截图诊断」读取一次游戏画面并保存本机截图、识别文字和文字位置。「打开诊断目录」可查看文件。诊断目录在 `%LocalAppData%\BetterCurrencyWars\diagnostics`，MaaFramework 运行按次保存到独立子目录。

MaaFramework 用实时画面识别页面标题和按钮，连续两帧确认后才推进。正常运行无需配置参考帧清单。结算选卡时按 [opening.zh-CN.json](src/CurrencyWars.App/Profiles/opening.zh-CN.json) 跳过特殊投资。

运行依赖 Windows 的简体中文光学字符识别组件。工具会在启动刷取或截图诊断时检查是否可用。

## 开发

需要 .NET 10 SDK。以下命令在项目根目录运行。

```powershell
dotnet build
dotnet test
dotnet run --project src/CurrencyWars.App
```

`CurrencyWars.App` 负责 WPF 界面、运行控制和 Windows OCR。前台刷取复用 `tools/maa-probe/live_smoke.py` 的 MaaFramework 流程。测试使用模拟页面验证流程，页面配置仍需用实际游戏画面校准。

参考项目为 [Better-HSR-Currency-Wars](https://github.com/439awsl-hue/Better-HSR-Currency-Wars)。本项目参考了它的开局顺序、页面文字和相对坐标，流程与界面均为独立实现。
