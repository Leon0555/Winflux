# AppRoute.Driver · 历史驱动原型

这里保留了早期使用 WFP 内核回调实现按应用分流的 C++ 原型和独立的 Visual C++ 工程。它不参与 Winflux 1.0 的解决方案、安装包构建或日常回归检查。开发当前版本无需编译、签名或安装此驱动。

当前版本通过 WinDivert 处理数据包，由后台服务调用 Windows 自带的 WFP 管理接口设置过滤规则。维护现行网络行为请从 [Winflux.Attributed](../../integration/Winflux.Attributed) 和[开发说明](../../docs/development.md)开始。

后台和测试中仍有对旧版安装路径及 `AppRoute.sys` 的识别逻辑。处理历史安装兼容性时请保留这些检查。
