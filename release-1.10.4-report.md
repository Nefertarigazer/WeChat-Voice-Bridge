# 发版 1.10.4 证据汇总（2026-12-27）

## 版本与提交

| 项 | 值 |
| --- | --- |
| 版本 | 1.10.4 |
| 适配/发布提交 | `efb0a2114d8c72cbc1a5c19b2285411eaf84165b`（19 文件：代码、worker、测试、版本号、README、ReleaseHistory 与文档；未含任务前已暂存的 `docs/TASK-MIMO-TTS.md`） |
| 标签 | `v1.10.4`（附注标签对象 `a7128a8ca51e657edace9ff3254c583c215d54c9`，指向发布提交） |
| GitHub Release | id `498861246`「微信语音桥 1.10.4」，非草稿、非预发布，https://github.com/Nefertarigazer/WeChat-Voice-Bridge/releases/tag/v1.10.4 |

推送只用系统 Git `C:\Program Files\Git\cmd\git.exe`；`ls-remote` 复核远端 `master` = `efb0a2114d8c72cbc1a5c19b2285411eaf84165b`、`refs/tags/v1.10.4` = `a7128a8ca51e657edace9ff3254c583c215d54c9`。`docs/TASK-MIMO-TTS.md` 保持任务前 `A ` 状态，未进入任何提交。

## 微信版本调研与真机实测证据

- 官方 Windows 4.2.2 于 2026-12-22 发布（官网更新页 `https://weixin.qq.com/updates?platform=windows&version=4.2.2` 写「修复了一些已知问题」；IT 之家同日报道）。官网安装包 `https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.2.exe` 安装后的完整构建号为 **4.2.2.13**，不是第三方说法里的 4.2.2.8；未使用任何第三方改版包。
- 官方安装包：260,439,288 字节 / SHA-256 `b844de4f3a13c3bca14b5946fac657c91cc4a2bfaa7f61fa227cfd9e28bb58e3`（首次下载副本 NSIS 完整性校验失败，已弃用并重新从官网下载；新副本 Authenticode 校验通过，静默安装退出码 0）。
- 本机升级前 **4.2.1.57** 只读实测：`Weixin.dll` 211,900,976 字节 / SHA-256 `1854c90a8a228c3f4e33b355f64e70a82c4c32d99b3dc7314418ec11a84ba7c4`；主进程候选密钥 70 个，账号 `db_storage` 下 26/26 个数据库通过 page1 HMAC 校验（失败为空），`contact.db` + 4 个消息分片 `quick_check` 5/5，联系人 29,547 行，表数 261/290/270/152。
- 升级后 **4.2.2.13** 只读实测：`Weixin.exe` 2,996,784 字节，FileVersion/ProductVersion 4.2.2.13；`Weixin.dll` 217,375,280 字节 / SHA-256 `7d03375509ae50cdb7864ad8d1942699aa60e9ec7a82e1ee5a41ec70a5ff7c50`。首次启动停在“进入微信”确认窗口（非扫码），点击进入主窗口并等待数据库就绪后探针通过：70 个候选、26/26 HMAC 通过、`contact.db` + 4 分片 `quick_check` 5/5、联系人 29,547 行、表数 261/290/270/152，扫描约 5.2 s；Config.Cipher 布局、XOR 掩码、偏移、PBKDF2（SHA512×2）与 HMAC 参数与 4.2.1.53 相同。**解密方式未变**，无需新增 profile 或修改参数。
- 版本口径：支持范围 **4.1.11 至 4.2.2.13**；真机实测点为 4.2.0.13、4.2.0.52、4.2.0.53、4.2.1.53、**4.2.1.57**、**4.2.2.13**；4.2.1.54–4.2.1.56 与 4.2.2 其他构建为同一布局取值覆盖，**未逐版本实测**。社区记录：4.2.1.56（Moect issues #54/#55、dsh-world PR #199、NanoDock PR #12）、4.2.1.57（wechatauto-replica commit `1443685a493d51dcd0d76c4397c3105d5369d7ad`）；ChatVault PR #109 关于 4.2.2 偏移漂移的猜测被本轮 4.2.2.13 真机实测否定。
- 可选 `MASTER_CFG_PROFILES` 在 4.2.1.57 / 4.2.2.13 未复测，上限保持 4.2.0.52，不虚标。

