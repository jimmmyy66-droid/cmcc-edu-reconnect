# CMCC-EDU 校园网自动重连

在 Windows 上监测本校 CMCC-EDU 的联网状态。检测到需要网页认证时，使用你自己的校园网账号向原认证门户登录，随后检查联网是否恢复。适用于认证域名为 `wlan.jsyd139.com` 的本校网络。

[下载 Windows 预览版](https://github.com/jimmmyy66-droid/cmcc-edu-reconnect/releases/tag/v0.1.0) · [技术说明与验证记录](docs/architecture.md)

## 为什么做这个项目

我做这个工具，是因为校园网经常会自动断开。每次都得重新连 Wi-Fi、打开认证页登录，操作重复，电脑上正在跑的项目也可能因此中断。这个工具在后台检查联网状态，需要重新认证时自动尝试登录，尽量缩短掉线后的恢复时间。

## 安装和启用

![安装图解：连接 CMCC-EDU、解压打开程序、填写账号并启用](docs/quick-start.png)

程序面向 Windows 10 22H2 和 Windows 11，使用系统自带组件。普通 Windows 用户即可尝试安装，无需 Python、Blender 或第三方运行时。

1. 连接 **CMCC-EDU**，在 Windows 的 Wi-Fi 菜单中勾选「自动连接」。新设备第一次连校园网时，建议先通过学校认证页确认自己的账号可以登录。
2. 从上面的 Release 下载 `cmcc-edu-reconnect-v0.1.0-windows.zip`，解压后双击 `CMCC-EDU.exe`。EXE 尚未进行代码签名，也可以按下文说明自行构建。
3. 在窗口输入自己的校园网账号和密码。默认只允许 HTTPS。本校当前实际读到的登录页采用 HTTP，如果接受通过未加密连接向本校门户提交凭据，再勾选「允许通过学校的 HTTP 认证页自动登录」。
4. 点「保存并启用」。显示「后台已启用」后可以关闭窗口。在登录 Windows 时，后台任务会启动，也会每分钟检查一次。

再打开程序就能看最近的检测状态。点「暂停后台」可以停用自动检查，点「用已存账号启用」可以恢复。换电脑或换 Windows 用户时，重新在对应设备和账号下填写。

![设置窗口图解：账号密码输入框、HTTP 选项与保存并启用按钮](docs/settings-guide.png)

## 常见问题

| 现象 | 处理方法 |
| --- | --- |
| 显示等待连接 CMCC-EDU | 在 Windows 的 Wi-Fi 菜单确认已连接 **CMCC-EDU**，并等待 Wi-Fi 获取 IPv4 地址。 |
| 已联网但没有自动登录记录 | 当前网络已通过联网检测。应用只有在发现认证跳转或对应的 Windows 门户事件后才尝试登录。 |
| 提示认证页使用 HTTP | 默认只允许 HTTPS。阅读窗口里的说明后，自行决定是否为本校门户启用 HTTP。 |
| 两次尝试后仍未确认联网 | 先用网页手动登录或重新填写凭据。程序检测到联网后会重置重试计数。 |
| Clash Verge 开着还能用吗？ | 本机开启 TUN 时已实测通过联网检测和门户表单读取。如果 VPN 禁止 Wi-Fi 直连认证页，自动登录可能无法工作。 |
| 其他学校也叫 CMCC-EDU，可以用吗？ | 该版本依赖本校的认证域名和表单。其他学校需要单独核对门户。 |

## 账号与联网行为

账号和密码由 Windows DPAPI 加密，保存在当前用户的 `%LOCALAPPDATA%\CMCC-EDU`。程序通过当前 Wi-Fi IPv4 发起联网探测和门户请求。提交目标须匹配本校门户，并且表单结构通过校验。HTTP 兼容路径只在用户主动启用后才会提交凭据。

Wi-Fi 重新关联由 Windows 负责。程序处理重新认证，因此可能有短暂的网络中断。真实校园网的表单读取和联网探测已在 Windows 11、Clash TUN 开启时验证。提交及恢复已在本地模拟门户测试。第二台设备、VPN 关闭状态和真实认证过期后的自动恢复仍待实测。

## 从源码构建

在项目目录打开 Windows PowerShell，运行以下命令。构建使用 Windows 已有的 .NET Framework C# 编译器和系统元数据，生成项目根目录下的 `CMCC-EDU.exe`。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\source\build.ps1
```

- `source/Program.cs` 提供中文设置窗口和后台入口。
- `source/CampusNetwork.cs` 负责识别 Wi-Fi、联网探测与门户交互。
- `source/Background.cs` 负责计划任务、凭据存储、重试与状态。

## 反馈

欢迎在 Issues 提供 Windows 版本、VPN/TUN 状态、窗口显示的状态和复现步骤。提交反馈前请移除账号、密码、IP 地址、Cookie 和带有会话参数的认证链接。
