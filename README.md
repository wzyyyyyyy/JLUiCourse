# JLUiCourse

> 本地优化版（2026-12-25，基于 wzyyyyyyy/JLUiCourse 的 8f33337，非官方）。本分支的使用方式和离线对照见下文；下方上游徽章、安装包和截图不代表此构建。

## 优化版使用与验证

2026-12-29 批次选择修复：登录前取消“自动选择批次”，登录成功后手动选择；已有批次且空闲时取消勾选，立即打开选择框。关闭弹窗不会切换批次，可用“切换批次”再次打开。定时等待或选课期间请先停止任务。

Windows x64 独立包完整解压后运行 `iCourse.exe`。此程序会连接真实选课系统，仅在校方规则允许时使用。仅测试套件使用内存模拟响应。请先核对批次及全部收藏；优先教学班 ID 只改变顺序，不会排除其它收藏。不要同时开启两个版本。

- 定时启动按本机时钟的北京时间 `yyyy-MM-dd HH:mm:ss`，留空立即启动。点击开始进入等待，停止可取消。请保持设备唤醒、网络正常、登录有效；到点启动不代表请求已抵达服务器。
- 12 月 30 日：设置批次超时后保留登录，点“切换批次”手动重新确认；未确认前禁止查询与选课。
- 同一会话同批次，停止后 5 秒内重启且列表读取不足 5 秒，可直接续用。开启实验缓存后，5 秒内快照可重复用；主动停止后，5 秒至不足 15 分钟的快照会列出课程，请确认继续、重读并开始或取消。关闭窗口不提交。改过收藏或不确定是否已成功时，请核对官网并选择重读。快照仅在内存中，过期或无快照仍需联网读取；时限不保证校方参数有效。
- 每门课最多一个在途请求，按队列轮转，网络退避独立计数，遇到限流共享等待。空缺展示字段不阻止提交，缺教学班 ID 或提交参数的条目跳过。网络超时、名额变动或异常回复后请在官网核对。
- 数据目录改为 `%APPDATA%\JLUiCourse-OfflineOpt`，不读取或修改原版配置。Windows 仅勾选自动登录时按当前用户保护并保存密码，其他系统不持久化密码。原版可能保留明文，日志和配置不要外传。

### 选课组与退课（实验）

确认批次后，在空闲时打开「选课组」，从收藏添加教学班，按志愿顺序排列并设置每组目标门数。方案按账号和批次保存在本地。组间并行，组内一次只提交一门。**未分组的收藏也会独立提交**，不占组内名额，优先教学班 ID 只影响未分组课程。升级后请先核对全部收藏，移出组不等于取消选课计划。

例如：把 6 门通识课放入一组，目标设为 2，另有 1 门未分组的体育课。通识课达到 2 门就停止该组，体育课独立尝试。关闭分组则恢复全部收藏独立选课。

确认批次后，空闲时点左侧双列面板的「读取收藏列表」可查看当前收藏的教学班、教师和上课时间，不会提交选课。

同一个教学班既在收藏又在已选时，与另一班在相同周次、星期和节次的重叠只显示、统计一次，优先列在收藏相关分组。不同教学班或不同重叠时段仍分开显示。

点「检查时间冲突」，先看收藏与已选、收藏与推荐的重叠，再看收藏之间、已选与推荐的重叠。推荐课程不等于已选。同一门推荐课有多个教学班时，逐班核对周次、星期和节次：例如 01 班冲突，并不代表 02 班也冲突。报告不检查已选内部或推荐内部，不会自动跳过、改序或退选。来源未读取或时间解析不全时，请按官网课表核对。

**严格优先级可能错过备选名额，略微增加组内一门都选不上的风险。** 例如 A → B → C：A 满员才轮到 B，全部满员则等待后从头再试，达到目标后停止该组。结果不明时先核对官网。限额不是全校课表统计；重新登录、手动改选或重启前后，请按实际已选调整方案。

「已选课程 / 退课」与编辑分组是独立操作。移出组不会退课。退课时选中一门，核对课程、教师和教学班 ID 后再确认；退掉的名额可能无法恢复。超时或结果不明时不要重复提交，请到 https://icourses.jlu.edu.cn/ 核对。退课不会替你移除收藏或调整方案，下次开始前请检查，以免重新选回。

### 离线对照

发布模式下各 10 轮、32 门课，模拟每门先繁忙再超时，首发 80 ms 后放出名额，响应延迟 12 ms，测试固定退避 5 ms（不是产品默认参数）。前 20 个请求平均覆盖 10.2 → 20 门；全部课程首次发出耗时 42.80 → 16.30 ms；请求 188 → 128；总时间 159.45 → 126.13 ms。双方均为 32/32，不能换算为线上成功率。另构造同课重复提交先回满课后回成功的极端顺序，8 门漏报 8 → 0。真实网络、单课延迟和实际服务器规则未验证。

