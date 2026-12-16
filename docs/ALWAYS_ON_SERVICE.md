# ParsecDisplay 常驻系统服务与物理屏优先改造说明

本文档记录在保留 `nomi-san/parsec-vdd` 全部原有功能（多虚拟屏管理、分辨率/刷新率/方向调整、切换渲染 GPU、截屏、镜像、CLI）的基础上，实现 **Windows 原生常驻服务、电源事件处理、多屏/主屏重启持久化、物理显示屏优先可切换策略及单文件打包** 的完整改造过程与技术说明。

---

## 一、改造背景与目标

原版 `nomi-san/parsec-vdd` 与 `timminator/ParsecVDA-Always-Connected` 的核心差异在于：

- **原版 `parsec-vdd`**：作为用户态 WPF 托盘程序运行在交互式桌面会话（Session 1+），未登录 Windows 时无法启动，用户注销或退出托盘后会拔掉虚拟屏。
- **`ParsecVDA-Always-Connected`**：通过 WinSW 将无界面保活进程封装为 Windows 服务，可开机启动并在锁屏/注销期间保持虚拟屏在线，但缺少原版的多屏 GUI/CLI 管理能力。

本次改造采用 **全 C# 一体化架构**（单一 `ParsecDisplay.exe` 同时支持 `-service` 服务模式与桌面托盘模式），达成以下目标：

1. **开机即启动与常驻保活**：不依赖 WinSW，以原生 Windows Service（`ParsecVddService`）运行于 Session 0，在锁屏界面、用户注销或远程串流断开时始终保持虚拟屏在线。
2. **睡眠 / 休眠 / 现代待机（Modern Standby）电源事件处理**：挂起前逆序拔屏并关闭设备句柄，唤醒后自动重开句柄并恢复虚拟屏。
3. **插入物理显示屏时以物理屏为主（可切换策略）**：
   - 默认模式：**保留虚拟屏在线**，检测到活动物理屏且当前主屏为虚拟屏时，自动将物理屏设为 Primary 主显示器（若已有物理屏是主屏，则尊重用户现有主屏选择不干预）。
   - 可切换自动移除模式：插入物理屏时自动移除自动创建的虚拟屏，拔掉物理屏后再自动恢复。
4. **多屏数量与主屏重启持久化**：服务自动记录稳态下虚拟屏数量（`HKLM`），重启后在未登录锁屏前即按原数量拉起；快照保存主屏标记 `Primary`，登录后精确还原原主屏（若插有物理屏且开启物理屏优先，则仍以物理屏为主）。
5. **零外部 DLL 单文件发布**：输出独立的 `ParsecDisplay.exe`（约 456 KB，依赖 Windows 10/11 自带的 .NET Framework 4.7.2）。

---

## 二、整体架构设计

```mermaid
flowchart LR
  subgraph S0["Session 0 (SYSTEM) - ParsecVddService"]
    SVC["VddService (-service)"]
    PWR["PowerEvents + OnPowerEvent"]
    WD["Watchdog & 数量持久化 (HKLM)"]
    SVC --> PWR
    SVC --> WD
  end

  subgraph S1["Session 1+ (用户桌面) - ParsecDisplay Tray / CLI"]
    TRAY["Tray / MainWindow / CLI"]
    POL["PhysicalDisplayPolicy"]
    TRAY --> POL
  end

  SIG["Global\\ParsecDisplayVddServiceRunning"]
  DRV["Parsec VDD 驱动 (Root\\Parsec\\VDA)"]

  SVC -- "创建全局信号" --> SIG
  TRAY -- "检测服务在线\n(退出不拔屏 / 不抢休眠)" --> SIG
  SVC -- "IOCTL ADD/UPDATE/REMOVE" --> DRV
  TRAY -- "GUI/CLI 增删改 & SetPrimary()" --> DRV
```

### 关键协同机制（防双进程冲突）
- **跨会话在线检测**：服务启动时创建带 `Everyone` 读取/同步权限的全局命名事件 `Global\ParsecDisplayVddServiceRunning`。
- **电源事件单一负责**：托盘检测到服务运行时，挂起仅记录分辨率快照而不重复调用 `Controller.Suspend()`，由服务统一拔屏与唤醒恢复，避免两个进程竞争 3 秒驱动锁。
- **退出/注销保活**：服务运行时，退出托盘或注销 Windows 不再弹窗、不再拔掉虚拟屏，由服务继续维持 100ms 心跳。
- **Session 0 与桌面职责分离**：Session 0 负责驱动句柄、心跳、PnP 物理屏计数、电源挂起恢复与数量持久化；Session 1+ 桌面托盘负责 `ChangeDisplaySettingsEx` / `SetPrimary()` 与分辨率恢复。

