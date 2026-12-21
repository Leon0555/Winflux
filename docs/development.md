[Winflux](../README.md) / 开发说明

# 开发说明

Winflux 的桌面窗口由 .NET 10 WPF 承载，界面使用 React、Astryx 和 WebView2。桌面端通过命名管道与本机 Windows 服务通信。服务负责配置、代理握手和连接记录，网络层使用 WinDivert 与 Windows 筛选平台（WFP）。

## 源码入口

| 目录 | 职责 |
| --- | --- |
| [`src/Winflux.Desktop/frontend`](../src/Winflux.Desktop/frontend) | React 页面、Astryx 组件与主题 |
| [`src/Winflux.Desktop/host`](../src/Winflux.Desktop/host) | Windows 窗口、WebView2、托盘与应用路径跟随 |
| [`src/Winflux.Desktop/Client`](../src/Winflux.Desktop/Client) | 桌面端复用的本机服务客户端 |
| `src/AppRoute.Contracts` | 桌面端与后台共享的协议 |
| [`src/AppRoute.Service/Routing`](../src/AppRoute.Service/Routing) | 请求处理、配置存储、线路切换和连接记录 |
| [`src/AppRoute.Service/Compatibility/V2`](../src/AppRoute.Service/Compatibility/V2) | 旧版通信接口的兼容实现 |
| [`integration/Winflux.Attributed`](../integration/Winflux.Attributed) | 连接归属识别、网络规则和 DNS 转发 |
| `integration/Winflux.Setup` | 依赖还原、打包与覆盖升级 |
| [`tests`](../tests) | 回归检查、预览数据与测试替身 |
| [`legacy/AppRoute.Desktop`](../legacy/AppRoute.Desktop) | 原 WPF 界面，仅用于兼容回归 |

### 网络层与历史驱动

安装包使用 WinDivert 2.2.2 的 `WinDivert64.sys` 和 `WinDivert.dll`。后台服务编入 [Winflux.Attributed](../integration/Winflux.Attributed)，通过 [ProtocolBlocks.cs](../integration/Winflux.Attributed/ProtocolBlocks.cs) 调用 Windows 自带的 WFP 管理接口设置过滤规则。

早期自研的 [AppRoute.Driver](../legacy/AppRoute.Driver) 已归档。构建当前版本无需 WDK。旧版安装识别和恢复检查仍保留对历史驱动路径的引用。

### 从一次操作看代码

以手动换线为例，页面通过 [ServiceEditor](../src/Winflux.Desktop/host/ServiceEditor.cs) 编辑草稿。用户点击「应用」后，[RoutingClient](../src/Winflux.Desktop/Client/RoutingClient.cs) 向 [RoutingBroker](../src/AppRoute.Service/Routing/RoutingBroker.cs) 提交变更。后台核实生效状态，新连接使用新线路，原有连接继续使用建立时的线路。

`AppRoute` 是工程标识。已有安装使用的服务名、管道名、安装路径、命令行参数和配置格式保留原值。部分协议和字段因此仍含 `Experimental` 或 `Daily`。修改这些名称前需单独评估旧版读写和覆盖升级。

WinDivert 地址结构由 [WinDivertAddress](../integration/Winflux.Attributed/WinDivertAddress.cs) 统一解释。更新原生依赖时，对照上游头文件和[独立样本](../tests/AppRoute.Service.Tests/WinDivertAddressChecks.cs)检查字段宽度、字节序和标志位。

## 预览界面

在 Windows 11 x64 上准备 Node.js 和 pnpm。以下命令从源码根目录执行，使用 PowerShell 7。

```powershell
Set-Location .\src\Winflux.Desktop\frontend
pnpm.cmd install --frozen-lockfile --ignore-scripts
pnpm.cmd run dev
```

打开终端显示的本地地址。浏览器预览使用示例数据，适合检查页面和交互。Windows 窗口、托盘、后台服务和真实网络行为需要在相应环境中验证。

## 回归检查

[Routing CI](https://github.com/Leon0555/Winflux/actions/workflows/routing.yml) 在推送到 `main`、向 `main` 提交拉取请求或手动触发时，在 Windows 上运行下方同一条命令。检查使用 [global.json](../global.json) 指定的 SDK。工作流不安装驱动、不接管网络、不发布安装包。

在 Windows 11 x64 上准备好 .NET 10 SDK，使用 PowerShell 7 从仓库根目录运行。

```powershell
.\tests\Check-Routing.ps1
```

脚本构建测试项目，依次验证配置、认证、启停、在线应用、路径跟随、连接记录及 WinDivert 数据布局。它会使用临时数据库和本机回环连接，无需安装服务、加载驱动或提供代理账号。首次构建需要还原依赖。已为该测试项目还原依赖时可加 `-NoRestore`。

[桌面检查](../tests/Winflux.Desktop)需要 Node.js 能加载 Playwright，并且已安装 Microsoft Edge。先按上面的步骤安装前端依赖，再从仓库根目录执行。

```powershell
pnpm.cmd --dir src/Winflux.Desktop/frontend run build
pnpm.cmd --dir src/Winflux.Desktop/frontend run build:installed
node tests/Winflux.Desktop/ui.cjs
node tests/Winflux.Desktop/service-control.cjs --installed
node tests/Winflux.Desktop/service-editor.cjs --installed
node tests/Winflux.Desktop/service-view.cjs --installed
```

`ui.cjs` 使用预览数据。后三个脚本加载安装版网页资源，模拟后台响应，核对交互和状态显示。真实代理行为需要在隔离环境中另行验证。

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