在 Git 仓库根目录运行 `git worktree add --detach ../JLUiCourse-baseline e2e3238` 创建对照目录（已有就跳过；无提交历史可用上游 8f33337 单独检出放在同路径）。分别在两目录运行 `dotnet restore iCourse.Tests -p:RuntimeIdentifiers=win-x64`。回到优化版，用 PowerShell 7 运行 `$env:JLU_BENCH_ROUNDS='10'; ./scripts/compare-offline.ps1`。可配置 `JLU_BENCH_` 前缀的 COURSES、ROUNDS、LATENCY_MS、BUSY、TIMEOUTS、RELEASE_MS、RETRY_MS。运行全部用例：`dotnet test iCourse.Tests -c Release -p:RuntimeIdentifiers=win-x64`。Windows 独立发布：`dotnet publish iCourse -c Release -r win-x64 --self-contained true -o out/win-x64`。

[![Build](https://github.com/wzyyyyyyy/JLUiCourse/actions/workflows/dotnet.yml/badge.svg)](https://github.com/wzyyyyyyy/JLUiCourse/actions/workflows/dotnet.yml)
![downloads](https://img.shields.io/github/downloads/wzyyyyyyy/JLUiCourse/total.svg)

JLUiCourse 是一个用于学习和研究的吉林大学选课辅助桌面客户端。当前版本已迁移到 Avalonia，可在 Windows、Linux 和 macOS 上构建运行。
<img width="1960" height="1176" alt="9159c60ec52e71bc0bbd828e26da3f21" src="https://github.com/user-attachments/assets/ccd6e11c-7f66-4308-9580-508992a4648d" />


## 运行

安装 .NET 10 SDK 后执行：

```powershell
dotnet restore
dotnet run --project iCourse/iCourse.csproj
```

## 发布

```powershell
dotnet publish iCourse/iCourse.csproj -c Release -r win-x64 --self-contained false -o publish/win-x64
dotnet publish iCourse/iCourse.csproj -c Release -r linux-x64 --self-contained false -o publish/linux-x64
dotnet publish iCourse/iCourse.csproj -c Release -r osx-x64 --self-contained false -o publish/osx-x64
dotnet publish iCourse/iCourse.csproj -c Release -r osx-arm64 --self-contained false -o publish/osx-arm64
```

## 打包安装包

仓库提供了三平台安装包脚本，GitHub Actions 中的 `Package Installers` workflow 可手动触发，也会在推送 `v*` 标签时运行。

本地打包命令：

```powershell
# Windows: 需要先安装 Inno Setup 6
.\scripts\package\windows.ps1
```

```bash
# Linux: 生成 .deb 和 .tar.gz
bash scripts/package/linux.sh

# macOS: 生成未签名、未公证的 .dmg，包含 arm64 和 x64 两个 app
bash scripts/package/macos.sh
```

macOS 说明：当前没有 Apple Developer ID 证书，因此生成的是 unsigned / not notarized 的 DMG。首次打开时 macOS Gatekeeper 可能提示“不安全”或阻止打开。可以通过右键（或 Control-click）点击应用选择“打开”，或在“系统设置 > 隐私与安全性”中允许打开。要彻底消除该提示，需要 Apple Developer ID 证书签名并完成 notarization。

## 抢课模式

未启用选课组时，界面左侧的「捡漏模式」勾选框切换两种重试策略，默认关闭：

| | 重试间隔 | 遇到「课容量已满」 | 适用场景 |
| --- | --- | --- | --- |
| 默认（开抢） | 40-100 ms | 判定为永久失败，放弃该门课 | 正选开放的瞬间 |
| 捡漏模式 | 200-500 ms | 继续重试，等待他人退课 | 退补选期间长时间挂机 |

勾选状态从下一次重试开始生效，运行中也可以切换。捡漏模式下课程不会因为满员而结束，
需要手动点「停止选课」。长时间挂机请注意登录态可能过期。

## 使用前配置

- 在选课网站中将目标课程加入收藏，再使用本软件进行选课。
- 保持网络连接稳定。
- 数据保存范围见上方优化版说明。

## 免责声明

本软件完全免费，仅供学习和研究使用。请勿将其用于任何违反学校或相关法律法规的行为。用户需自行承担使用本软件所产生的后果，开发者不对因使用本软件造成的任何直接或间接损失负责。本软件未经吉林大学官方授权，与吉林大学无任何直接或间接关联。

## 星星蹭蹭涨✨
<a href="https://www.star-history.com/?repos=wzyyyyyyy%2FJLUiCourse&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=wzyyyyyyy/JLUiCourse&type=date&theme=dark&legend=top-left" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=wzyyyyyyy/JLUiCourse&type=date&legend=top-left" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=wzyyyyyyy/JLUiCourse&type=date&legend=top-left" />
 </picture>
</a>
