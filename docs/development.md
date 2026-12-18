[Winflux](../README.md) / 开发说明

# 开发说明

Winflux 的桌面窗口由 .NET 10 WPF 承载，界面使用 React、Astryx 和 WebView2。桌面端通过命名管道与本机 Windows 服务通信。服务负责配置、代理握手和连接记录，网络层使用 WinDivert 与 Windows 筛选平台（WFP）。

## 源码入口

| 目录 | 职责 |
| --- | --- |
| `experiments/Winflux.Astryx/frontend` | 当前桌面界面与组件 |
| `experiments/Winflux.Astryx/host` | Windows 窗口、WebView2 与托盘 |
| `src/AppRoute.Contracts` | 桌面端与后台共享的协议 |
| `src/AppRoute.Service` | 后台服务与配置存储 |
| `integration/Winflux.Attributed` | 连接归属识别与网络规则 |
| `integration/Winflux.Setup` | 依赖还原、打包与覆盖升级 |

源码中的 `AppRoute` 是工程标识。当前安装版的界面入口位于 `Winflux.Astryx`。

## 预览界面

在 Windows 11 x64 上准备 Node.js 和 pnpm。以下命令从源码根目录执行，使用 PowerShell 7。

```powershell
Set-Location .\experiments\Winflux.Astryx\frontend
pnpm.cmd install --frozen-lockfile --ignore-scripts
pnpm.cmd run dev
```

打开终端显示的本地地址。浏览器预览使用示例数据，适合检查页面和交互。Windows 窗口、托盘、后台服务和真实网络行为需要在相应环境中验证。

## 构建安装包

使用 `global.json` 指定的 .NET SDK 10.0.404。构建还依赖以下本地输入，源码目录不随附这些二进制文件。

| 位置 | 所需文件 |
| --- | --- |
| `.tools/WinDivert/2.2.2/x64/` | `WinDivert.dll`、`WinDivert64.sys`、`WinDivert-LICENSE.txt` |

从 [WinDivert 2.2.2 官方发布页](https://github.com/basil00/WinDivert/releases/tag/v2.2.2) 获取 `WinDivert-2.2.2-A.zip`。将其中 `x64` 目录的两个二进制文件放到上表目录，把压缩包根目录的 `LICENSE` 复制为 `WinDivert-LICENSE.txt`。文件必须与 [Payload.txt](../integration/Winflux.Setup/Payload.txt) 一致。

轻量安装器不打包 .NET 运行时。构建前请准备好 SDK，并保留依赖校验。在源码根目录执行以下命令。

```powershell
.\integration\Winflux.Setup\Restore.ps1
.\integration\Winflux.Setup\Build.ps1
```

构建脚本会检查安装包并在 `artifacts/winflux-setup-<构建号>/<构建目录>/` 中生成 `WinfluxSetup.exe`。安装包自检不覆盖真实代理连接。涉及驱动、网络接管或异常恢复的验证请使用可还原的隔离环境。

## 提交反馈

请在 [Issues](https://github.com/Leon0555/Winflux/issues) 中提供版本、最短复现步骤、期望结果和实际现象。涉及代理时，请注明协议及是否启用认证，省略地址、账号、密码、令牌和其他敏感信息。

## 许可

Winflux 自有源码采用 [MPL 2.0](../LICENSE)，另有标明的文件及第三方组件以各自许可为准。安装包内的第三方声明见 `Notices.txt` 和 `WinDivert-LICENSE.txt`。WinDivert 使用未修改的上游文件，可获取[对应源码和构建脚本](https://github.com/basil00/WinDivert/tree/1789526ecfb9ff5397c94f9f54c1a3dc2fb60440)。

Copyright (c) 2026 AppRoute contributors

This Source Code Form is subject to the terms of the Mozilla Public
License, v. 2.0. If a copy of the MPL was not distributed with this
file, You can obtain one at https://mozilla.org/MPL/2.0/.
