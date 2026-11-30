# DirectDesk 原生跨网引擎

DirectDesk 原生跨网版由 WPF 显示跨网接收、连接授权和远程桌面。随包分发的 `RustDesk\DirectDeskEngine.exe` 是从 RustDesk 1.5.3 源码构建的独立辅助进程。界面明确开启接收或发起连接后才启动对应进程。两个进程通过继承的输入输出通道交换命令、会话事件和画面。待批准连接的允许、拒绝和已连接设备的断开都在 DirectDesk 界面完成。

原生接收端和控制端分别使用当前 Windows 用户的 `%LOCALAPPDATA%\DirectDesk\RustEngine\receiver\config` 和 `%LOCALAPPDATA%\DirectDesk\RustEngine\controller\config`。设备 ID、口令及服务器设置与独立 RustDesk 各自保存。首次测试请使用试用版首页显示的新数字设备码。试用版默认使用 RustDesk 公共 ID 和中继服务，目前没有独立的服务器设置界面。

1.12.1 及以后版本可在「连接远端设备」中启动 RustDesk 公共服务的 GitHub 登录。系统默认浏览器显示授权页，登录状态与会话使用同一控制端引擎配置。连接码、设备口令和被控端批准继续在 DirectDesk 内处理。点击「退出登录」可清除控制端登录状态。 [RustDesk 公共服务登录说明](https://github.com/rustdesk/rustdesk/wiki/Login-required-for-public-server)

1.12.4 及以后版本的异地会话默认使用「流畅 · 30 帧/秒」。工具栏可切换画质和目标帧率。底栏显示直连或中继、链路耗时和实际接收帧率。RustDesk 公共中继限制目标帧率为 30 帧/秒，支持 60 帧的连接可从工具栏选择。

试用范围是 Windows x64 的跨网桌面画面、键鼠、口令和双重验证，以及接收端的成员授权。文件收发、剪贴板、屏幕墙和多屏切换请使用 DirectDesk 直连或常规版相应功能。接收仅面向当前 Windows 用户的桌面会话。需要系统服务的安全注意序列、提升权限和切换 Windows 登录会话超出试用范围。开启原生接收需要保持 DirectDesk 窗口运行，关闭接收、退出软件或锁定 Windows 会话会停止该功能。

## 源码和授权

RustDesk 源码固定为 `95cca3f661f635b3cc85c04935fe8d96d8f432ef`，协议子模块 `hbb_common` 固定为 `fae47e024dd83cef6aaecde0aa7d11731df11649`。对应源码由这两个固定上游版本和本目录 `native-source` 的补丁及新增 Rust 源文件组成。DirectDesk 源码归档包含这些补丁、源码和构建脚本。RustDesk 核心使用 GNU AGPL v3 授权，随包提供授权文本。 [RustDesk 1.5.3 源码](https://github.com/rustdesk/rustdesk/tree/95cca3f661f635b3cc85c04935fe8d96d8f432ef) · [上游授权文本](https://github.com/rustdesk/rustdesk/blob/95cca3f661f635b3cc85c04935fe8d96d8f432ef/LICENCE)

## 构建和打包

使用 Windows x64、PowerShell 7.2 或更高版本、Git、带 Windows SDK 和 `libclang.dll` 的 MSVC 构建环境、Rust 1.90.0 的 `x86_64-pc-windows-msvc` 目标，以及 vcpkg 的 `x64-windows-static` 编解码依赖。构建脚本默认从 `%LOCALAPPDATA%\DirectDeskBuild` 使用独立的 Cargo、Rustup 和 vcpkg 目录。上游 Windows 构建环境可作为原生依赖参考。 [Windows 构建配置](https://github.com/rustdesk/rustdesk/blob/95cca3f661f635b3cc85c04935fe8d96d8f432ef/.github/workflows/flutter-build.yml)

从 DirectDesk 源码目录准备一个独立的 RustDesk 检出目录。

```powershell
$target = '..\work\rustdesk-directdesk-native'
git clone https://github.com/rustdesk/rustdesk.git $target
$checkout = (Resolve-Path -LiteralPath $target).Path
git -C $checkout checkout --detach 95cca3f661f635b3cc85c04935fe8d96d8f432ef
git -C $checkout submodule update --init --recursive
$common = Join-Path $checkout 'libs\hbb_common'
git -C $checkout apply (Resolve-Path '.\engine\native-source\rustdesk.patch').Path
git -C $common apply (Resolve-Path '.\engine\native-source\hbb-common.patch').Path
Copy-Item -Path '.\engine\native-source\src\*.rs' -Destination (Join-Path $checkout 'src')
Copy-Item -LiteralPath '.\engine\native-source\libs\directdesk-pty' -Destination (Join-Path $checkout 'libs') -Recurse

.\engine\build-native.ps1 -Checkout $checkout
$engine = Join-Path $env:LOCALAPPDATA 'DirectDeskBuild\target\x86_64-pc-windows-msvc\release\DirectDeskEngine.exe'
.\build.ps1 -NativeEngine $engine -BuildChecks
.\bin\DirectDesk.Checks.exe --fixtures-only
.\package.ps1
```

`build-native.ps1` 校验上游提交，使用锁定的 Cargo 依赖构建辅助程序，并以 `probe` 模式核对本机通道的版本和消息格式。`build.ps1 -NativeEngine` 将辅助程序的 SHA-256 嵌入 DirectDesk，启动前会核对随包组件。打包脚本会归档已校验的辅助程序、许可证及对应源码。单独运行 `build.ps1` 生成常规版，跨网数字码由随包的 RustDesk 1.5.3 便携组件处理。

构建公开发行版时，给 `build.ps1` 加 `-PublicUpdateUrl` 并传入实际发布仓库的 `https://github.com/<账号>/<仓库>/releases/latest/download/`。在授权签名的电脑上，用 `publish-update.ps1 -Package <版本 ZIP> -Destination <本地发布目录>` 生成签名清单。发布时将 `latest.ddm`、Windows ZIP、MSI 和对应源码放在同一个 GitHub Release。

## 验证范围

本机 `probe` 检查辅助进程启动和握手格式。实际跨网验证需要两台经授权的 Windows 电脑，检查设备上线、口令、接受与拒绝、远程画面和输入，以及关闭接收和锁屏后断开。发布更新时再核对公开下载地址、签名清单与归档摘要。

如需核对常规版所用的官方组件，可以在 PowerShell 7 中运行以下独立检查。

```powershell
.\engine\verify-native.ps1 -OutputDirectory ..\work\directdesk-native-verification
```

该脚本校验官方便携包和其中的核心 DLL，读取原生名称、会话导出及版本回调。每次运行请指定新的输出目录。
