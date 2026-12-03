# 微信语音桥 1.10.0 发布报告

发布时间：2026-12-03（UTC+8）。本报告只写实际测量到的结果；未验证项在末尾单独列出。

## 1. 版本与源码

| 项目 | 值 |
| --- | --- |
| 版本 | **1.10.0**（上一线上版本 1.9.0） |
| 发布提交 | `e8c10188d37b5b4ac6e60e96d163d36ff7df357f`（`master`，本地与远端一致） |
| 提交说明 | 升至 1.10.0：Fish 模型目录动态获取发版 |
| 附注标签 | `v1.10.0`，标签对象 `b91fc066a68738451f2ce53aa7cc5a81a9ff2080`，指向上述提交 |
| 公开仓库 | https://github.com/Nefertarigazer/WeChat-Voice-Bridge |

`docs/TASK-MIMO-TTS.md` 是任务前已暂存的文档，未修改、未纳入任何发布提交。

## 2. 产物与校验值

| 文件 | 大小（字节） | SHA-256 |
| --- | ---: | --- |
| `WeChat-Voice-Bridge-V1.10.0-win-x64.zip` | 92,235,707 | `cfc3a68fb9fef761466c80bb4b96386a7cf49dad52ec7b11155ffd60e46ddbc4` |
| `WeChat-Voice-Bridge-V1.10.0-Setup.exe` | 67,152,523 | `0de722c9f1532b0a5e2f7e7f49d38c4aee44622726f52e86db7c76f0bd454aef` |

- Setup 元数据：ProductVersion = `1.10.0`，FileVersion = `1.10.0`（Inno Setup 编译成功，41.4 秒）。
- ZIP 完整性：解包 1,993 个文件；抽查 `WeChatVoiceBridge.exe`、`worker\main.py`、`runtime\python\python.exe`，与发布目录逐字节一致。
- 构建校验：Release 构建 0 警告 0 错误；.NET 383/383 通过（trx total=383、executed=383、passed=383、failed=0、skipped=0）；Python 55 项（13 通过 + 42 既有 SQLCipher 跳过）；wx-multi 58/58；`Verify-Source.ps1` PASS；发布目录通过 `Assert-CleanPayload.ps1`。

## 3. 上传与服务器落盘

- PC → A1 使用 16 路分块上传（共 32 块，3 轮补齐），服务端按序拼装后重新计算：
  - ZIP：92,235,707 字节，`cfc3a68f…e46ddbc4`，与 PC 一致。
  - Setup：67,152,523 字节，`0de722c9…bd454aef`，与 PC 一致。
- 安装到 `/var/www/aoliao/voice-bridge/`，权限 `ubuntu:ubuntu 644`；1.9.0 的两个文件保留未删。

## 4. 更新清单（严格六字段）

公网地址：https://iceland.de5.net/voice-bridge/latest.json

```json
{
  "version": "1.10.0",
  "publishedAt": "2026-12-03T13:33:53Z",
  "url": "https://iceland.de5.net/voice-bridge/WeChat-Voice-Bridge-V1.10.0-win-x64.zip",
  "sha256": "cfc3a68fb9fef761466c80bb4b96386a7cf49dad52ec7b11155ffd60e46ddbc4",
  "size": 92235707,
  "notes": "Fish Audio 模型列表改为动态获取：自动合并官方在售、接口接受与已退役模型，厂商新增或下架模型不必等软件更新；退役模型不再出现在新的选择列表，已保存的旧模型仍会保留。"
}
```

- 公网独立 GET：HTTP 200，`Content-Type: application/json`，`Cache-Control: no-cache`，510 字节。
- 字段集合复读结果：`version`、`publishedAt`、`url`、`sha256`、`size`、`notes`，恰好 6 个，顺序一致。
- 下载字节 SHA-256：`4f863fee2ce8ff72b58a73cdefc3c6d02a359ef03efdd17e51c044891d829dc2`，与服务端文件一致。
- 旧清单备份：`latest.json.bak-1.9.0`（内容为 1.9.0，`publishedAt=2026-12-02T00:06:00Z`）。

## 5. 官网下载页

- `https://iceland.de5.net/` 已切换：顶部导航、安装包按钮、ZIP 按钮 3 个链接全部指向 `V1.10.0`；页面「当前版本」显示 1.10.0。
- 公网 GET 200，36,971 字节，页面内无 1.9.0 残留；旧页备份 `index.html.bak-1100`。

## 6. 公网全量复核

- 从公开 HTTPS 地址按 16 路 Range 完整下载两个产物并重新拼装、重算哈希：
  - ZIP：92,235,707 字节，`cfc3a68fb9fef761466c80bb4b96386a7cf49dad52ec7b11155ffd60e46ddbc4`（85.4 秒）。
  - Setup：67,152,523 字节，`0de722c9f1532b0a5e2f7e7f49d38c4aee44622726f52e86db7c76f0bd454aef`（33.0 秒）。
- 两包 HEAD 均 HTTP 200，`Content-Length` 分别为 92,235,707 与 67,152,523；ZIP `Content-Type: application/zip`。
- 结论：公网实际下发内容与清单、本地构建完全一致。

## 7. GitHub Release

- 地址：https://github.com/Nefertarigazer/WeChat-Voice-Bridge/releases/tag/v1.10.0
- 标题：微信语音桥 1.10.0；tag `v1.10.0` 指向 `e8c1018`；非草稿、非预发布。
- 资产（API 复核均为 `uploaded`，大小与本地一致）：
  - `WeChat-Voice-Bridge-V1.10.0-Setup.exe` — 67,152,523 字节
  - `WeChat-Voice-Bridge-V1.10.0-win-x64.zip` — 92,235,707 字节
- Release 说明包含更新内容、官网下载链接、运行环境与两份 SHA-256。

## 8. 回滚

- 清单：把 `/var/www/aoliao/voice-bridge/latest.json.bak-1.9.0` 覆盖回 `latest.json`。
- 首页：把 `/var/www/aoliao/index.html.bak-1100` 覆盖回 `index.html`（属主 `caddy:caddy`，644）。
- 1.9.0 的 ZIP 与 Setup 仍在同一目录，回滚后链接立即可用。

## 9. 未验证项（照实标注）

- 未用真实 Fish Audio API Key 发起实际合成；动态目录的端到端出声仍待真实 Key 验证。
- 未在完整 WPF 界面上逐项手点走查（自动化与离屏测试覆盖了模型合并、旧值保留、缓存与回退路径）。
- 未等待真实 24 小时观察缓存过期后的刷新行为。
- 未在全新 Windows 机器上实际执行 Setup 的安装与卸载流程。
