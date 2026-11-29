# 托盘看门狗（事件驱动保活）

> 目的：托盘被强杀、崩溃、EDR 结束时自动拉起，让「跨网触控板突然失效」不再只能靠重启电脑解决。
>
> **严格遵循 §16「禁止周期性强制拉起」规范**：完全事件驱动，空闲零 CPU，无任何定时器。

## 它做什么

```
启动托盘 (dotnet PengchuanTray.dll)
      ↓
Process.WaitForExit()   ← 唯一阻塞点，内核事件，不耗 CPU
      ↓
托盘退出
      ↓
有 quit-intent.marker？ ── 有 → 用户主动退出 → 看门狗自身退出，不再拉起
      ↓ 无
运行时长 < 2 分钟？ ── 是 → 崩溃循环 → 指数退避 1s→60s 后再拉起
      ↓ 否
立即拉起（偶发故障，用户无感）
```

## 为什么需要它

2026-11-16 实测的三类失效，看门狗能兜住其中两类：

| 失效形态 | 看门狗是否兜住 |
|---|---|
| 托盘进程还在，但中继连接循环静默停摆 | ❌ 不需要它（由托盘内部 `EnsureRunning` 自愈） |
| 托盘进程崩溃 / 被强杀 | ✅ **拉起** |
| 单实例互斥体误判导致启动即退出 | ✅ 退出即被判定为「异常退出」→ 重新拉起 |

## 文件

| 文件 | 说明 |
|---|---|
| `watchdog/Program.cs` | 看门狗主程序 |
| `watchdog/PengchuanWatchdog.csproj` | 独立子项目（主项目已用 `<Compile Remove="watchdog/**" />` 排除） |
| `scripts/start-tray-watchdog.cmd` | 启动入口（**纯 ASCII**，cmd.exe 按 GBK 解析，含中文会崩） |

## 构建

```powershell
& "D:\dotnet-sdk\dotnet.exe" build "D:\tools\harness-personal\pengchuan-tray\watchdog\PengchuanWatchdog.csproj" -c Release
```

## 开机自启

计划任务「贴传助手」→ 登录触发 + 延时 30 秒 → 执行 `scripts\start-tray-watchdog.cmd`。

> ⚠️ 历史坑：曾直接往 `schtasks /create /tr` 传带引号的命令并手动转义成 `\"`，
> 结果落库的 `Execute` 字段带字面反斜杠、路径无效，任务「状态 Ready 但一执行就失败」。
> 现在统一走 `.cmd` 包装 + `Register-ScheduledTask` 注册，避免引号转义问题。

## 日志

`watchdog\bin\Release\net10.0-windows\win-x64\watchdog.log`，记录每次启动/退出/退避决策。

## 如何彻底停用

1. 托盘右键 → 退出（写标记，看门狗自动退出，不再拉起）；
2. 如需连开机自启一起去掉：删除计划任务「贴传助手」。
