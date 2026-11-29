# iOS 26 / iPhone 17 Pro Max：Steam 下载与 JIT 集成

## 当前状态

这是面向 iPhone 的实验性源码集成。它基于
[`kollier-p/StS2-Launcher-iOS`](https://github.com/kollier-p/StS2-Launcher-iOS/tree/feature/steamkit2-integration)
的 `8123c7f860f7c49c908f03974b66af1e459dcc5a`，合入 iOS 26 JIT 内存管理、
StikDebug 启动入口、iPhone 构建配置和安装完整性检查。

**本次已通过完整 Xcode 构建并生成未签名 IPA；尚未进行 iPhone 真机测试。**
本次[成功构建](https://github.com/tkx18845109280-web/STS2-JIT/actions/runs/46278980054)
使用 Xcode 26.3 / iPhoneOS 26.2 SDK，构建代码提交为
`22cb3f177a272826732257210af89b3faa003fd7`。
Apple SDK 对启动界面、Steam 桥接、RuntimeHost 与 JIT 分配器的编译，
完整 Mono 构建、应用链接、目标参数和依赖检查均已通过。
下载后的 IPA 哈希、主程序及运行时框架的 ARM64 / iOS 26.0 信息也已再次核对。
包内 SteamKit 初始化适配、连接重试、内容服务器 HTTPS 选择与全局目录回退、
v3 错误诊断以及之前的调试器退出修复均已核对；
从最终 IPA 提取的实际 SteamKit DLL 通过了 9 项离线回归检查。
本次[源码检查](https://github.com/tkx18845109280-web/STS2-JIT/actions/runs/46278980083)
也已通过，包括 18 组内容服务器检查与 18 组诊断检查，以及既有连接重试、
回调隔离、实际 HTTP 请求取消、文件校验和断点续传检查。

产物：`StS2-JIT-iOS26-iPhone17ProMax-arm64-unsigned.ipa`，137627579 字节。
SHA-256：

```text
49c96c9fa5f4cc1b83d579fc2d736de5fdbfdba7526b4eca2a848151b1385f67
```

此结果证明编译与产物检查成功，尚不证明设备上的 JIT、Steam 登录/下载或 BaseLib
游戏流程通过。未签名 IPA 需要个人签名后才能安装。

上游同一基础提交另有一条
[成功的未签名 IPA 构建记录](https://github.com/kollier-p/StS2-Launcher-iOS/actions/runs/45306786193)，
那是合入本次 iOS 26 改动之前的版本。BaseLib 运行情况仍以目标真机验收为准。

目标配置是最低 iOS 26.0、ARM64、`device_family: [1]`、未签名构建。
设备类别 `[1]` 表示 iPhone，并不把安装限制到 iPhone 17 Pro Max 这一个型号，
也不证明该机型的触摸、布局、性能和热量表现。

## 游戏文件从哪里来

构建 IPA 时不需要上传 `SlayTheSpire2.app`、PCK 或游戏 DLL。
`build-shell` 生成启动器，在手机上通过 SteamKit2 获取用户有权下载的游戏。
公开构建包含引擎、Mono JIT、Steam 登录与下载器、必要扩展和公共依赖。
编译用的 `STS2GameStub` 只提供 API 声明，打包前会移除，不能运行或代替游戏。

首次使用时，流程如下：

1. 启动 app，完成 JIT 准备和原生执行检查。
2. 在启动界面发起 Steam 登录，按照二维码提示在 Steam 中授权。
3. 下载器检查 app `2868840` 的访问资格，取得 public 分支的 macOS ARM64
   depot `2868842`，下载并校验游戏资源和程序集。
4. 对游戏包的副本做 iOS 准备，适配已知版本的 Harmony，记录安装文件的哈希。
5. 最后发布 `Documents/StS2.ready.json`，界面提示完整关闭并重新打开 app。
6. 新进程重新启用 JIT，校验安装后加载游戏；模组走原版游戏加载器。

下载阶段与游戏阶段之间必须重启进程。这避免已经启动的 Steam bootstrap Mono
实例直接混入另一套游戏程序集。即使下载过程中 ready marker 已出现，启动器也
不会在同一进程直接进入 Godot。

Steam 凭据保存在设备 Keychain，不能放进源码、构建日志或 GitHub secrets。
下载需要有权限的 Steam 账号。当前下载器获取 public 最新 manifest；它没有把
远端版本固定到上游曾验证的游戏 0.111.0，因此仍需检查当前版本兼容性。
未知 Harmony 输入会被拒绝，不应通过删除哈希校验强行放行。

## 编译未签名 IPA

构建机需要 Apple Silicon Mac、完整 Xcode、Python 3.11+、CMake 和 Ninja。
使用 [GitHub Actions 工作流](../.github/workflows/build-ipa.yml) 时，工作流负责
生成目标配置、准备公开依赖、编译原生代码和 Mono、导出 game-free app、检查内容
并封装 IPA。它不需要 Steam 账号、个人 Apple 开发团队或签名证书。

在具备上述工具的本地 Mac 上，从仓库根目录执行：

```sh
cp ios/config.iphone17promax.example.json ios/config.local.json
python3 scripts/ios/bootstrap.py
python3 scripts/ios/build.py runtime
python3 scripts/ios/build.py build-shell
python3 scripts/ios/scan_unsigned_ipa.py --app .cache/xcode-jit/Build/Products/Release-iphoneos/StS2.app
python3 scripts/ios/package_ipa.py --app .cache/xcode-jit/Build/Products/Release-iphoneos/StS2.app --output dist/StS2-JIT-iOS26-unsigned.ipa --unsigned
python3 scripts/ios/scan_unsigned_ipa.py --ipa dist/StS2-JIT-iOS26-unsigned.ipa
```

构建前在 `config.local.json` 中设定自己长期使用的 `bundle_id`。
Godot 项目导出要求团队字段非空，因此未签名路径在内部使用占位值 `0000000000`；
它不是开发团队凭据，最终 Xcode 构建关闭签名。无需执行旧流程的 `prepare`、
`content` 或 `install --content` 来准备这个 game-free IPA。

未签名 IPA 需要用自己的 Apple ID/开发签名重新签名安装。主 app 和嵌套框架均需
正确处理；主进程签名需要允许调试，即 `get-task-allow=true`。保持相同 bundle ID
进行升级，才能保留对应的游戏安装和存档容器。

## 你的 LocalDevVPN 如何使用

本次接入外部 **StikDebug**：LocalDevVPN 提供本地连接，StikDebug 负责调试握手，
启动器自身实现与协议匹配的 JIT 内存管理。设备还需要 StikDebug 和有效的配对文件，
详见 [StikDebug 官方使用说明](https://github.com/StikDebug/StikDebug/blob/main/README.md)。
配对文件保留在设备上。

完成构建与签名后，按以下顺序验证：

1. 开启 LocalDevVPN，确认 StikDebug 配对有效。
2. 打开 StS2 JIT，在启动界面点 **Open StikDebug to enable JIT**。
3. 启动器传入实际 bundle ID 和 PID，并在检测到 TXM 时请求固定的 `universal.js`。
4. 等待内存准备、调试器退出、原生执行检查，然后返回启动器继续 Steam 下载或游戏。
5. 首次下载完成后按界面要求重启；以后每次进程被关闭或系统终止，都需重新启用 JIT。

普通签名、安装成功和 `CS_DEBUGGED` 标志都不单独表示 iOS 26 JIT 可用。
门禁还检查当前调试连接和实际代码执行。`build.py launch` 在 iOS 26 配置下只打开
启动界面，不使用旧式 LLDB attach/detach 替代 universal 内存准备协议。

## BaseLib 与模组

此集成继续使用 Mono 9.0.20 JIT、Reflection.Emit、Harmony 动态补丁以及
`Documents/mods` 扫描路径，没有改为 NativeAOT。BaseLib 不被预编入 IPA；关闭 app 后，
将匹配游戏版本的 BaseLib 和依赖模组目录放到 **文件 → StS2 JIT → mods**，
保留 manifest、DLL、PCK、依赖关系和原文件名。

上游[模组测试记录](mods.md#device-results)的组合为 M4 iPad Pro / iPadOS 18.1、
游戏 0.111.0、BaseLib 3.4.7。该记录报告 282 个 BaseLib 补丁成功、0 个失败，
但没有覆盖本次 game-free 构建、iOS 26 或 iPhone 17 Pro Max。

game-free 构建使用 Lite 移动补丁，保留平台识别及基础音频等钩子；完整移动 UI、
额外触摸交互、布局调整、Cloud/LAN 面板等仍属于旧 Mac-prepared 完整路径。
它不是旧版所有移动功能的等价替代。基础触摸和实际小屏布局仍需真机确认。

已知的 Harmony 适配输入是 2.4.2.0，SHA-256 为：

```text
ef1898322c9f5c86dc1b0758b272a9c440823b4a41ca9a0b82a3aa6b3d206387
```

游戏 public 更新后，Harmony 可能变化；即使 Harmony 哈希不变，游戏 API 变化仍
可能影响 BaseLib 或移动补丁。保留并检查 `release_info.json` 及实际加载日志，
不能用旧版冒烟结果推断任意新版兼容。

## JIT 实现与剩余验证

### Steam download 阶段与内容服务器目录

`Stage: download`、`InvalidOperationException`、`SteamDepot.OpenAsync` 的组合
与旧代码中“筛选后没有可用内容服务器”的分支吻合；单个方法名不能确定设备收到的
具体服务器列表。这个分支位于登录、游戏 ownership ticket、public 分支查询和
depot key 获取之后、manifest 与实际文件分块传输之前。

SteamKit 3.4.0 的便利接口只把 `https_support=mandatory` 转成 HTTPS / 443，
把同样支持 TLS 的 `optional` 转成 HTTP / 80，且没有检查目录响应的 `EResult`。
下载器现在直接读取原始响应，保留 HTTPS 支持声明，只在 `EResult.OK` 时选节点。
实际请求使用的 `VHost` 与原始 `Host` 都必须通过既有域名规则；未声明 HTTPS、
代理、China-only 或不允许本 app 的节点继续被拒绝。候选按原始负载排序、按实际
目标去重，最多选 8 个，最终请求仍只用 HTTPS / 443。

先请求当前 Steam 会话的区域目录；目录拒绝、为空、无合格节点或请求失败时，
最多再向官方 WebAPI 请求一次全局目录（cell 0）。每次请求有独立的 15 秒期限；
用户取消直接退出。全局目录请求只获取公开服务器信息，不发送 Steam 登录令牌。
目录回退成功不能代替后续 manifest request code 和内容下载授权。

两条路径都失败时，`setup-diagnostics-v3` 保留每次原因、固定的目录路线、
`EResult`、原始 / HTTPS / 允许域名 / 合格节点数量，避免再只显示泛化错误。
测试使用真实 SteamKit protobuf 类型及 CDN 客户端配合假 HTTP 传输，验证实际
HTTPS / VHost / 443 请求、响应结果、回退次序、取消和错误保留；不需要游戏账号。

参考：[SteamKit 3.4.0 目录转换](https://github.com/SteamRE/SteamKit/blob/3.4.0/SteamKit2/SteamKit2/Steam/WebAPI/ContentServerDirectoryService.cs)、
[CM 目录接口](https://github.com/SteamRE/SteamKit/blob/3.4.0/SteamKit2/SteamKit2/Steam/Handlers/SteamContent/SteamContent.cs)、
[CDN 实际目标构造](https://github.com/SteamRE/SteamKit/blob/3.4.0/SteamKit2/SteamKit2/Steam/CDN/Client.cs)。

### Steam connect 阶段与连接诊断

`Stage: connect` 中的 `IOException` 不能单独说明磁盘空间不足。旧二维码客户端
把 SteamKit 的所有 `DisconnectedCallback` 都转成了一个没有底层原因的 I/O 异常，
界面又将其误归为存储故障。这个阶段已经经过 JIT 门禁和客户端初始化，正在连接
Steam；它还没有证明 Steam 登录、游戏下载或游戏启动成功。

连接现在先显式获取受限的 Steam 服务器目录，再最多尝试三个不同的允许端点，
只使用原有策略允许的 WSS / 443。二维码登录与随后下载时的登录使用相同的重试
规则；凭证拒绝会直接交给原有登录恢复流程，不在多个服务器上重复认证。
目录请求有独立的 15 秒取消期限，避免 SteamKit 将 HttpClient.Timeout 改回 100 秒
后使实际请求继续挂起。每次连接的旧回调会在新尝试前清理；取消与主动关闭不被
当作新服务器的网络故障。

网络 handler 会在 SteamKit 丢弃连接错误之前保留实际异常，并隔离不同尝试的
诊断，避免晚到的旧错误覆盖新连接。`steam-setup-error.log` 的格式标记现在是
`setup-diagnostics-v3`，记录固定阶段、异常类型、方法栈及可用的 HTTP / Socket /
WebSocket 错误码；不记录账户、请求 URL、头部、正文或异常 Message/Data。
连接失败会显示网络故障，下载阶段不明确的 I/O 故障会同时保留传输和文件访问
两种可能。界面底部在安装阶段显示 JIT 检查已通过，避免继续把连接错误指向配对。

离线检查能验证有限重试、取消、旧回调隔离、错误保留和提示分类；不能判定某台
手机当前的 DNS、TLS、网络线路或远端服务是否可用。若仍失败，应提供新的完整
诊断日志，其中 `server-directory` 和 `connect` 分别对应目录查询与连接尝试。

参考：[SteamKit CMClient 的连接及断开契约](https://github.com/SteamRE/SteamKit/blob/3.4.0/SteamKit2/SteamKit2/Steam/CMClient.cs)、
[SteamKit WebAPI 的默认超时设置](https://github.com/SteamRE/SteamKit/blob/3.4.0/SteamKit2/SteamKit2/Steam/WebAPI/SteamConfigurationWebAPIExtensions.cs)。

### Steam 安装阶段的 PlatformNotSupportedException

SteamKit2 3.4.0 创建 `SteamClient` 时调用 `Process.StartTime`，而固定的
.NET 9.0.20 iOS runtime pack 中 `StartTimeCore` 会直接抛出
`PlatformNotSupportedException`。二维码登录和保存过登录的下载路径都会经过
这个构造函数，因此它可能在真正建立 Steam 连接之前中止安装。

构建现在对官方 `lib/net8.0/SteamKit2.dll` 做严格限定的适配：验证版本、SHA-256
及构造函数 IL 后，只替换这一次时间读取。替代值为首次创建 Steam 客户端时读取的
`DateTime.Now`，在进程内固定，用作 Steam JobID 的时间种子；不再声称它是真正的
OS 进程启动时间。原来的 JobID 递增逻辑、连接、认证、内容校验均保留。
适配后的程序集保留原绑定身份，属于本项目修改的二进制；原上游强名称签名不再
是这份改写产物的签名证明。构建记录保存原始与适配后 SHA-256。

输入 SHA-256 为 `70bfc2635b0082c63605d7980aad758992a75cc3f14d6b4a0375e339acd9a4a1`。
签名构建和未签名构建均在托管依赖复制完成后适配。CI 在打包前加载实际暂存的
SteamKit2 DLL，离线创建客户端并检查 JobID，同时核对适配文件哈希。
这些检查不代替 iOS 上的实际 Steam 登录和下载。

安装出错时，界面现在显示固定阶段、异常类型和可用的方法名，并将诊断写到
**文件 → StS2 JIT → `steam-setup-error.log`**。日志仅包含异常类型、HResult 和
方法元数据，不读取异常文本、请求 URL、令牌或源码路径；日志写入失败会明确提示，
不会掩盖原始错误。此日志与原生阶段的 `jit-startup.log` 分开。

来源：[SteamKit2 构造函数](https://github.com/SteamRE/SteamKit/blob/3.4.0/SteamKit2/SteamKit2/Steam/SteamClient/SteamClient.cs)、
[.NET iOS Process 实现](https://github.com/dotnet/runtime/blob/v9.0.20/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.iOS.cs)。

### 准备内存后等待调试器断开

启动器在 `universal.js` 的 operation 0 返回后，在现有后台准备队列中最多等待 5 秒，
每 25 毫秒读取一次当前 debugger 状态。公开 debugserver 实现会在完成 detach 前
短暂恢复目标进程，因此从断点返回不能单独证明当前 `P_TRACED` 已清除。
这修正了原先只读取一次状态就永久报告
`The debugger did not verifiably detach after preparing memory` 的时序风险。

operation 0 仍只发送一次；等待期间不再发断点。状态为 `Unknown` 或仍附加均不会放行，
超时后分别显示具体错误；确认断开后仍须通过原生 42→43 执行校验及最终状态复查。
这项修正不代表 iOS 27.3 或目标 iOS 26 真机已通过验证。

启动诊断现在写入应用 Documents 下的 `jit-startup.log`，上一次保留为
`jit-startup.previous.log`。它们在游戏和 Mono 初始化前就可用，记录准备阶段、
detach 等待次数/耗时、`sysctl` 错误与返回长度以及最终校验结果，不记录配对文件、
Steam 凭据或登录二维码。若仍失败，应提供当前启动日志和完整页面提示；
游戏初始化后产生的 `jit-game.log` 不能替代这份早期日志。

时序参考：[LLVM debugserver 的 `DoSIGSTOP` / `Detach`](https://github.com/llvm/llvm-project/blob/main/lldb/tools/debugserver/source/MacOSX/MachProcess.mm)。

实现参考 [StikJIT 官方协议](https://github.com/StikDebug/StikJIT/blob/main/INTEGRATION.md)。
在脚本仍连接时一次准备默认 256 MiB 执行内存，建立共享 backing 的 RX/RW 两个映射，
然后请求退出调试连接。后续 Mono 申请和回收代码页都在这块已准备的区域内完成，
容量耗尽会失败；不会偷偷增加未准备的执行页。

启动探针从同一内存池执行返回 42 的代码，经可写别名修改后再检查返回 43。
只有内存准备、调试器退出和探针完成后，Steam bootstrap 或游戏才会初始化 Mono。
游戏的 Harmony 代码修改也经同一可写别名及缓存同步路径。

便携测试能验证页分配、边界检查、并发及启动策略，不能验证 iOS Mach 映射、
StikDebug 握手或 ARM64 原生执行。256 MiB 容量与准备耗时需要实测；准备阶段受 iOS
后台运行时间限制。若在状态检查和断点之间断开调试器，或设备拒绝原生代码执行，
系统仍可能终止进程。这些实际故障无法由 Linux 源码测试排除。

完成“支持 BaseLib”的真机验收至少需要：

- 首次 Steam 登录、完整下载、校验、重启后成功进入游戏。
- iOS 26 上 JIT 探针成功，BaseLib 初始化和 Harmony 补丁日志正常。
- 一个依赖 BaseLib 的内容模组进入战斗，保存后可以恢复。
- 强制结束进程后重新启用 JIT，模组存档仍能加载。
- 横屏触摸、拖牌、安全区域和后台恢复可用。

日志位于 app 的 Documents 中；分享日志前移除账号、配对和个人路径信息。
源码检查或上游旧构建成功都不能代替这些验收。

## 来源与许可

- [SteamKit2 分支及固定提交](https://github.com/kollier-p/StS2-Launcher-iOS/tree/8123c7f860f7c49c908f03974b66af1e459dcc5a)
- [原始 Mono JIT 移植](https://github.com/TheUnknownThing/StS2-Launcher-iOS)
- [StikJIT 集成协议](https://github.com/StikDebug/StikJIT/blob/main/INTEGRATION.md)
- [Steam 下载流程](steam-game-downloads.md)
- [第三方许可](../THIRD_PARTY_LICENSES.md)

源码保留上游版权与来源。游戏内容在设备上经 Steam 授权下载，不进入 Git 或公开 IPA。
