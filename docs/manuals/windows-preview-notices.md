# Windows 试用版第三方组件

0.2.2 和 0.3.0 试用包沿用 0.2.1 的 Windows SDK 组件版本。使用前请阅读下列组件说明和许可条款。

- `Microsoft.Windows.SDK.NET.dll` 与 `WinRT.Runtime.dll` 随版本 0.2.1 从 [Microsoft.Windows.SDK.NET.Ref 10.0.19041.57](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref/10.0.19041.57) 的 `lib/net8.0` 原样复制。微软的 [REDIST 清单](https://learn.microsoft.com/en-us/legal/windows-sdk/redist#microsoftwindowssdknetref) 列出这两项，并允许在需要调用 WinRT API 的应用中随包分发。适用的 [Microsoft Windows SDK 许可](https://aka.ms/WinSDKLicenseURL) 对分发还有原样提供、版权声明、分发者与外部用户同意相应条款等要求。
- 本机 0.2.0 试用包使用 10.0.19041.26，该包把两个程序集放在 `lib` 根目录。0.2.1 使用与当前清单路径一致的包版本。对外发布时须在下载流程中提供随包组件条款并落实外部使用者同意。
- Python 依赖由使用者通过 `Maa/requirements.txt` 安装。上游信息见 [MaaFramework](https://github.com/MaaXYZ/MaaFramework)、[MaaAgentBinary](https://github.com/MaaXYZ/MaaAgentBinary)、[NumPy](https://numpy.org/)、[Pillow](https://python-pillow.org/) 和 [StrEnum](https://github.com/irgeek/StrEnum)。
- .NET Desktop Runtime 与 Python 作为外部运行依赖单独安装。词条文字的来源和流程参考项目见包内项目说明。
