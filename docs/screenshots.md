[Winflux](../README.md) / 界面预览

# 界面预览

[概览](#概览) · [代理](#代理) · [添加应用](#添加应用) · [规则](#规则) · [运行中换线](#运行中换线) · [连接](#连接) · [窄窗口](#窄窗口) · [设置](#设置)

以下是 **Winflux 2.0.0** 的完整 Windows 桌面窗口。浅色使用「落日」，深色使用「海洋」。页面随 GitHub 的明暗模式切换，每张图也可单独打开。应用规则、代理和连接记录均为示例数据。

## 概览

启动代理，查看常用应用的线路和最近的握手记录。点击应用卡片，直接跳到对应规则。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/overview-dark.png">
  <img src="images/overview-light.png" width="100%" alt="Edge 走办公代理，OneNote 走开发专线，Windows Terminal 直连。">
</picture>

[落日 · 浅色原图](images/overview-light.png)　[海洋 · 深色原图](images/overview-dark.png)

## 代理

在启动代理前测试已保存的线路。结果旁会显示测试时间。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/proxies-dark.png">
  <img src="images/proxies-light.png" width="100%" alt="三个示例代理分别使用 HTTPS、SOCKS5 和 HTTP 协议，测试均已通过。">
</picture>

[落日 · 浅色原图](images/proxies-light.png)　[海洋 · 深色原图](images/proxies-dark.png)

## 添加应用

可搜索应用、浏览文件或拖入快捷方式。示例中一次选中了 Excel 和 Word，准备用同一条办公代理。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/add-app-dark.png">
  <img src="images/add-app-light.png" width="100%" alt="添加应用窗口已选中 Excel 和 Word，底部可为两个应用一起选线。">
</picture>

[落日 · 浅色原图](images/add-app-light.png)　[海洋 · 深色原图](images/add-app-dark.png)

## 规则

已确认归属的助手缩进显示在主程序下方。按 `Ctrl + F` 搜索应用、路径或线路，悬停在应用名上可核对完整路径。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/rules-dark.png">
  <img src="images/rules-light.png" width="100%" alt="OpenConsole.exe 显示在 Windows Terminal 下方，右侧列出各条规则的当前状态。">
</picture>

[落日 · 浅色原图](images/rules-light.png)　[海洋 · 深色原图](images/rules-dark.png)

## 运行中换线

把 Edge 从「办公代理」切到「备用代理」。此时原线路仍然生效，底部可以撤销或点击「应用 1 项更改」。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/apply-dark.png">
  <img src="images/apply-light.png" width="100%" alt="Edge 的规则已高亮，当前线路是办公代理，待应用线路是备用代理。">
</picture>

[落日 · 浅色原图](images/apply-light.png)　[海洋 · 深色原图](images/apply-dark.png)

## 连接

应用更改后，Edge 的新连接走备用代理。原连接记录带有「换线前」标记，OneNote 继续使用开发专线。握手结果只表示代理是否接受了连接。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/connections-dark.png">
  <img src="images/connections-light.png" width="100%" alt="Edge 使用新旧两条线路的握手记录按时间排列，可按应用或路径查找。">
</picture>

[落日 · 浅色原图](images/connections-light.png)　[海洋 · 深色原图](images/connections-dark.png)

## 窄窗口

收起侧栏和助手后，主程序旁的数字表示隐藏的子规则数量。点击数字可展开，点击左下角的展开按钮可恢复完整侧栏。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/compact-dark.png">
  <img src="images/compact-light.png" width="100%" alt="图标侧栏与折叠后的规则组，Windows Terminal 旁显示加一。">
</picture>

[落日 · 浅色原图](images/compact-light.png)　[海洋 · 深色原图](images/compact-dark.png)

## 设置

主题和明暗模式可独立选择。还可以设置打开 Winflux 时是否自动启动代理，在「关于」中查看代理范围或手动检查更新。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/settings-dark.png">
  <img src="images/settings-light.png" width="100%" alt="设置页的完整窗口，包含外观、启动开关、Winflux 2.0.0 构建号和检查更新。">
</picture>

[落日 · 浅色原图](images/settings-light.png)　[海洋 · 深色原图](images/settings-dark.png)

[返回首页](../README.md) · [使用指南](guide.md)
