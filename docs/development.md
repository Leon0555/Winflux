[Winflux](../README.md) / 开发说明

# 开发说明

Winflux 2.0 的窗口由 Electron 承载，页面使用 React、Serein 和 Astryx。常驻的 .NET 10 客户端管理托盘和应用识别，通过受限的本机会话与窗口通信，并沿用原有的命名管道访问 Windows 服务。服务负责配置、代理握手和连接记录，网络层使用 WinDivert 与 Windows 筛选平台（WFP）。

## 源码入口

| 目录 | 职责 |
| --- | --- |
| [`src/Winflux.Desktop/frontend`](../src/Winflux.Desktop/frontend) | React 页面、[Serein 组件](../src/Winflux.Desktop/frontend/vendor/README.md)、Astryx 控件与主题 |
| [`frontend/electron`](../src/Winflux.Desktop/frontend/electron) | 窗口、预加载接口、临时会话与旧版外观偏好迁移 |
| [`src/Winflux.Desktop/host`](../src/Winflux.Desktop/host) | 托盘、窗口进程管理、应用发现与路径跟随 |
| [`src/Winflux.Desktop/Client`](../src/Winflux.Desktop/Client) | 桌面端复用的本机服务客户端 |
| `src/AppRoute.Contracts` | 桌面端与后台共享的协议 |
| [`src/AppRoute.Service/Routing`](../src/AppRoute.Service/Routing) | 请求处理、配置存储、线路切换和连接记录 |
| [`src/AppRoute.Service/Compatibility/V2`](../src/AppRoute.Service/Compatibility/V2) | 旧版通信接口的兼容实现 |
| [`integration/Winflux.Attributed`](../integration/Winflux.Attributed) | 连接归属识别、网络规则和 DNS 转发 |
| [`integration/Winflux.Setup`](../integration/Winflux.Setup) | 依赖还原、打包与覆盖升级 |
| [`tests`](../tests) | 回归检查、预览数据与测试替身 |
| [`legacy/AppRoute.Desktop`](../legacy/AppRoute.Desktop) | 原 WPF 界面，仅用于兼容回归 |

### 网络层与历史驱动

安装包使用 WinDivert 2.2.2 的 `WinDivert64.sys` 和 `WinDivert.dll`。后台服务编入 [Winflux.Attributed](../integration/Winflux.Attributed)，通过 [ProtocolBlocks.cs](../integration/Winflux.Attributed/ProtocolBlocks.cs) 调用 Windows 自带的 WFP 管理接口设置过滤规则。

早期自研的 [AppRoute.Driver](../legacy/AppRoute.Driver) 已归档。构建当前版本无需 WDK。旧版安装识别和恢复检查仍保留对历史驱动路径的引用。

### 从一次操作看代码

以手动换线为例，页面通过 [ServiceEditor](../src/Winflux.Desktop/host/ServiceEditor.cs) 编辑草稿。用户点击「应用」后，[RoutingClient](../src/Winflux.Desktop/Client/RoutingClient.cs) 向 [RoutingBroker](../src/AppRoute.Service/Routing/RoutingBroker.cs) 提交变更。后台核实生效状态，新连接使用新线路，原有连接继续使用建立时的线路。

安装目录下的 `Winflux.exe` 是桌面入口，负责托盘和窗口生命周期。`UI\Winflux.UI.exe` 只供它启动。旧版入口为 `AppRoute.Desktop.exe`，升级时按受信清单识别并迁移原快捷方式。

`AppRoute` 是工程标识。客户端仍加载 `AppRoute.Desktop.dll`，服务名、管道名、命令行参数和配置格式保持兼容。部分协议和字段因此仍含 `Experimental` 或 `Daily`。

WinDivert 地址结构由 [WinDivertAddress](../integration/Winflux.Attributed/WinDivertAddress.cs) 统一解释。更新原生依赖时，对照上游头文件和[独立样本](../tests/AppRoute.Service.Tests/WinDivertAddressChecks.cs)检查字段宽度、字节序和标志位。

## 界面开发

在 Windows 11 x64 上准备 Node.js 22.12 或更高版本和 pnpm 11.25.0。以下命令从源码根目录执行，使用 PowerShell 7。

```powershell
Set-Location .\src\Winflux.Desktop\frontend
pnpm.cmd install --frozen-lockfile --ignore-scripts
pnpm.cmd run dev
```

浏览器只提供页面开发环境。产品构建不带示例数据。需要交互数据时，运行下方使用模拟后台的桌面检查。直接双击 `Winflux.UI.exe` 缺少客户端创建的本次会话，安装后请从 Winflux 快捷方式进入。

窗口没有待处理编辑时，关闭窗口会释放 Electron。托盘和应用跟随继续运行。存在未确认的编辑或操作时，窗口保留在后台，重新打开后可以继续处理。

## 回归检查