## 产物（PC = 服务端拼装 = 公网全量下载，三方一致）

| 文件 | 字节 | SHA-256 |
| --- | --- | --- |
| `WeChat-Voice-Bridge-V1.10.4-win-x64.zip` | 92,262,743 | `a91d4ba40206fba5a2941746b7ec00bc29161080c09772d6355ce80bc5e4bf25` |
| `WeChat-Voice-Bridge-V1.10.4-Setup.exe` | 67,165,310 | `d8e44a6b77ad08c95fd093ee93508b29dbbf315edcabf832d2728cbd7209ecc8` |

包内 `WeChatVoiceBridge.exe` ProductVersion = `1.10.4+efb0a2114d8c72cbc1a5c19b2285411eaf84165b`、FileVersion `1.10.4.0`；Setup FileVersion/ProductVersion = `1.10.4`；`Assert-CleanPayload` PASS（Publish 输出 1,994 files，两道门禁均过）。哈希用 Python hashlib 分块流式实算。

## 验证

| 门禁 | 结果 |
| --- | --- |
| `scripts\Test.ps1 -Dotnet %TEMP%\wvb-sdk\sdk-tmp\dotnet.exe`（干净全量） | 构建 0 警告 / 0 错误，.NET **408/408 PASS**（trx total=408/passed=408/failed=0），Python **70/70 PASS** |
| `scripts\Verify-Source.ps1` | PASS |
| `tests\wx-multi\test_audited_wechat_keys.py`（内置 Python） | `ALL SELF-CHECKS PASSED (61 checks)` |
| 真实 C# 生产路径（4.2.2.13） | `DetectClientVersion()` → `4.2.2.13`；`Bind()` 成功，绑定 5 个微信进程，消息目录存在；支持 4.2.1.57/4.2.2.13，拒绝 4.2.2.14/4.2.3.0 |
| 真实 Worker IPC（4.2.2.13，wechat） | `capabilities(shards=4) → ready(头像元数据 1 条) → query(heartbeat，0 条新消息) → lastmessage(有内容) → stopped`，退出码 0 |
| 真实 Worker IPC（4.2.2.13，browse） | `capabilities(shards=4) → ready → contacts(60 条上限) → contactindex(首页 50 行，total=29,336) → stopped`，退出码 0 |
| 下一版本拒绝（4.2.2.14） | 仅回 `error`，`code=unsupported_version`，消息含「不支持此版本」与 `4.2.2.13`，退出码 2，未开库、未硬套 |

验证期顺带修复 `WorkerDiagnostics.EndAsync`：写完 `end #W…` 行后未等待日志队列落盘，`WorkerDiagnosticsTests` 在 `DisposeAsync` 后立即读文件偶发缺结束行；补 `WorkerLog.Flush(TimeSpan.FromSeconds(2))` 后全量稳定通过（用户说明同步加一句）。

## 上传与落盘

16 路分块共 32 块（母本 `es-tool\pc-to-a1-chunked-upload.ps1`，专用钥 `es-tool\keys\a1-vb-upload`，状态收尾 `ALLDONE`）；服务端拼装后大小与 SHA-256 与 PC 逐字节一致；`sudo install -o ubuntu -g ubuntu -m 644` 装入 `/var/www/aoliao/voice-bridge/`；1.10.3 的 ZIP 与 Setup 保留未删；本轮分块与临时文件已清理。

## 清单

