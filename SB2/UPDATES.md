# 从 GitCode 更新 SB2 工作台

工作台启动时可以选择更新，也可以滚到页面底部点击「立即更新」。更新前先让车辆停稳并断开蓝牙。更新仅替换 Windows 工作台，不向主控烧录固件。

工作台查询 [thomas455/SB2 发布页](https://gitcode.com/thomas455/SB2/releases)对应的[公开接口](https://docs.gitcode.com/docs/apis/get-api-v-5-repos-owner-repo-releases/)。遇到匿名限流或缺少附件摘要时，尝试同一发布页使用的网页接口。不需在程序内保存令牌。网络异常、没有稳定版本或缺少合适的附件时，可以继续使用当前版本。

## 版本识别

只根据 GitCode Release 的 `tag_name` 识别版本，按数字分段比较，不使用标题、日期或附件名推断版本。本次发布的标签为 `1.2.0` 或 `v1.2.0`。本地 `1.1.0` 会提示更新，已安装 `1.2.0` 时视为同版，旧标签不会触发降级。若最高正式版标签还没有可验证的工作台附件，只提示查看发布页，不安装其他版本。

## 发布者操作

1. 选择高于当前版本的新版本号。建议使用三个数字段，例如 `1.2.1`。同步修改 `SB2.csproj` 的 `Version`。
2. 在项目目录执行单文件发布，打开发布目录中的程序，确认版本及模拟数据显示正常。

   ```powershell
   $version = ([xml](Get-Content SB2.csproj -Raw)).Project.PropertyGroup.Version
   dotnet publish SB2.csproj -c Release -p:PublishProfile=Windows -o "bin/publish/$version-win-x64"
   New-Item -ItemType Directory -Force -Path "bin/releases/$version"
   Copy-Item -LiteralPath "bin/publish/$version-win-x64/SB2.exe" -Destination "bin/releases/$version/SB2.exe"
   Get-FileHash -Algorithm SHA256 "bin/releases/$version/SB2.exe"
   ```

3. 在 GitCode 创建对应的正式 Release，如 `v1.2.1`，上传 **发布目录** 中的 `SB2.exe` 为附件。也可以用带架构的 `SB2-win-x64.exe`。当两者同在时优先同架构文件。请勿直接上传普通构建目录中的启动程序，它还依赖同目录的 DLL。
4. 核对附件下载路径和 SHA-256。客户端读取 GitCode 提供的 `digest` 或 `sha256`，无需自行托管版本清单。首次发布后可用低版本工作台验证完整更新流程。

## 校验与恢复

- 查询最近一页、最多 100 条发布记录，识别带或不带 `v` 的 2 至 4 段数字版本。忽略草稿和预发布。只有符合名称、仓库路径和摘要规则的附件才可安装。源码、固件、压缩包及外部链接不会自动运行。
- 下载仅允许 HTTPS，最多跟随 4 次 GitCode 或 AtomGit 域内跳转。文件上限 256 MiB。校验内容包括 SHA-256、程序名、文件版本、CPU 架构和 .NET 单文件标记。摘要和文件来自同一发布平台，发布者仍需保护仓库写入权限。
- 请把工作台放在当前用户可写的目录。确认更新后，客户端把原程序留在同目录的 `原文件名.旧版本.随机标识.bak`，再替换并重启。替换或创建进程失败时尝试还原。若启动后出现问题，可退出工作台，把新版移到别处，再将备份改回原程序名。确认新版正常后可自行删除不再需要的备份。