[Routing CI](https://github.com/Leon0555/Winflux/actions/workflows/routing.yml) 在推送到 `main`、向 `main` 提交拉取请求或手动触发时，在 Windows 上运行下方同一条命令。检查使用 [global.json](../global.json) 指定的 SDK。工作流不安装驱动、不接管网络、不发布安装包。

在 Windows 11 x64 上准备好 .NET 10 SDK，使用 PowerShell 7 从仓库根目录运行。

```powershell
.\tests\Check-Routing.ps1
```

脚本构建测试项目，依次验证配置、认证、启停、在线应用、路径跟随、连接记录及 WinDivert 数据布局。它会使用临时数据库和本机回环连接，无需安装服务、加载驱动或提供代理账号。首次构建需要还原依赖。已为该测试项目还原依赖时可加 `-NoRestore`。

以下本地检查分别验证窗口消息、托盘状态和安装包的升级校验。它们只需要 Node.js、.NET SDK 和 Windows 自带的 .NET Framework，运行时不会启动已安装的 Winflux。

```powershell
node --test src/Winflux.Desktop/frontend/tools/protocol.test.cjs
dotnet run --project tests/Winflux.Desktop/WindowBridge -c Release
.\tests\Winflux.Setup\Check-UiPayload.ps1
```

[桌面交互检查](../tests/Winflux.Desktop)还需要 Microsoft Edge 和 Playwright。先按上面的步骤安装前端依赖。如果 Node.js 无法直接加载 Playwright，可在仓库根目录把测试依赖安装到单独的目录。

```powershell
npm.cmd install --prefix .tools/desktop-checks --no-save --no-package-lock playwright@1.62.1
$env:NODE_PATH = (Resolve-Path .tools/desktop-checks/node_modules).Path
```

在同一个 PowerShell 窗口，从仓库根目录执行下列命令。

```powershell
pnpm.cmd --dir src/Winflux.Desktop/frontend run build:installed
node tests/Winflux.Desktop/ui.cjs
node tests/Winflux.Desktop/service-control.cjs
node tests/Winflux.Desktop/service-editor.cjs
node tests/Winflux.Desktop/service-view.cjs
node tests/Winflux.Desktop/session.cjs
pnpm.cmd --dir src/Winflux.Desktop/frontend run test:electron
.\tests\Winflux.Setup\Check-UiPayload.ps1 -InstalledAssets
```

页面检查载入编译后的网页，用模拟后台验证交互和错误状态。`test:electron` 启动隔离窗口，检查资源释放、外观迁移、缩放和启停时的概览波形。安装器检查覆盖多层文件清单和旧版兼容性。真实代理连接请在可恢复的测试机上验证。

## 构建安装包

使用 `global.json` 指定的 .NET SDK 10.0.404。构建还依赖以下本地输入，源码目录不随附这些二进制文件。

| 位置 | 所需文件 |
| --- | --- |
| `.tools/WinDivert/2.2.2/x64/` | `WinDivert.dll`、`WinDivert64.sys`、`WinDivert-LICENSE.txt` |

从 [WinDivert 2.2.2 官方发布页](https://github.com/basil00/WinDivert/releases/tag/v2.2.2) 获取 `WinDivert-2.2.2-A.zip`。将其中 `x64` 目录的两个二进制文件放到上表目录，把压缩包根目录的 `LICENSE` 复制为 `WinDivert-LICENSE.txt`。文件必须与 [Payload.txt](../integration/Winflux.Setup/Payload.txt) 一致。

安装器包含 Electron，不打包 .NET 运行时。构建前请准备好上述 SDK、Node.js 和 pnpm，并保留依赖校验。在源码根目录执行以下命令。

```powershell
.\integration\Winflux.Setup\Restore.ps1
.\integration\Winflux.Setup\Build.ps1
```

桌面版本来自 `integration/Winflux.Setup/Release.txt` 和 `Version.txt`。前者决定产品版本，后者标识单次构建。产品版本会写进桌面启动程序，变更时需核对并更新 `Payload.txt` 中对应的文件摘要。首次构建还会获取锁定版本的 Electron 运行时。

构建脚本会检查安装包并在 `artifacts/winflux-setup-<构建号>/<构建目录>/` 中生成 `WinfluxSetup.exe`。安装包自检不覆盖真实代理连接。涉及驱动、网络接管或异常恢复的验证请使用可还原的隔离环境。

### 安装和升级校验

只分发 `WinfluxSetup.exe`。其中的 `UI.zip` 用 ZIP 记录文件名，每个条目包含 Windows LZMS 压缩的数据块。构建和安装共用 [UiCompression.cs](../integration/Winflux.Setup/UiCompression.cs)。安装器先校验整包资源，再按清单写入并核对每个文件。Chromium 随包保留简体中文和美式英语资源，安装器仍能识别旧版的完整语言目录。

从构建 `2026.12.24.12` 起，卸载缓存只保存独立的 `Uninstall.exe`，内含两份校验清单。为下一个版本登记覆盖升级来源时，使用本次交付的 `build.json` 中的 **Manifest 和 Maintenance**。旧构建使用 Manifest 和 Sha256。保留原始产物摘要，重新编译可能改变文件哈希。

## 提交反馈

请在 [Issues](https://github.com/Leon0555/Winflux/issues) 中提供版本、最短复现步骤、期望结果和实际现象。涉及代理时，请注明协议及是否启用认证，省略地址、账号、密码、令牌和其他敏感信息。

## 许可

Winflux 自有源码采用 [MPL 2.0](../LICENSE)，另有标明的文件及第三方组件以各自许可为准。安装包内的第三方声明见 `Notices.txt`、`WinDivert-LICENSE.txt` 及 `UI` 下的 `LICENSE`、`LICENSES.chromium.html`、`THIRD-PARTY.md` 和 `SEREIN-*.md`。WinDivert 使用未修改的上游文件，可获取[对应源码和构建脚本](https://github.com/basil00/WinDivert/tree/1789526ecfb9ff5397c94f9f54c1a3dc2fb60440)。

Copyright (c) 2026 AppRoute contributors

This Source Code Form is subject to the terms of the Mozilla Public
License, v. 2.0. If a copy of the MPL was not distributed with this
file, You can obtain one at https://mozilla.org/MPL/2.0/.