- URL：`https://iceland.de5.net/voice-bridge/latest.json`
- 大小：749 字节；SHA-256 `f328ae1d9f5affea1dd63c87eb09c0edf811c7e39d983e3c0dfb325b5c8f1d03`
- 字段严格 6 个、顺序 `version,publishedAt,url,sha256,size,notes`；`version=1.10.4`，`publishedAt=2026-12-26T21:06:33Z`，`size=92262743`，notes 244 字；**未加 `wechatSupport` 或任何第七字段**
- 备份：`latest.json.bak-1.10.3`（646 字节 / `475d73ca33e6fd5aa9ed48dfbe3114d7d9be5ceaebef976853da67aedd7404c7`，ubuntu:ubuntu 644）

## 首页

- `https://iceland.de5.net/` 36,971 字节 / `6274f3d06343030539a8092f637c5b4122635f3d27dff0645e6c0f7552b8244e`
- 4 处 `1.10.3` 改为 `1.10.4`，3 条链接全指 `V1.10.4`，`1.10.3` 残留 0 处；属主 `caddy:caddy` 644
- 备份：`index.html.bak-1103`（36,971 字节 / `12872f527252e168150dbb2d65fcba98101b0e8c46c50295c945522b5088f9c9`）

## 公网终验

| 项 | 结果 |
| --- | --- |
| 清单 | GET 200，749 字节，严格六字段，整字节哈希与服务端一致 |
| ZIP | 公网全量下载 92,262,743 字节，SHA-256 一致 |
| Setup | 公网全量下载 67,165,310 字节，SHA-256 一致 |
| 首页 | GET 200，36,971 字节，3 条链接全指 `V1.10.4`，`1.10.3` 残留 0 处 |
| GitHub Release | API 复核 id `498861246`、tag `v1.10.4`、非草稿/非预发布；两个资产均 `uploaded`，大小与本地一致 |
| README | 公开 raw 复核含 `V1.10.4` 与 `4.2.2.13`，旧支持带残留 0 处 |

临时下载文件已删除。

## 本机微信升级与实测

- 本机微信已从 4.2.1.57 用官网安装包升级到 4.2.2.13（`D:\Weixin\Weixin.exe`），升级前 4.2.1.57 与升级后 4.2.2.13 均完成只读探针；未发送微信消息、未修改微信设置；探针日志只保留计数与校验结果，无密钥、聊天内容、账号标识或联系人信息；临时诊断脚本在 `%TEMP%`，未入库。
- 本轮未安装 1.10.4 到本机长期运行副本，也未在 4.2.2.13 上重跑完整「收到语音→识别→合成→播报」听感链路（本轮验证为密钥提取 26/26 + C# 绑定 + Worker 浏览/消息会话）；完整 WPF 手点巡检与全新机器 Setup 安装/卸载未做。

## 回滚方法

- 线上：`latest.json.bak-1.10.3` → `/var/www/aoliao/voice-bridge/latest.json`（`sudo install -o ubuntu -g ubuntu -m 644`）；`index.html.bak-1103` → `/var/www/aoliao/index.html`（`sudo install -o caddy -g caddy -m 644`）。1.10.3 两包仍在同目录未删，链接立即可用。

## 过程坑

- 官方 4.2.2 安装包首次下载副本损坏（NSIS integrity check failed），必须核对大小/SHA-256/Authenticode 后重下；7z 静态解包内层失败，最终用官网静默安装完成升级。
- 升级后首次启动停在“进入微信”确认窗口，需点击进入主窗口、等待数据库加载后探针才通过（并非解密布局变化）。
- 含中文路径的 PowerShell 脚本在 Windows PowerShell 5.1 下必须保存为 UTF-8 BOM，或脚本内不写中文路径；本轮推送/Release 脚本改用 ASCII 与工作目录解决。
- 不要用 DeepAI 自带 git 推送；统一用 `C:\Program Files\Git\cmd\git.exe` + GCM 凭据（token 只在内存，未落盘）。