---

## 三、改动文件清单

### 新增文件
| 文件 | 职责说明 |
| :--- | :--- |
| `app/ServiceRuntime.cs` | 服务名称、跨会话全局信号 `Global\ParsecDisplayVddServiceRunning` 创建与状态检测 |
| `app/ServiceInstaller.cs` | 基于 `advapi32.dll` 的原生 Windows 服务安装/更新路径/失败自动重启配置/启动/停止/卸载 |
| `app/VddService.cs` | 继承 `ServiceBase` 的原生服务实现：开机拉起、Watchdog、锁屏/注销保活、电源事件去重、自动持久化 `ServiceDisplayCount` |
| `app/PhysicalDisplayPolicy.cs` | 无副作用的物理屏/虚拟屏仲裁策略引擎（支持保留虚拟屏+物理屏为主、自动移除两种模式） |
| `tests/ParsecDisplay.Tests/*` | 离线边界单元测试项目（覆盖正常 / 缺失 / 损坏与离线项 / 挂起与非法索引四类边界） |
| `docs/ALWAYS_ON_SERVICE.md` | 本文档 |

### 修改文件
| 文件 | 改动摘要 |
| :--- | :--- |
| `app/Program.cs` | 新增 `-service`、`-install-service`、`-uninstall-service` 启动参数（非管理员自动 UAC 提权） |
| `app/CLI.cs` | `CheckAppRunning()` 支持服务在线即放行；新增 `vdd service [status\|install\|uninstall]` 子命令 |
| `app/Config.cs` | 新增 `PreferPhysicalPrimary`（默认 `true`）及机器级共享配置 `ServiceDisplayCount`（`HKLM\SOFTWARE\ParsecDisplay`） |
| `app/Display.cs` | `Display.State` 增加 `Primary` 字段，序列化格式升级为 `WxH@Hz/O/P` 并向下兼容旧格式 `WxH@Hz/O` |
| `app/PowerEvents.cs` | 线程安全锁保护；使用标准 `PowerRegisterSuspendResumeNotification` 覆盖 S3/S4/Modern Standby |
| `app/Tray.cs` | 托盘菜单新增「常驻系统服务」与「插入物理屏时以物理屏为主」；接入 `PhysicalDisplayPolicy`；与服务协同处理退出、休眠与主屏恢复；改为读取内嵌 `translate.png` 流 |
| `app/Vdd/Core.cs` | 新增 Session 0 安全的 `CountPhysicalMonitorsPnP()`（通过内核 PnP 树枚举物理显示器） |
| `app/Vdd/Controller.cs` | `AddDisplay()` 在未挂起但句柄未就绪时自动触发一次 `KickStatusCheck()` + `WaitForReady(2000)` |
| `app/Languages/{zh,en,vi}.xaml` | 补充三语托盘选项翻译 |
| `app/ParsecDisplay.csproj` | 引用 `System.ServiceProcess`；将 `Resources\translate.png` 设为 `EmbeddedResource`；移除 `System.Resources.Extensions` 依赖实现单文件发布；修复 `vdd.cmd` 输出路径拼接 |
| `app/Properties/Resources.resx` | 移除 `translate_icon` 的非字符串 `ResXFileRef` |
| `.gitignore` | 忽略 `dist/` 打包目录 |

---

## 四、排查与踩坑记录

1. **`.NET 8 SDK` 编译 `net472` 的 `.resx` 报错（MSB3822 / MSB3823）**
   - 原因：`Properties/Resources.resx` 引用了 `System.Drawing.Bitmap`（`translate_icon`），需要 `System.Resources.Extensions` 并带出 5 个 `System.*.dll`。
   - 解决：直接将 `Resources\translate.png` 作为 `EmbeddedResource` 内嵌并在 `Tray.cs` 通过流加载，既彻底消除编译报错，又实现**单文件零外部 DLL**。
