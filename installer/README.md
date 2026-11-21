# 安装器构建

文档同步日期：2026-11-20。

使用Inno Setup 6.7.4编译 [TYPouch.iss](TYPouch.iss)，由根目录 [package.ps1](../package.ps1) 传入版本号、干净载荷目录和输出目录。版本以应用项目文件和打包结果为准。

后续日常构建使用默认的 `-Channel Stable`。版本号取自项目。同号重打覆盖所选输出目录中的安装包、校验文件和解包目录。`-Variant Both`只构建一次，Full/Light共用版本。文件身份以随包 `.sha256`、载荷 `SHA256SUMS.txt` 区分。正式安装包构建成功后，从 `CHANGELOG.md` 导出自 1.0.0 起的正式版记录到输出目录的 `TYPouch-VERSION-HISTORY.md`。每次发布请在 `CHANGELOG.md` 中填写该版本的更新项。

Full包含离线翻译运行库及双向模型，Light省略该引擎并保留目标目录已有引擎；两者均含.NET、Everything和双OCR。先校验源清单，排除截图不用的视频/AVIF组件并重建载荷清单，保留必要许可。安装EXE使用LZMA2压缩，安装时解开；不生成ZIP，unpacked仅保留最新Full/Light变体。具体参数见[根目录说明](../README.md)。

升级占用检测覆盖目标及原安装目录的主程序和随包Everything索引进程，正常关闭应用后处理该目录仍占用的索引进程；不结束其他目录Everything或共享系统服务。更名继续沿用原AppId，升级保留配置和历史；静默卸载保留个人数据，交互卸载由用户选择。

当前设计入口见[功能与设计总览](../docs/当前版本功能与设计总览.md)。源码Markdown修订不会自动更改既有安装包或已导出PDF；下次构建须重新纳入文档并核验手册适用版本和载荷清单。

安装器由 Inno Setup 提供（https://jrsoftware.org/），版权及许可见 `InnoSetup-LICENSE.txt`。

`ChineseSimplified.isl` 原样取自 jrsoftware/issrc 的 `is-6_7_4` 标签下 `Files/Languages/Unofficial/ChineseSimplified.isl`，保留原作者信息；SHA-256：`7d544b9bb1d142cfa11f2e5d3cc8abe2e55f8e066c5124e3772675aa236e1278`。该翻译文件由上游标记为社区维护语言，编译时直接使用仓库内固定副本，不依赖编译器额外安装语言。
