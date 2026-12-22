# 从 GitCode 更新 SB2 工作台

工作台启动时可以选择更新，也可以滚到页面底部点击「立即更新」。更新前先让车辆停稳并断开蓝牙。更新仅替换 Windows 工作台，不向主控烧录固件。

工作台查询 [thomas455/SB2 发布页](https://gitcode.com/thomas455/SB2/releases)对应的[公开接口](https://docs.gitcode.com/docs/apis/get-api-v-5-repos-owner-repo-releases/)。遇到匿名限流或缺少附件摘要时，尝试同一发布页使用的网页接口。不需在程序内保存令牌。网络异常、没有稳定版本或缺少合适的附件时，可以继续使用当前版本。

## 版本识别

只根据 GitCode Release 的 `tag_name` 识别版本，按数字分段比较，不使用标题、日期或附件名推断版本。本次发布的标签为 `1.5.0` 或 `v1.5.0`。本地 `1.4.0` 会提示更新，已安装 `1.5.0` 时视为同版，旧标签不会触发降级。若最高正式版标签还没有可验证的工作台附件，只提示查看发布页，不安装其他版本。

## 发布者操作

1. 选择高于当前版本的新版本号。建议使用三个数字段，例如 `1.5.1`。同步修改 `SB2.csproj` 的 `Version`。
2. 在项目目录执行单文件发布，打开发布目录中的程序，确认版本及模拟数据显示正常。

   ```powershell
   $version = ([xml](Get-Content SB2.csproj -Raw)).Project.PropertyGroup.Version
   dotnet publish SB2.csproj -c Release -p:PublishProfile=Windows -o "bin/publish/$version-win-x64"
   New-Item -ItemType Directory -Force -Path "bin/releases/$version"
   Copy-Item -LiteralPath "bin/publish/$version-win-x64/SB2.exe" -Destination "bin/releases/$version/SB2.exe"
   Get-FileHash -Algorithm SHA256 "bin/releases/$version/SB2.exe"
   ```

3. 在 GitCode 创建对应的正式 Release，如 `v1.5.1`，上传 **发布目录** 中的 `SB2.exe` 为附件。也可以用带架构的 `SB2-win-x64.exe`。当两者同在时优先同架构文件。请勿直接上传普通构建目录中的启动程序，它还依赖同目录的 DLL。
4. 核对附件下载路径和 SHA-256。客户端读取 GitCode 提供的 `digest` 或 `sha256`，无需自行托管版本清单。首次发布后可用低版本工作台验证完整更新流程。

## 校验与故障处理

- 查询最近一页、最多 100 条发布记录，识别带或不带 `v` 的 2 至 4 段数字版本。忽略草稿和预发布。只有符合名称、仓库路径和摘要规则的附件才可安装。源码、固件、压缩包及外部链接不会自动运行。
- 下载仅允许 HTTPS，最多跟随 4 次 GitCode 或 AtomGit 域内跳转。文件上限 256 MiB。校验内容包括 SHA-256、程序名、文件版本、CPU 架构和 .NET 单文件标记。摘要和文件来自同一发布平台，发布者仍需保护仓库写入权限。
- 1.5.0 起，校验通过的新版和临时 `install.cmd` 放在系统临时目录的独立子目录中。CMD 启动替换进程，最多等待旧程序退出 15 秒。替换进程核对原程序的名称、版本、架构及单文件格式，将新包写入目标目录，复核 SHA-256 后同目录覆盖。整个过程不生成 `.bak`。
- 文件占用时最多重试 8 次，每次间隔 250 毫秒。若目标目录拒绝写入，用户可选择通过 Windows UAC 仅为替换进程授权。取消授权时保留旧程序。CMD 按原权限重新打开工作台，窗口首次显示后自动清理本次脚本和临时文件。
- 下载、校验或替换失败时，原程序保持原样。若程序仍被占用，关闭其他工作台窗口后重试。异常中断可能留下 `%TEMP%\SB2-update-<随机标识>`，确认相关工作台和更新进程都已退出后可以清理。
- 后续版本需保留 `--apply-update`、`--replace-as-admin` 和 `--cleanup-update` 入口，确保上一个版本能调用新版完成更新。
- 替换成功但自动启动失败时，请手动运行原路径下的新版。需要旧版时可在发布页重新下载。由 1.4.0 或更早版本执行的升级仍可能生成备份，已有的备份不会被自动删除。
