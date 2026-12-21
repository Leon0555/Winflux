<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/winflux-dark.png">
    <img src="docs/images/winflux-light.png" width="100%" alt="Winflux">
  </picture>
</h1>

<p align="center">
  <strong>让不同应用同时使用不同代理</strong><br>
  Windows 11 x64 &nbsp;·&nbsp; 1.0.0 &nbsp;·&nbsp; <a href="LICENSE">MPL 2.0</a>
</p>

<p align="center">
  <a href="https://github.com/Leon0555/Winflux/actions/workflows/routing.yml"><img src="https://github.com/Leon0555/Winflux/actions/workflows/routing.yml/badge.svg?branch=main" alt="Routing CI"></a>
</p>

<p align="center">
  <a href="https://github.com/Leon0555/Winflux/releases/download/v1.0.0/Winflux-1.0.0-win11-x64-setup.exe"><strong>下载安装包</strong></a> &nbsp;·&nbsp;
  <a href="CHANGELOG.md">更新日志</a> &nbsp;·&nbsp;
  <a href="#快速开始">快速开始</a> &nbsp;·&nbsp;
  <a href="docs/screenshots.md">界面预览</a> &nbsp;·&nbsp;
  <a href="#代理范围">代理范围</a> &nbsp;·&nbsp;
  <a href="docs/guide.md">使用指南</a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/overview-dark.png">
  <img src="docs/images/overview-light.png" width="100%" alt="Winflux 概览示例。Microsoft Edge 走办公代理，Firefox 走测试代理，Windows Terminal 直连。">
</picture>

<p align="center"><sub>示例配置 · Edge 走办公代理，Firefox 走测试代理，终端直连。</sub></p>

## 快速开始

只给需要的应用添加规则，其他应用照常联网。Winflux 不改系统代理，不使用 TUN，也不解密 HTTPS。

**[下载 Windows 11 x64 轻量安装包](https://github.com/Leon0555/Winflux/releases/download/v1.0.0/Winflux-1.0.0-win11-x64-setup.exe)** · [版本说明与 SHA-256](https://github.com/Leon0555/Winflux/releases/tag/v1.0.0) · [安装与升级](docs/guide.md#安装与覆盖升级)

安装器尚未签名。请自备代理服务。缺少 [.NET 10 桌面运行时（x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 时，安装器会引导你前往微软官网下载。

1. **添加代理**　填写 HTTP、HTTPS 或 SOCKS5 代理信息。首次添加时确认代理范围，保存后点「测试」。
2. **选择线路**　在「规则 → 添加应用」中搜索应用或拖入 `.exe`、`.lnk` 文件，为应用选择线路。
3. **启动代理**　在「概览」点击电源按钮。显示「代理已启动」后，再打开目标应用。
4. **核对连接**　在「连接」核对线路。握手成功只表示代理已接受连接，请回到应用验证登录或访问。

### 应用升级后，规则自动跟随

Windows 打包应用升级换了路径，或应用启动了新的后台助手，只要能确认归属，Winflux 就会自动沿用原线路。规则生效后，同一批变化只提醒一次。你也可以在「规则」里给助手单独选线。[了解自动跟随的范围](docs/guide.md#应用和路径)

### 运行中换线

假设 Edge 正通过「办公代理」下载文件。在「规则」里把 Edge 切到「测试代理」，点击「应用」。确认生效后，**当前下载连接继续走办公代理，Edge 的新连接走测试代理**。Firefox 的线路不变。

代理未启动时，更改会自动保存。关闭窗口不会停止代理。需要停止时，请在「概览」或托盘菜单操作。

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

## 开发与许可

[开发说明](docs/development.md) · [反馈问题](https://github.com/Leon0555/Winflux/issues)

Winflux 自有源码采用 [MPL 2.0](LICENSE)，另有标明的文件和第三方组件遵循各自的许可。

Copyright (c) 2026 AppRoute contributors