2. **启动即报「无法获取设备句柄」**
   - 原因：初版在 `PowerEvents.cs` 额外订阅了 `GUID_LOW_POWER_EPOCH`，Windows 注册回调时立即同步推送一次初始状态并被误判为 `PBT_APMSUSPEND`，导致 `Controller` 一启动就进入 `Suspended = true` 且停止打开句柄。
   - 解决：移除 `GUID_LOW_POWER_EPOCH` 订阅，保留原生支持 S3/S4/Modern Standby 的 `PowerRegisterSuspendResumeNotification`，并在 `Controller.AddDisplay` 增加句柄即时唤醒等待。
3. **热替换旧 exe 时双击仍弹出旧窗口**
   - 原因：原托盘进程关闭窗口仅隐藏到托盘，单实例检测会直接唤醒旧进程。需先从托盘右键退出旧进程，并重启 `ParsecVddService`。

---

## 五、使用与打包方式

### 1. 日常使用
- **安装常驻服务**：运行 `ParsecDisplay.exe`，右键托盘 → **选项** → 勾选 **常驻系统服务（未登录时启用）**（或管理员命令行执行 `ParsecDisplay.exe -install-service` / `vdd service install`）。
- **物理屏策略**：
  - 默认勾选 **插入物理屏时以物理屏为主**：插上物理屏时保留虚拟屏在线并自动把物理屏设为 Primary；
  - 若希望插物理屏时自动拔掉虚拟屏，勾选 **有物理屏时自动移除虚拟屏**；
  - 建议同时勾选 **开机启动**，以便用户登录后托盘自动驻留执行主屏恢复与物理屏优先切换。
- **迁移 exe 路径后**：在新位置启动 `ParsecDisplay.exe` 并重新勾选一次「常驻系统服务」，服务启动路径会自动更新。

### 2. 重新编译与单文件打包
```powershell
# 打包独立单文件 exe 到 dist\ParsecDisplay.exe（约 456 KB，零第三方 DLL）
dotnet build app\ParsecDisplay.csproj -c Release -o dist /p:DebugType=none /p:DebugSymbols=false

# 运行离线策略单元测试
dotnet run --project tests\ParsecDisplay.Tests\ParsecDisplay.Tests.csproj
```

### 3. 彻底卸载
1. **停止并卸载服务**（若启用过「常驻系统服务」则必做）：
   - 托盘方式：右键托盘 → **选项** → 取消勾选「常驻系统服务（未登录时启用）」与「开机启动」，再右键托盘 → **退出**；
   - 或在**管理员 PowerShell** 中执行：
     ```powershell
     .\ParsecDisplay.exe -uninstall-service
     # 若 exe 已删除，可用系统命令清理服务：
     sc.exe stop ParsecVddService
     sc.exe delete ParsecVddService
     ```
2. **结束残留托盘进程**（若程序仍在运行）：
   ```powershell
   Stop-Process -Name "ParsecDisplay" -Force -ErrorAction SilentlyContinue
   ```
3. **清理注册表配置与自启项**（可选，彻底清除残留记录）：
   ```powershell
   Remove-Item -Path "HKCU:\SOFTWARE\ParsecDisplay" -Recurse -ErrorAction SilentlyContinue
   Remove-Item -Path "HKLM:\SOFTWARE\ParsecDisplay" -Recurse -ErrorAction SilentlyContinue
   Remove-ItemProperty -Path "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" -Name "ParsecDisplay" -ErrorAction SilentlyContinue
   ```
4. **删除程序文件**：删除 `ParsecDisplay.exe` 及同目录 `debug.log`、`vdd.cmd` 等文件；如需一并卸载底层虚拟显卡驱动，在「设备管理器 → 显示适配器」中右键卸载 **Parsec Virtual Display Adapter**。

---

## 六、验证结果

- **单文件编译**：`dotnet build app\ParsecDisplay.csproj -c Release -o dist /p:DebugType=none /p:DebugSymbols=false` 0 警告 0 错误，产物 `dist\ParsecDisplay.exe` 约 456 KB，无外部 DLL 依赖；复制到独立空目录执行 CLI 与加载内嵌 `translate.png` 均正常。
- **策略单元测试**：`tests/ParsecDisplay.Tests` 10/10 通过（覆盖正常、缺失、损坏/离线项、挂起/非法索引四类边界）。
- **快照持久化测试**：实测编译产物 `Display.State.TryUnpack` / `Pack` 7/7 通过（新格式、旧格式兼容、空值、越界值、损坏字符串）。
