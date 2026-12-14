# 发版 1.10.2 证据汇总（2026-12-14）

## 版本与提交

| 项 | 值 |
| --- | --- |
| 版本 | 1.10.2 |
| 诊断与修复提交 | `ec64300`（34 文件，+3,140 / −272） |
| 发布提交 | `d1f46a35dea3af8a03e35f9a9333096fbd858d8b` |
| 标签 | `v1.10.2`（对象 `9d1368ac5e0ef8b7fa9c9abed61ee103c459e216`） |
| GitHub Release | id `481668768`，非草稿、非预发布 |

## 产物（PC = 服务端 = 公网全量下载）

| 文件 | 字节 | SHA-256 |
| --- | --- | --- |
| `WeChat-Voice-Bridge-V1.10.2-win-x64.zip` | 92,436,321 | `cd0c5155289ccaa2feaf89d54889b7c33eba9bb7eb1539b77f5a62c481543cbd` |
| `WeChat-Voice-Bridge-V1.10.2-Setup.exe` | 67,268,367 | `abab8529c239c43a9ebb162e1dc184063c7d1d8c2b25db093ff7368d4cab25e7` |

包内 `WeChatVoiceBridge.exe` ProductVersion = `1.10.2+ec64300bb6fcf72285f07d19fb12cc9ec3c2bb91`；`Assert-CleanPayload` PASS（2,019 文件）。

## 验证

| 门禁 | 结果 |
| --- | --- |
| `scripts\Test.ps1`（Release） | 0 警告 / 0 错误，.NET **403/403 PASS**，Python **66 PASS**（43 项既有 SQLCipher 跳过） |
| `scripts\Verify-Source.ps1` | PASS |
| `tests\wx-multi\test_audited_wechat_keys.py` | `ALL SELF-CHECKS PASSED (59 checks)` |

版本号改为 1.10.2 后已全量复跑，结果同上。

## 清单

- URL：`https://iceland.de5.net/voice-bridge/latest.json`
- 大小：785 字节；SHA-256 `1a1c9064783b103120f3de954cdc6302c0125b168514637bf51e9236e5e708d5`
- 字段严格 6 个、顺序 `version,publishedAt,url,sha256,size,notes`；`version=1.10.2`，`publishedAt=2026-12-14T13:40:00Z`，`size=92436321`，notes 206 字；**未加 `wechatSupport`**
- 备份：`latest.json.bak-1.10.1`（676 字节 / `4bc9856e90b9388cd4006f6ed733460dda7f0775b4f862c379323b5144cbc00a`）

## 首页

- `https://iceland.de5.net/` 36,971 字节 / `daec3a22d00979c99494a5f60a59356289307639b1ef655c6a1e98059a65b467`
- 3 条链接全指 `V1.10.2`，`V1.10.1` 残留 0 处；属主 `caddy:caddy` 644
- 备份：`index.html.bak-1101`

## 公网终验

| 项 | 结果 |
| --- | --- |
| 清单 | 200，785 字节，6 字段，整字节哈希与服务端一致 |
| ZIP | 全量下载 92,436,321 字节，SHA-256 一致 |
| Setup | HEAD 200，`Content-Length` 67,268,367 一致 |
| 首页 | 200，3 条链接全指 1.10.2 |

## 修复内容

1. `ContactIndex` 对 `set` 求哈希抛 `TypeError: unhashable type: 'set'`（`contact_index.py:22`）。
2. `SnapshotBusy` 直接终止启动（`wechat_adapter.py:727`），改为重试。
3. `None` 上取 `rules[0]`。
4. `ObserveDeath` 的守卫用 `IsOver`（进程退出时为真），把「死因」整行拦住——`died #` 行从不出现的原因。
5. `SessionController.SuperviseAsync` 的 `finally` 中 `await producer` 的 `catch ... when (!IsExpected)` 对预期异常过滤为 false 而重抛，导致 `Set(BridgeState.Error/Idle)` 永不执行，会话卡在 Stopping。

日志丰富化：`spawn`/`beat`/`phase=<stage>`/`died`/`end`/`drained`/`warn`、真实退出码（句柄读取）、`scan`/`verify` 统计、`database-busy`、`error-packet`、`protocol-rejected`、`timeout` 计数；`worker.log` 逐行追加、启动轮转 `.1–.3`、应用日志不裁剪；Python 侧 45 秒看门狗写全线程栈。解密掩码、偏移与 PBKDF2 参数一处未改（已逐项核对）。

## 过程坑

- **不要用 DeepAI 自带 git 推送**：`credential.helper=helper-selector` 会弹 `git-credential-helper-selector.exe` 无限等待，代理关闭时 `git-remote-https` 停在 CloseWait。改用 `C:\Program Files\Git\cmd\git.exe` 几秒完成。
- 管道传输中文会被 ANSI 破坏：含中文的脚本/正文先落文件再 `scp`/读文件，远端脚本 ASCII-only。
- `$home` / `$HOME` 是只读自动变量，PowerShell 里不能当普通变量。
- `TestSupport` 的重定向必须显式触发，否则探针 stderr 会写进用户自己的 `worker.log`。

## 未验证

- 4.2.1.53 上完整「微信收到语音 → 识别 → 合成 → 播报」端到端听感。
- 完整 WPF 界面手点。
- 全新机器 Setup 安装 / 卸载。
- 真实崩溃复现：本轮以探针程序（segv/abort/crash/thread/thread-exception）验证诊断链路。
- `MASTER_CFG_PROFILES` 在 4.2.1.53 仍取不到主密钥（已知限制，未修）。
