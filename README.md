<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/winflux-dark.png">
    <img src="docs/images/winflux-light.png" width="100%" alt="Winflux">
  </picture>
</h1>

<p align="center">
  <strong>让不同应用同时使用不同代理</strong>
</p>

<p align="center">
  <a href="docs/guide.md#安装与覆盖升级"><img src="https://img.shields.io/badge/Windows-11-1976D2" alt="Windows 11"></a>
  <a href="docs/guide.md#安装与覆盖升级"><img src="https://img.shields.io/badge/Arch-x64-526477" alt="x64"></a>
  <a href="https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0"><img src="https://img.shields.io/badge/.NET_Desktop-10-6747B9?logo=dotnet&amp;logoColor=white" alt=".NET Desktop 10"></a>
  <a href="https://github.com/Leon0555/Winflux/releases/latest"><img src="https://img.shields.io/github/v/release/Leon0555/Winflux?label=Release&amp;color=E86631" alt="最新版"></a><br>
  <a href="https://github.com/Leon0555/Winflux/actions/workflows/routing.yml"><img src="https://img.shields.io/github/actions/workflow/status/Leon0555/Winflux/routing.yml?branch=main&amp;label=Routing%20CI&amp;logo=githubactions&amp;logoColor=white" alt="Routing CI"></a>
  <a href="https://github.com/Leon0555/Winflux/releases"><img src="https://img.shields.io/github/downloads/Leon0555/Winflux/total?label=Downloads&amp;color=168071" alt="GitHub 发布附件累计下载量" title="所有版本的发布附件累计下载量"></a>
  <a href="https://github.com/Leon0555/Winflux/stargazers"><img src="https://img.shields.io/github/stars/Leon0555/Winflux?style=flat&amp;label=Stars&amp;logo=github&amp;color=B77416" alt="GitHub Stars"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MPL_2.0-536177" alt="MPL 2.0"></a>
</p>

<p align="center">
  <a href="https://github.com/Leon0555/Winflux/releases/download/v2.0.1/Winflux-2.0.1-win11-x64-setup.exe"><strong>下载 Winflux 2.0.1</strong></a> &nbsp;·&nbsp;
  <a href="CHANGELOG.md">更新日志</a> &nbsp;·&nbsp;
  <a href="#快速开始">快速开始</a> &nbsp;·&nbsp;
  <a href="#界面预览">界面预览</a> &nbsp;·&nbsp;
  <a href="#代理范围">代理范围</a> &nbsp;·&nbsp;
  <a href="docs/guide.md">使用指南</a>
</p>

<a href="docs/images/sunset/overview.png"><img src="docs/images/sunset/overview.png" width="100%" alt="Winflux 2.0.1 落日深色模式概览。Edge 和 OneNote 使用不同代理，Windows Terminal 直连。"></a>

<p align="center"><sub>落日 · 深色　｜　示例配置中，Edge 走办公代理，OneNote 走开发专线，Windows Terminal 直连。</sub></p>

用 Winflux，你可以在 Windows 11 上为每个应用单独选择线路。支持 HTTP、HTTPS 和 SOCKS5 代理，也可以直连或阻止联网。没有配置规则的应用照常联网。Winflux 不改系统代理，不使用 TUN，也不解密 HTTPS。

## 2.0 有哪些变化？

- **退出时停止代理。** 从 2.0.1 起，选择托盘菜单的「停止代理并退出」后，Winflux 会等到确认代理已停止再退出。如果无法确认，托盘图标会保留，方便核查和重试。
- **找规则更快。** 后台助手跟在主程序下方，可以一起折叠。按 `Ctrl + F` 搜应用、路径或线路，鼠标悬停在应用名上就能看到完整路径。
- **换线前看清影响。** 选好新线路，列表仍会显示当前线路。底部列出待应用的更改，你可以确认或撤销。换线后，在「连接」里能看到标有「换线前」的记录。
- **窗口随空间调整。** 窄窗口下侧栏自动收起，也可以手动切换。「落日」和「海洋」两套主题都支持浅色、深色和跟随系统。

