# 微信语音桥 1.10.1 发布报告

发布时间：2026-12-13（清单 `publishedAt=2026-12-13T17:17:48Z`）。本报告只写实际测量到的结果；未验证项在末尾单独列出。

## 1. 版本与源码

| 项目 | 值 |
| --- | --- |
| 版本 | **1.10.1**（上一线上版本 1.10.0） |
| 发布提交 | `2ff5ad6be30ccf4d434226856ab2e4cf546ccb85`（`master`，本地与远端一致） |
| 提交说明 | 发布 1.10.1：README 版本徽章与下载直链改到 1.10.1 |
| 附注标签 | `v1.10.1`，标签对象 `5e18377b9ef9d6d87c37deb88945370b5bda89ae`，指向上述提交 |
| 公开仓库 | https://github.com/Nefertarigazer/WeChat-Voice-Bridge |

`docs/TASK-MIMO-TTS.md` 是任务前已暂存的文档，未修改、未纳入任何发布提交；本轮所有提交均用路径限定。

## 2. 产物与校验值

| 文件 | 大小（字节） | SHA-256 |
| --- | ---: | --- |
| `WeChat-Voice-Bridge-V1.10.1-win-x64.zip` | 92,235,999 | `95b76e0c9656b06cbc41cbae84b848b64130e5c1be126fb51e0dc1f386d2d69e` |
| `WeChat-Voice-Bridge-V1.10.1-Setup.exe` | 67,148,648 | `509f6dd87f416a9af24eaa03c2ac10f8217d9810781d1de69be31e49d425d8bc` |

- Setup 元数据：ProductVersion = `1.10.1`，FileVersion = `1.10.1`；包内 `WeChatVoiceBridge.exe` 的 ProductVersion 为 `1.10.1+2ff5ad6be30ccf4d434226856ab2e4cf546ccb85`，即由本次发布提交构建。
- ZIP 完整性：1,996 个条目 / 1,993 个文件，与发布目录逐字节一致；包内 `worker\audited_wechat_keys.py` 的支持上界为 `max_version=(4, 2, 1, 53)`，可选 `MASTER_CFG_PROFILES` 仍为 `(4, 2, 0, 52)`，与源码一致。
- 构建校验：Release 构建 0 警告 0 错误；.NET 384/384 通过（trx `total=384 executed=384 passed=384 failed=0 notExecuted=0`）；Python 55 项（13 通过 + 42 项既有 SQLCipher 跳过）；发布目录通过 `Assert-CleanPayload.ps1`。

## 3. 上传与服务器落盘

- PC → A1 使用 16 路分块上传（共 32 块，2 轮 + 3 块补传），服务端按序拼装后重新计算：
  - ZIP：92,235,999 字节，`95b76e0c…f386d2d69e`，与 PC 一致。
  - Setup：67,148,648 字节，`509f6dd8…49d425d8bc`，与 PC 一致。
- 安装到 `/var/www/aoliao/voice-bridge/`，权限 `ubuntu:ubuntu 644`；1.10.0 的两个文件保留未删。上传用的分块与重组目录（`~/vb-stage/*.part*`、`~/vb-reassemble/`）已清理。

## 4. 更新清单（严格六字段）

公网地址：https://iceland.de5.net/voice-bridge/latest.json

```json
{
  "version": "1.10.1",
  "publishedAt": "2026-12-13T17:17:48Z",
  "url": "https://iceland.de5.net/voice-bridge/WeChat-Voice-Bridge-V1.10.1-win-x64.zip",
  "sha256": "95b76e0c9656b06cbc41cbae84b848b64130e5c1be126fb51e0dc1f386d2d69e",
  "size": 92235999,
  "notes": "微信 Windows 支持范围扩到 4.1.11 至 4.2.1.53：微信升级到 4.2.1.53 后也能直接用，不必等适配。4.2.1.53 已在真机实测（本机账号 26 个数据库全部通过 page1 HMAC 校验，加密布局、掩码与各项偏移和 4.2.0.13 / 4.2.0.52 / 4.2.0.53 一致）；范围内其他小版本按同一套布局直接放行，高于 4.2.1.53 的版本仍会提示更新语音桥。"
}
```

