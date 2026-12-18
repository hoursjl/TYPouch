# 安装器构建

文档同步日期：2026-11-20。

使用Inno Setup 6.7.4编译 [TYPouch.iss](TYPouch.iss)，由根目录 [package.ps1](../package.ps1) 传入版本号、干净载荷目录和输出目录。版本以应用项目文件和打包结果为准。

后续日常构建使用默认的 `-Channel Stable`。版本号取自项目。同号重打覆盖所选输出目录中的安装包、校验文件和解包目录。`-Variant Both`只构建一次，Full/Light共用版本。文件身份以随包 `.sha256`、载荷 `SHA256SUMS.txt` 区分。正式安装包构建成功后，从 `CHANGELOG.md` 导出自 1.0.0 起的正式版记录到输出目录的 `TYPouch-VERSION-HISTORY.md`。每次发布请在 `CHANGELOG.md` 中填写该版本的更新项。

Full包含离线翻译运行库及双向模型，Light省略该引擎并保留目标目录已有引擎；两者均含 .NET 与 Everything。Full 在安装时可分别勾选离线翻译和双 OCR。Light 的离线 OCR 运行时以独立 ZIP 分发，通过「设置 → 截图」直接导入。导入时校验可信清单和全部文件 SHA-256。覆盖安装保留已有组件。先校验源清单，排除截图不用的视频/AVIF组件并重建载荷清单，保留必要许可。安装EXE使用LZMA2压缩，安装时解开。unpacked 仅保留最新 Full/Light 变体。具体参数见[根目录说明](../README.md)。

升级占用检测覆盖目标及原安装目录的主程序和随包Everything索引进程，正常关闭应用后处理该目录仍占用的索引进程；不结束其他目录Everything或共享系统服务。更名继续沿用原AppId，升级保留配置和历史；静默卸载保留个人数据，交互卸载由用户选择。

当前设计入口见[功能与设计总览](../docs/当前版本功能与设计总览.md)。源码Markdown修订不会自动更改既有安装包或已导出PDF；下次构建须重新纳入文档并核验手册适用版本和载荷清单。

安装器由 Inno Setup 提供（https://jrsoftware.org/），版权及许可见 `InnoSetup-LICENSE.txt`。

`ChineseSimplified.isl` 原样取自 jrsoftware/issrc 的 `is-6_7_4` 标签下 `Files/Languages/Unofficial/ChineseSimplified.isl`，保留原作者信息；SHA-256：`7d544b9bb1d142cfa11f2e5d3cc8abe2e55f8e066c5124e3772675aa236e1278`。该翻译文件由上游标记为社区维护语言，编译时直接使用仓库内固定副本，不依赖编译器额外安装语言。

## 管理员输入组件

Full 和 Light 都会安装管理员输入组件。确认 Windows 管理员权限后，子安装器将组件安装到 Program Files 下的固定目录。升级时复用兼容的已安装组件和主机授权。打包需安装 Visual Studio Build Tools 的 MSVC x64 工作负载，用于编译提权引导器。从机完成配对并同步布局后会自动为指定主机申请 Windows 授权。组件在 Windows 已安装的应用中独立列出，可单独卸载。

## GitHub 在线发布

遇到大的功能更新或 UI 调整时，同步更新 `USER_GUIDE.md` 和分发用 PDF。打包前核对手册适用版本、菜单路径、按钮名称和操作步骤。验收后的最新正式 Light 安装包、SHA-256 和最新 PDF 放在项目根目录的 `dist`。

正式版使用 `-Variant Light -Format Installer -OnlineRelease`。结果包含 Light 安装包、SHA-256 和 `TYPouch-<版本>-online/app` 下的应用更新清单。需要生成组件资产时，追加 `-ComponentVersion <组件版本> -ModelDirectory <模型目录>`。组件 ZIP 和清单位于 `TYPouch-<版本>-online/components`。

1. 将源码提交到 [TYPouch](https://github.com/hoursjl/TYPouch)。所有客户下载走公开的 [TYPouch-Release](https://github.com/hoursjl/TYPouch-Release/releases)，客户端无需 GitHub 账号。
2. 在发布仓库创建草稿 Release，标签为 `v<版本>`，上传 Light 安装包、SHA-256 和 `app/typouch-update-win-x64.json`。全部上传后发布并设为 Latest Release。在线升级使用 Light 安装包覆盖现有安装。旧版需要先手动安装 1.0.11 或更新版本，才有在线更新入口。
3. 在同一发布仓库创建单独的预发行 Release，固定标签为 `components`。首次发布上传 `components` 子目录的三个 ZIP 和 `typouch-components-win-x64.json`。后续更新先上传名称含新版本的 ZIP，再替换组件清单。保留仍被旧清单引用的 ZIP。组件预发行保持为预发行，正式版 Latest 指向应用。
4. 组件独立更新时上传发生变化的 ZIP，再更新其清单条目，沿用未变化组件的条目。两个翻译包须引用相同的共用运行库。共用运行库更新时共同上传两个方向的 ZIP，并确保两个模型都兼容。已发布的同名 ZIP 或同版本安装包应保留原始内容。

应用和组件读取固定仓库内的清单，按清单核验下载大小和 SHA-256。组件导入时继续检查包内文件。发布前使用无登录会话检查应用清单和三个下载地址。
