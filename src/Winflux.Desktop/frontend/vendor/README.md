# Serein 1.0.1

这些归档的来源为 [Serein 公开提交 c7d225b489ce1156337658b596fedee5a3d6beba](https://github.com/Leon0555/Serein/tree/c7d225b489ce1156337658b596fedee5a3d6beba)。同版本的早期归档可能使用不同的许可。项目按提交和 pnpm 锁文件中的 SHA-512 摘要识别依赖。

- [Apache 2.0](SEREIN-LICENSE.md)、[品牌说明](SEREIN-TRADEMARKS.md)及[第三方说明](SEREIN-THIRD-PARTY.md)均来自该提交。说明中的相对链接指向上游仓库。
- [归档脚本](../tools/vendor-serein.mjs)提取五个包的原始源码，展开工作区依赖版本并附许可。重建仅需要含该提交的 Git 仓库，工作树无须切换分支。
- Winflux 采用自己的图标、应用名称和窗口生命周期。窗口宿主与预加载接口的修改见 [window.cjs](../electron/window.cjs) 和 [preload.cjs](../electron/preload.cjs)。发布目录内的几何及阴影模块直接取自该提交。

在 `frontend` 中使用 Node 24、pnpm 11.25.0 重建归档。正常构建直接使用现有归档，无须单独克隆 Serein。

```powershell
pnpm run vendor:serein "C:\src\Serein"
pnpm install --frozen-lockfile
pnpm run build:installed
```

将示例路径换成本地 Serein 仓库的实际位置。如果归档已缺失，可用 `pnpm --config.verify-deps-before-run=false run vendor:serein "C:\src\Serein"` 先重建，再按锁文件安装并核对摘要。
