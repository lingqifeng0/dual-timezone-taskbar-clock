# 双时区任务栏时钟 · Dual Time Zone Taskbar Clock

在 Windows 11 原生任务栏时钟位置自定义两行内容，可分别选择两个时区、自定义日期、时间、秒数、星期、UTC 偏移和标签。单文件应用，不需要 Windhawk 或网络服务，也不更改系统时区或系统文件。

## 报毒风险

![报毒风险警告](docs/images/security-warning.svg)

本程序默认通过向 `explorer.exe` 加载内置 64 位模块 `ClockNativeV8.dll`（仅依赖 `KERNEL32.dll` 与 `ADVAPI32.dll`，无需 VC++ 运行库）修改 Windows 原生任务栏时钟，可能被杀毒软件识别为木马或注入行为。如果不能接受此风险，请不要运行本程序。

## 兼容与渲染方式

新版采用**动态自动适配的原生任务栏挂钩**（`ClockNativeV8.dll`），不再写死特定 Windows 版本的 `SystemTray.dll` SHA-256、镜像头或固定内存偏移地址：

- **原生渲染效果**：运行时动态解析 `SystemTray.dll` 的导入表（IAT）与代码段，自动定位 `GetTimeFormatEx`、`GetDateFormatEx` 及秒级调度点 `GetLocalTime`，由 Windows 11 原生 XAML 任务栏直接绘制两行内容——保持原生字体、悬停高亮、亚克力/云母透明背景，以及**任务栏时钟区域自动撑宽**、多显示器原生同步。
- **抗常规系统更新**：Windows 11 累积更新或大版本升级后，只要 `SystemTray.dll` 仍通过相同系统 API 格式化时钟，程序即可自动适配，无需重新登记指纹或重编译（已在 Windows 11 26H2 Build 26300.9974 实测通过）。
- **安全门禁与兜底**：加载前验证 PE 结构、间接调用目标与系统导入函数，避免与其他时钟工具冲突；退出程序或控制进程意外结束时自动还原 IAT。若未来 Windows 彻底重写任务栏底层导致原生挂钩不兼容，程序会安全拒绝修改资源管理器，并自动降级为兼容覆盖显示（`TaskbarOverlay`）。

## 功能

- 两行分别使用系统时区或 Windows 提供的任意时区，自动遵循各自的夏令时规则。
- 通过横向模块编辑器设置标签、时间、秒数、日期、星期、UTC 偏移、自定义文字及排列顺序。
- 添加秒模块或在时间格式中使用秒时，仅针对验证过的时钟调度点启用约 1 秒刷新，不反复改写系统注册表。
- 自动等待任务栏就绪，资源管理器重启后自动重新应用。
- 支持配置迁移、通知区域菜单和当前用户登录时自动启动。

**设置与显示预览**：

<img src="docs/images/settings-v2.jpg" alt="双时区时钟设置面板" width="640">

**模块编辑器**：

<img src="docs/images/modules-v2.jpg" alt="横向模块编辑器" width="760">

## 使用

1. 如旧版正在运行，先从通知区域右键旧图标，选择“退出并恢复原时钟”。
2. 双击 `TimeZoneClock.exe`。初次运行会打开设置；此后可双击托盘图标或再次运行程序打开设置。
3. 分别选择时区并设置两行模块，点击“保存并应用”。
4. 需要登录后自动启动时勾选“登录 Windows 时自动启动”并保存。移动程序后请重新保存该选项，以更新启动路径。
5. 右键托盘图标选择“退出并恢复原时钟”即可退出并还原原时钟；关闭设置面板不会退出后台程序。

模板支持 `%label%`、`%time%`、`%second%`、`%date%`、`%weekday%`、`%offset%`，以及用 `%%` 显示百分号。相邻的时间和秒模块会自动用冒号连接。

配置保存在 `%LOCALAPPDATA%\DualZoneTaskbarClock\config.json`。换电脑时直接解压便携包并运行 `TimeZoneClock.exe`（新电脑首次运行会自动读取同目录 `config.json`；若新电脑已有配置则保留原配置），再按需在设置中勾选开机自启动。

## 从源码构建和测试

需要 Windows x64、随 Windows 提供的 .NET Framework 4.x 64 位 C# 编译器，以及 Visual Studio C++ Build Tools (x64) 或 [Zig](https://ziglang.org/download/)。项目根目录执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Test
```

生成的独立单文件程序是 `dist\single\TimeZoneClock.exe`。独立测试覆盖：
- 时区与夏令时换算、模板解析与模块编辑器、配置迁移与防篡改缓存；
- `clock_hook.c` 动态 PE/IAT 扫描、调度点识别隔离（含针对本机真实 `SystemTray.dll` 的只读发现测试）；
- 独立子进程远程加载、控制进程退出自动还原 IAT 与重启恢复；
- 单文件打包、ABI 大小校验及零 VC++ 运行库依赖检查。

## 致谢与许可证

Windows 任务栏时钟相关研究参考了 [m417z 的 Windhawk Taskbar Clock Customization](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/taskbar-clock-customization.wh.cpp)。本项目以 [GNU General Public License v3.0](LICENSE) 发布。
