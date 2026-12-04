# NuGet 自动发布与正式版门禁

核心、SQLite 文件兼容和三个 ORM 支持包使用相同的版本号，由 `Directory.Build.props` 管理。

## 首次配置

在 GitHub 仓库 Settings → Secrets and variables → Actions 中创建 `NUGET_API_KEY`。密钥需要允许在 NuGet.org 创建和推送 `PureDb*` 包；不要把密钥写入代码、配置文件或 Git 历史。可以使用 GitHub CLI 的交互输入：

```bash
gh secret set NUGET_API_KEY --repo donet-org-cn/PureDb
```

## 发版

1. 在 `Directory.Build.props` 设置版本，例如 `1.0.0`，更新 CHANGELOG。1.0.0 发布前核对 Windows x64 和 Linux ARM64 的 SQLite 对照、兼容性及加密结果，见[正式版实测](STABLE-PERFORMANCE.md)。
2. 提交并推送 main，等待 CI 通过。
3. 创建并推送与版本完全一致的标签：

```bash
git tag v1.0.0
git push origin v1.0.0
```

`Publish NuGet` 校验标签，在 Windows x64、Linux x64 和 Linux ARM64 上执行回归、百万次随机变更与 SQLite 差分，并验证 Linux 部分写入恢复和三架构 Native AOT。通过后检查打包内容、运行安装后的示例，随后推送 NuGet 包并创建 GitHub Release。也可在 Actions 页面手动选择对应标签重跑。

版本检查接受 `x.y.z-preview.n`、`x.y.z-rc.n` 和 `x.y.z`。包含预发布后缀的标签创建 GitHub prerelease；无后缀的正式标签创建普通 release。流水线支持正式版不等于已经通过生产验收；正式标签前应按 [发布就绪评估](PRODUCTION-READINESS.md) 核对适用范围和未验证风险。

测试失败会阻止发布。NuGet 已发布的版本不可覆盖。五个包按依赖顺序上传，流水线通过 `--skip-duplicate` 跳过已经存在的版本。若部分包上传失败，可排查后重跑。NuGet 完成上传后还需平台验证及索引，搜索结果可能稍后出现。

仓库的基准记录标明实测构建哈希、运行时和硬件。GitHub 流水线从同一提交重新构建发布包，文件哈希可能因构建环境和元数据不同而变化；不把本地实测 DLL 哈希冒充托管流水线包的哈希。

## Native AOT 发布门禁

`aot.yml` 在 Windows x64、Linux x64、Linux ARM64 实际编译运行 7 组功能和至少 298 条扩展差分，拒绝 IL 裁剪 / AOT 编译警告，并检查动态代码不可用。发布任务等待常规测试和全部 AOT 作业。在核心及兼容包上运行 `package-aot-smoke.py --rid linux-x64`，并分别从三个 ORM 包安装运行示例。发布密钥通过 `NUGET_API_KEY` 环境变量传入 NuGet 客户端。

首次构建需要从 NuGet.org 恢复微软官方 AOT 编译器、ILLink 和目标运行时工具包，因此仓库 NuGet.Config 启用官方源；这不增加 PureDb 或兼容库的第三方运行依赖，包内容检查继续验证该约束。

手动重跑发布时，workflow_dispatch 选择对应版本标签，例如 `v1.0.0`。在 Actions 中运行 `Stable platform comparison` 可选择原生 Linux ARM64 或 Windows x64。工件包含同机基线、当前版本和 SQLite 样本。

推送到 `codex/verify-1.0.0` 会启动 Linux ARM64 实测，`codex/verify-windows-1.0.0` 会启动 Windows x64 实测。运行器将核验过的本机样本提交到对应验证分支。合并两份样本后，执行 `python scripts/stable-evidence.py render` 重建报告，再执行 `python scripts/stable-evidence.py verify --release` 核验两端的样本和源码指纹。
