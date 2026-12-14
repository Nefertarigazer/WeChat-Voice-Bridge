# 发版 1.10.3 证据汇总（2026-12-14）

## 版本与提交

| 项 | 值 |
| --- | --- |
| 版本 | 1.10.3 |
| 修复提交 | `675e3b15289b05c1c35b99ad3b972d317d64db9b`（5 文件：`worker/worker_log.py`、`worker/main.py`、`worker/contact_index.py`、`tests/python/test_worker_log.py`、`tests/python/test_contact_index.py`） |
| 发布提交 | `3edaddefeebc80106378516c3ed7b451444cb911`（3 文件：`Directory.Build.props`、`src/VoiceBridge.App/ReleaseHistory.cs`、`README.md`） |
| 标签 | `v1.10.3`（附注标签对象 `c6bc93a078a65367f86ccbeb2c0bfca39073efd9`，指向发布提交） |
| GitHub Release | id `482166406`，非草稿、非预发布，https://github.com/Nefertarigazer/WeChat-Voice-Bridge/releases/tag/v1.10.3 |

两个源码提交均不含 `docs/TASK-MIMO-TTS.md`（任务前已暂存的 Ao 文件，全程未动）。全部GitHub推送用系统 git `C:\Program Files\Git\cmd\git.exe`，未用 DeepAI 自带 git（其 `credential.helper=helper-selector` 会卡死）；`ls-remote` 复核远端 HEAD = `3edaddefeebc80106378516c3ed7b451444cb911`、标签对象一致。

## 产物（PC = 服务端拼装 = 公网全量下载，三方一致）

| 文件 | 字节 | SHA-256 |
| --- | --- | --- |
| `WeChat-Voice-Bridge-V1.10.3-win-x64.zip` | 92,262,331 | `3f53076e7487de720e19bf41c300bfc667474114f0910e461a2309f5bc8adbd4` |
| `WeChat-Voice-Bridge-V1.10.3-Setup.exe` | 67,165,051 | `892131eff2fcd4987068eeef51ca925d3f2bcbf566345bf5ab864ae74fc10870` |

包内 `WeChatVoiceBridge.exe` ProductVersion = `1.10.3+3edaddefeebc80106378516c3ed7b451444cb911`、FileVersion `1.10.3.0`；`Assert-CleanPayload` PASS（Publish 输出 1,994 files，两道门禁均过）。哈希用 Python hashlib 分块流式实算。

## 验证

| 门禁 | 结果 |
| --- | --- |
| `scripts\Test.ps1`（Release，升版前后各一遍） | 构建 0 警告 / 0 错误，.NET **403/403 PASS**，Python **70/70 PASS** |
| `scripts\Verify-Source.ps1` | PASS |
| `tests\wx-multi\test_audited_wechat_keys.py`（内置 Python） | `ALL SELF-CHECKS PASSED (59 checks)` |

## 上传与落盘

16 路分块共 32 块（母本 `es-tool\pc-to-a1-chunked-upload.ps1`，专用钥 `es-tool\keys\a1-vb-upload`，状态文件收尾 `ALLDONE`）；服务端拼装后大小与 SHA-256 与 PC 逐字节一致；`sudo install -o ubuntu -g ubuntu -m 644` 装入 `/var/www/aoliao/voice-bridge/`；1.10.2 的 ZIP 与 Setup 保留未删；本轮分块文件已清理。

## 清单

- URL：`https://iceland.de5.net/voice-bridge/latest.json`
- 大小：646 字节；SHA-256 `475d73ca33e6fd5aa9ed48dfbe3114d7d9be5ceaebef976853da67aedd7404c7`
- 字段严格 6 个、顺序 `version,publishedAt,url,sha256,size,notes`；`version=1.10.3`，`publishedAt=2026-12-14T19:17:10Z`，`size=92262331`，notes 133 字；**未加 `wechatSupport` 或任何第七字段**
- 备份：`latest.json.bak-1.10.2`（785 字节 / `1a1c9064783b103120f3de954cdc6302c0125b168514637bf51e9236e5e708d5`，ubuntu:ubuntu 644）

## 首页

- `https://iceland.de5.net/` 36,971 字节 / `12872f527252e168150dbb2d65fcba98101b0e8c46c50295c945522b5088f9c9`
- 3 条链接全指 `V1.10.3`，`1.10.2` 残留 0 处；属主 `caddy:caddy` 644
- 备份：`index.html.bak-1102`（36,971 字节 / `daec3a22d00979c99494a5f60a59356289307639b1ef655c6a1e98059a65b467`）

## 公网终验

| 项 | 结果 |
| --- | --- |
| 清单 | GET 200，646 字节，严格六字段，整字节哈希与服务端一致 |
| ZIP | 公网全量下载 92,262,331 字节，SHA-256 一致 |
| Setup | 公网全量下载 67,165,051 字节，SHA-256 一致 |
| 首页 | GET 200，36,971 字节，3 条链接全指 1.10.3，1.10.2 残留 0 处 |

临时下载文件已删除。

## 本机安装与实测

- 关掉旧宿主 pid 17340（`CloseMainWindow` 正常退出）；1.10.3 payload（`artifacts\win-x64-v1.10.3`）用 robocopy /MIR 原地升级到长期运行副本目录 `artifacts\win-x64-v1.5.1`（退出码 3，正常）；桌面快捷方式指向该目录，并用 `scripts\Install-DesktopShortcut.ps1 -InstallDirectory artifacts\win-x64-v1.5.1` 重新落位确认。副本内 exe 复核：ProductVersion `1.10.3+3edadde…`；`worker\main.py` 含 `waiting("receive")`、`worker_log.py` 含 `def waiting`。
- 新宿主 pid 8012，2026-12-14 20:20:13 启动，路径 `artifacts\win-x64-v1.5.1\WeChatVoiceBridge.exe`。关掉更新说明（`CloseNotesButton`），点「开始」（`StartButton`）开启真实监听（微信 4.2.1.53 运行中，2 个已选联系人）。
- 监听证据（`%LOCALAPPDATA%\WeChatVoiceBridge\worker.log`）：