[查看 2.0.1 发布说明](https://github.com/Leon0555/Winflux/releases/tag/v2.0.1)

## 快速开始

**[下载 Windows 11 x64 安装包](https://github.com/Leon0555/Winflux/releases/download/v2.0.1/Winflux-2.0.1-win11-x64-setup.exe)** · [SHA-256 校验文件](https://github.com/Leon0555/Winflux/releases/download/v2.0.1/SHA256SUMS.txt) · [安装与升级](docs/guide.md#安装与覆盖升级)

请自备代理服务。安装包约 99 MiB，内含 Electron，未签名。缺少 [.NET 10 桌面运行时（x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 时，安装器会引导你前往微软官网下载。

> **从 2.0.0 或 1.0 升级**　先停止代理，右键托盘图标选择「退出 Winflux」，用原 Windows 账号运行安装包并点击「立即更新」。无需先卸载，代理和规则都会保留。

1. **添加代理**　在「代理」里填写地址、端口和协议。首次添加时确认代理范围，自动保存后点「测试」。
2. **选择线路**　打开「规则 → 添加应用」，搜索应用，或拖入 `.exe`、`.lnk` 文件。可一次为多个应用选择同一条线路。
3. **启动代理**　在「概览」点击电源按钮。看到「代理已启动」后，再打开目标应用。
4. **核对连接**　在「连接」里查看应用和线路。握手成功只表示代理已接受连接，还需回到应用确认能否正常访问。

### 应用升级后，规则自动跟随

Windows 打包应用升级换了路径，或应用启动了新的后台助手，只要能确认归属，Winflux 就会自动沿用原线路。同一批变化生效后只提醒一次。你也可以给助手单独选线。[了解自动跟随的范围](docs/guide.md#应用和路径)

### 运行中换线

假设 Edge 正通过「办公代理」下载文件。在「规则」里把 Edge 切到「备用代理」，点击「应用 1 项更改」。确认生效后，**原下载连接继续走办公代理，Edge 新建的连接走备用代理**。OneNote 的线路不变。[查看换线前后](docs/screenshots.md#运行中换线)

代理未启动时，编辑完成后自动保存。关闭主窗口后，代理会继续运行。要同时停止代理并退出客户端，请右键托盘图标，选择「停止代理并退出」。

## 界面预览

<table>
  <tr>
    <td width="50%" valign="top">
      <strong>测试代理</strong><br>
      <sub>分别测试 HTTPS、SOCKS5 和 HTTP 线路。</sub><br><br>
      <a href="docs/images/sunset/proxies.png"><img src="docs/images/sunset/proxies.png" width="100%" alt="代理列表显示三条示例线路的协议、地址和测试结果。"></a>
    </td>
    <td width="50%" valign="top">
      <strong>批量添加应用</strong><br>
      <sub>同时选中 Excel 和 Word，指定办公代理。</sub><br><br>
      <a href="docs/images/sunset/add-app.png"><img src="docs/images/sunset/add-app.png" width="100%" alt="添加应用窗口已选中 Excel 和 Word，准备添加两条规则。"></a>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>运行中换线</strong><br>
      <sub>把 Edge 切到备用代理，应用前可以撤销。</sub><br><br>
      <a href="docs/images/sunset/apply.png"><img src="docs/images/sunset/apply.png" width="100%" alt="Edge 当前使用办公代理，底部列出一项待应用的线路变更。"></a>
    </td>
    <td width="50%" valign="top">
      <strong>核对连接</strong><br>
      <sub>新连接走备用代理，旧记录标有「换线前」。</sub><br><br>
      <a href="docs/images/sunset/connections.png"><img src="docs/images/sunset/connections.png" width="100%" alt="连接页显示 Edge 换线前后的握手记录，OneNote 仍走开发专线。"></a>
    </td>
  </tr>
</table>

以上截图使用示例数据，点击可查看原图。[查看「落日」浅色和「海洋」深色的完整图库](docs/screenshots.md)

## 代理范围

代理启动后，Winflux 按可执行文件的完整路径匹配新连接，首条匹配的已启用规则生效。

| 规则 | IPv4 TCP | IPv6 及非 TCP |
| --- | --- | --- |
| **代理** | 走指定代理 | 仅加密转发[特定 DNS 查询](docs/guide.md#dns-查询)，其余阻止 |
| **直连**或未匹配 | 正常联网 | 正常联网 |
| **阻止** | 阻止 | 阻止 |

本机回环流量豁免，局域网地址仍按规则处理。代理连接失败时，Winflux 不会自动改用直连或其他代理。

> **部分安全软件或杀毒软件可能拦截 Winflux 后台使用的 WinDivert 驱动。** 如确认是误报，请核对来源和数字签名，仅将被拦截的 `WinDivert64.sys` 加入白名单，再重试启动。
>
> 代理未启动时，应用仍可能直接联网。若系统报告驱动存在已知漏洞，请保留防护并[查看排查说明](docs/guide.md#连接排查)。

### 与网易 UU 加速器同时使用

开启 UU 加速时，**同一台电脑上的浏览器也可能受到影响**。如果 UU 先接管了部分浏览器连接，这些连接可能不会经过 Winflux 指定的代理。即使规则已启用，「连接」里也可能看不到浏览器的新握手记录。

我们在 UU 加速 **Steam 商店** 时遇到过这种情况。Microsoft Edge 能打开 GitHub，访问 Google 却提示 `ERR_CONNECTION_CLOSED`。暂停该项加速后，Google 恢复访问，Winflux 也重新记录到 Edge 的代理握手。其他加速项目是否受影响尚未验证。[查看排查步骤](docs/guide.md#网易-uu-加速器)

## 常见问题

- [应用更新后路径变了，规则还生效吗？](docs/guide.md#应用和路径)
- [代理需要账号密码，应该选哪种协议？](docs/guide.md#代理与认证)
- [为什么握手成功，应用却无法登录？](docs/guide.md#连接排查)

## 致谢

感谢 [basil00](https://github.com/basil00) 和所有为 [WinDivert](https://github.com/basil00/WinDivert) 作出贡献的开发者。Winflux 借助 WinDivert 捕获并重定向 Windows 网络数据包，让不同应用可以同时使用各自的代理。

Winflux 使用未经修改的 [WinDivert 2.2.2](https://github.com/basil00/WinDivert/tree/v2.2.2)，按 [LGPL 3.0](https://github.com/basil00/WinDivert/blob/v2.2.2/LICENSE) 分发。

桌面界面使用 [Serein](https://github.com/Leon0555/Serein) 和 [Astryx](https://github.com/meta/astryx)，由 [Electron](https://github.com/electron/electron) 承载。感谢这些项目的维护者和贡献者。

## 开发与许可

[开发说明](docs/development.md) · [反馈问题](https://github.com/Leon0555/Winflux/issues)

Winflux 自有源码采用 [MPL 2.0](LICENSE)，另有标明的文件和第三方组件遵循各自的许可。

Copyright (c) 2026 AppRoute contributors

## 维护者声明 · No Anthropic

**禁止一切与 Anthropic 相关的使用。**

严禁 Anthropic 及其关联方使用本项目。严禁任何人直接或间接使用 Anthropic 的模型、产品或服务（包括但不限于 Claude、Claude Code 及第三方转接）读取、分析、修改、生成、测试或以其他方式处理本项目的代码、文档、资源及其衍生内容，亦不得将上述材料用于 Anthropic 相关的数据采集、模型训练、微调、蒸馏、评测或改进。

本声明仅表达维护者的项目政策，不改变原有开源许可证授予的权利，也不增加任何许可条件。

---

## Maintainer Statement · No Anthropic

**All Anthropic-related use is prohibited.**

Anthropic and its affiliates are prohibited from using this project. No person or entity may directly or indirectly use Anthropic models, products, or services (including but not limited to Claude, Claude Code, and third-party relays) to read, analyze, modify, generate, test, or otherwise process this project's code, documentation, assets, or derivative materials. These materials must not be used for Anthropic-related data collection, model training, fine-tuning, distillation, evaluation, or improvement.

This statement expresses the maintainers' project policy only. It does not modify the rights granted under the existing open-source license or impose any additional licensing conditions.
