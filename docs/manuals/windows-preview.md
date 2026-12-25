# 货币战争开局助手 · Windows 试用版

适用于 Windows x64 和《崩坏：星穹铁道》简体中文客户端的「货币战争 → 标准博弈」。

## 首次准备

1. 安装 [Microsoft .NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [Python 3.14 x64](https://www.python.org/downloads/windows/)。
2. 确认 Windows 已安装简体中文的「基本键入」语言功能，以启用简体中文 OCR。
3. 完整解压 ZIP，在包含 `CurrencyWars.App.exe` 和 `Maa` 文件夹的目录中打开 PowerShell，运行以下命令。若系统使用 `python` 命令，先确认它指向 Python 3.14 x64，再用 `python -m venv` 创建环境。

```powershell
$maaData = Join-Path $env:LOCALAPPDATA 'BetterCurrencyWars'
py -3.14 -m venv (Join-Path $maaData 'maa-probe-venv')
$maaPython = Join-Path $maaData 'maa-probe-venv/Scripts/python.exe'
& $maaPython -c "import platform, struct; print(platform.python_version(), struct.calcsize('P') * 8)"
& $maaPython -m pip install -r .\Maa\requirements.txt
& $maaPython -m pip check
```

## 开局与停止

打开游戏的货币战争首页，再启动 `CurrencyWars.App.exe`。选择至少一个目标词条、排除词条或目标投资，首次试跑建议将轮数设为 1，然后点「开始刷取」。命中时停在相应页面。想主动停止时点「停止（F8）」或按全局 **F8**。

前台默认使用 DXGI。需要兼容抓帧时可选择前台 FramePool。后台模式是测试版，允许窗口失焦和遮挡，游戏窗口必须保持可见且不可最小化。真实 Windows RDP 抓帧和运行中断开停页留到实际使用后复测。

侧栏「运行诊断」可复查点击、换页、停页原因和截图。原始文件保存在 `%LOCALAPPDATA%\BetterCurrencyWars\diagnostics`，截图可能含游戏 UID。

## 检查更新

从 0.2.1 起，侧栏「检查更新」查询[项目的 GitHub 正式 Release](https://github.com/winterinabluu/HSR_BetterCurrencyWars/releases)。确认后下载 Windows x64 ZIP，并按 GitHub 提供的 SHA-256 校验。新版安装在本机应用数据的 `BetterCurrencyWars\versions`，原文件、筛选和诊断保留。之后从支持更新的旧入口启动时会打开已选用的新版。排查时可从 PowerShell 对旧入口传入 `--skip-update-redirect`，单次直接打开旧版。