```
2026-12-14 20:21:32 spawn #W2 listen pid=33140 script=main.py standing=job python=3.12.10 host=1.10.3.0 bits=64 os=10.0.22631.0 lost=0 trims=0
2026-12-14 20:21:33 [W2 0.0s] worker start pid=33140 python=3.12.10 tag=W2
2026-12-14 20:21:37 [W2 4.1s] scan pid=18980 candidates=70 needles=2 blobs=203 rejected node=0 config=1 blob=2 read-failed=0 ms=4015
2026-12-14 20:21:37 [W2 4.1s] key-scan done shards=4 keys=5 ms=4030
2026-12-14 20:22:02 beat #W2 listen … uptime=30.0s
...（beat 每 30s 一行，…180.0s / 210.0s / 240.0s / 270.0s / 300.0s / 330.0s / 360.0s / 390.0s）…
2026-12-14 20:28:16 [W2 403.5s] stopped after 403.5s
2026-12-14 20:28:16 end #W2 listen reason=none exit=0 uptime=403.6s forced=False died=false
```

  观察时长 **403.5 秒**（远超旧版 45 秒误杀线与要求的 180 秒），全程无 `died`、无 `exited-unexpectedly`，停止为点了「停止」的正常退出（exit=0）。对照 1.10.2 同日崩溃：`19:26:53 died #W2 listen exit=1 during=poll uptime=45.2s` + `Timeout (0:00:45)!` 于 `receive()`。
- 浏览联系人：启动时 browse #B2（20:20:16 `spawn … host=1.10.3.0` → scan/key-scan 正常 → `end exit=0 died=false`）；停止监听后打开「添加联系人」选人页，搜索框可输入、结果列表返回、点取消正常关闭选人页，全程无异常行。
- 实测后重新点「开始」恢复监听：`20:30:23 spawn #W3 listen … host=1.10.3.0`，beat 正常，宿主 pid 8012 保持运行、监听保持开启（当前状态）。
- 设置与音色未丢失：`settings.json` 仍含 2 个已选联系人、8 个联系人配置、5 个音色库条目、1 个服务；`fish-key.dpapi`/`fish-keys.dpapi` mtime 未变。`settings.json` 本体被应用自身在开始监听时正常回写（11,259→11,258 字节，内容完整）；`release-notes-seen.json` = `"1.10.3"`。

## 修复内容（1.10.3）

1. 看门狗误杀：`worker_log.watchdog()` 改为每个工作阶段（`phase()`）重新计时、阻塞在宿主输入上时（新增 `waiting()`，`main.py` 两处 `receive()` 前）暂停；真卡死仍写全线程栈并退出。
2. `SnapshotBusy` 未绑定模块全局导致 `NameError` 掩盖原异常：模块级占位类 + `main()` 惰性导入后绑定真类。
3. 联系人索引单行降级：单行无法建倒排只跳过该行关键词索引（条目仍在空查询结果），记 `grams row=`/`unindexed-rows=`。

解密掩码、偏移与 PBKDF2 参数一处未改（修复 diff 已逐项核对，见 WORKLOG 未提交节）。

## 回滚方法

- 线上：`latest.json.bak-1.10.2` → `/var/www/aoliao/voice-bridge/latest.json`（`sudo install -o ubuntu -g ubuntu -m 644`）；`index.html.bak-1102` → `/var/www/aoliao/index.html`（`sudo install -o caddy -g caddy -m 644`）。1.10.2 两包仍在同目录未删，链接立即可用。
- 本机：运行副本 `artifacts\win-x64-v1.5.1` 已原地覆盖为 1.10.3，无现成 1.10.2 payload 目录；回退需重新解压 `artifacts\WeChat-Voice-Bridge-V1.10.2-win-x64.zip` 到该目录（或走应用内更新回退通道）。

## 过程坑

- **不要用 DeepAI 自带 git 推送**：`credential.helper=helper-selector` 会弹 `git-credential-helper-selector.exe` 无限等待。改用 `C:\Program Files\Git\cmd\git.exe`（GCM 已有凭据）几秒完成；禁止裸写 `git push`。
- 发布不走 PROJECT-BRIEF §3 的 muse-call 旧通道，走 1.10.1/1.10.2 的直达链路（分块上传 + 清单六字段 + 系统 git + GitHub API Release）。
- 含中文的脚本先落 UTF-8（BOM）文件再执行；远端脚本 ASCII-only；大文件哈希用 Python hashlib 流式。

## 未验证

- 端到端听感：微信收到语音 → 识别 → 合成 → 播报的真人听感本轮未做，明说未验证。
- 完整 WPF 界面手点巡检未做；全新机器 Setup 安装/卸载未做（本机运行副本由 payload 原地升级，未走 Setup 向导；两个官方包已公网全量下载验哈希）。
- `#B3 set_iterator` 触发条件当前代码+数据无法复现（结论只到「无法复现」，若复发看 `grams row=`/`unindexed-rows=` 行）。
- `MASTER_CFG_PROFILES` 在 4.2.1.53 仍取不到主密钥（已知限制，未修）。
