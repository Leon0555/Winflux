# 第三方组件与素材

Serein 的 [Apache 2.0 许可](LICENSE.md)仅覆盖项目有权许可的内容。下列组件及其派生素材保留原始许可证与版权声明。具体版本以对应构建的锁文件为准。

| 使用位置 | 组件 | 许可与核对位置 |
| --- | --- | --- |
| 控件与样式 | Astryx Core、Neutral Theme、StyleX | MIT。仓库保存 [Astryx](packages/ui/src/astryx-LICENSE.md) 与 [StyleX](packages/ui/src/stylex-LICENSE.md) 原文，补齐已核对版本中缺失的声明。 |
| 渲染与动效 | React、React DOM、Scheduler、Motion 及其运行时依赖 | MIT。构建时按实际载入的模块收集声明。 |
| 国际化 | FormatJS、intl-messageformat | 对应包分别使用 MIT 或 BSD-3-Clause。 |
| 界面图标 | Lucide React | 保留各版本随附的 ISC 声明，以及来自 Feather 等上游的署名与许可。 |
| Windows 桌面运行时 | Electron、Chromium 及内含组件 | 保留原版 Electron 的 `LICENSE` 和 `LICENSES.chromium.html`，并随完整目录交付。 |
| 构建与测试 | TypeScript、Vite、Playwright、png-to-ico、resedit 等 | 开发工具各自适用原许可。实际再分发工具时请核对对应包的声明。 |

## 发布前核对

1. 检查 [锁文件](pnpm-lock.yaml) 和各目标构建产生的 `dist/THIRD-PARTY.md`。这是运行时清单，开发依赖范围另见包清单。
2. [声明补全脚本](packages/ui/src/notices.mjs) 只为已核对的版本补入缺失文本。升级依赖时同时复核来源、作者和许可。新增图片、字体及外部资源须单独核查，Vite 无法推断它们的权利归属。
3. 分发桌面程序时保留完整发布目录。部署网页时请确保许可文本也随构建结果提供。修改模板后请复核新增依赖。

## 图形来源与品牌

Atelier 中的五幅风景来自[项目的生成插画](docs/preview/README.md)，界面示例来自工作台与演示项目的运行截图。Serein 的标志与产品名称见[品牌说明](TRADEMARKS.md)。文档提及其他项目仅用于说明技术选型和设计参考。