- 字段集合复读结果：`version`、`publishedAt`、`url`、`sha256`、`size`、`notes`，**恰好 6 个**，顺序一致；**未新增任何字段**（`wechatSupport` 不存在）。
- 公网独立 GET：HTTP 200，676 字节；下载字节 SHA-256 `4bc9856e90b9388cd4006f6ed733460dda7f0775b4f862c379323b5144cbc00a`，与服务端文件一致。
- 旧清单备份：`latest.json.bak-1.10.0`（510 字节，SHA-256 `4f863fee2ce8ff72b58a73cdefc3c6d02a359ef03efdd17e51c044891d829dc2`，内容为 1.10.0，`publishedAt=2026-12-03T13:33:53Z`）。

## 5. 官网下载页

- `https://iceland.de5.net/` 已切换：顶部导航、安装包按钮、ZIP 按钮 3 个链接全部指向 `V1.10.1`，页面「当前版本」显示 1.10.1。
- 公网 GET 200，36,971 字节，SHA-256 `ab8059d065d38d7f2cd0d7fac5389a51f85ab67c365bb0fadd586f0cfcd29e92`；页面内 `V1.10.0` 残留 0 处。旧页备份 `index.html.bak-1101`（属主 `caddy:caddy`，644）。
- 切换方式：本地改版后上传，服务器用 `sudo install -o caddy -g caddy -m 644` 落位，保留原属主与权限。

## 6. 公网全量复核

- 从公开 HTTPS 地址完整下载（单流全量，非 Range 抽样）两个产物并重算哈希：
  - ZIP：92,235,999 字节，`95b76e0c9656b06cbc41cbae84b848b64130e5c1be126fb51e0dc1f386d2d69e`（5.1 秒）。
  - Setup：67,148,648 字节，`509f6dd87f416a9af24eaa03c2ac10f8217d9810781d1de69be31e49d425d8bc`（4.3 秒）。
- 两包 HEAD 均 HTTP 200，`Content-Length` 分别为 92,235,999 与 67,148,648；ZIP `Content-Type: application/zip`。
- 结论：公网实际下发内容与清单、本地构建完全一致。

## 7. GitHub Release

- 地址：https://github.com/Nefertarigazer/WeChat-Voice-Bridge/releases/tag/v1.10.1
- 标题：微信语音桥 1.10.1；tag `v1.10.1` 指向 `2ff5ad6`；非草稿、非预发布（release id `480637553`）。
- 资产（API 复核均为 `uploaded`，大小与本地一致）：
  - `WeChat-Voice-Bridge-V1.10.1-Setup.exe` — 67,148,648 字节
  - `WeChat-Voice-Bridge-V1.10.1-win-x64.zip` — 92,235,999 字节
- Release 说明包含更新内容（微信 4.2.1.53 适配、真机实测、范围内其他小版本放行）、官网下载链接、运行环境 `4.1.11 – 4.2.1.53` 与两份 SHA-256。

## 8. 回滚

- 清单：把 `/var/www/aoliao/voice-bridge/latest.json.bak-1.10.0` 覆盖回 `latest.json`（属主 `ubuntu:ubuntu`，644）。
- 首页：把 `/var/www/aoliao/index.html.bak-1101` 覆盖回 `index.html`（属主 `caddy:caddy`，644）。
- 1.10.0 的 ZIP 与 Setup 仍在同一目录，回滚后链接立即可用。

## 9. 未验证项（照实标注）

- 未在 4.2.1.53 上做完整的「微信收到语音 → 语音桥识别 → 合成 → 播报」端到端听感验证（适配轮只验证了密钥提取 26/26 与 Worker 浏览/消息会话）。
- 未在完整 WPF 界面上逐项手点走查（自动化与离屏测试覆盖了门禁、绑定与 Worker 协议）。
- 未在全新 Windows 机器上实际执行 Setup 的安装与卸载流程。
- 4.2.1.53 上可选 `MASTER_CFG_PROFILES` 仍取不到主密钥（`global_config` 指针链解析失败），本版未修，属已知限制；上界保持 4.2.0.52。
