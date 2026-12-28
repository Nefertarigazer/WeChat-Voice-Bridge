# 发版 1.10.5 证据汇总（2026-12-28）

## 版本与提交

| 项 | 值 |
| --- | --- |
| 版本 | 1.10.5 |
| 发布提交 | `a80ed7f20ef71df6ececa1e415131e453cea004c`（5 文件：`Directory.Build.props`、`src/VoiceBridge.App/ReleaseHistory.cs`、`README.md`、`docs/WORKLOG.md`、`docs/HANDOVER-CURRENT.md`；不含任务前已暂存的 `docs/TASK-MIMO-TTS.md`） |
| 附注标签 | `v1.10.5`（标签对象 `b0bbd2103cd21c9cf0683d0565f521eb1c35c3ff`，指向发布提交 `a80ed7f20ef71df6ececa1e415131e453cea004c`） |
| GitHub Release | id `500273779`「微信语音桥 1.10.5」，非草稿、非预发布，https://github.com/Nefertarigazer/WeChat-Voice-Bridge/releases/tag/v1.10.5 |
| 仓库同步 | 仅使用系统 Git `C:\Program Files\Git\cmd\git.exe`；`ls-remote` 复核远端 `master` = `a80ed7f20ef71df6ececa1e415131e453cea004c`、`refs/tags/v1.10.5` = `b0bbd2103cd21c9cf0683d0565f521eb1c35c3ff`。`docs/TASK-MIMO-TTS.md` 保持任务前 `A ` 状态，未进入任何提交。 |

本次发布内容为合成等待过程可见性改进，不宣称合成速度恢复秒级：

- 试听合成期间实时显示当前阶段与已等待秒数（等待响应、下载音频、准备播放、重试等）。
- 超时提示写明配置的秒数并标明阶段；重试显示 HTTP 状态码、第几次重试与等待时间。
- 应用日志新增合成分段计时（请求发出、响应头状态码、首个音频、下载完成、开始播放、播放完成、重试/超时），不记录消息正文与 API Key。
- Fish `s3-pro-free` 服务端实测响应头耗时约 21–38 秒，本版未改变服务端速度、默认模型或接口费用；微信支持范围保持 4.1.11–4.2.2.13。

## 测试与出包门禁

| 门禁 | 结果 |
| --- | --- |
| `scripts\Test.ps1 -Dotnet %TEMP%\wvb-sdk\sdk-tmp\dotnet.exe` | Release 构建 0 警告 / 0 错误；.NET **409/409 PASS**（trx total=409 executed=409 passed=409 failed=0）；Python **70/70 PASS** |
| `scripts\Verify-Source.ps1` | PASS（Static boundary and obvious-secret scan: PASS） |
| `scripts\Publish.ps1` | 输出到 `artifacts\win-x64-v1.10.5`；Clean-payload **PASS**（1,994 files，无 per-user data / live API key） |
| `scripts\Build-Installer.ps1` | Setup 编译成功；Clean-payload **PASS**（1,994 files） |

## 产物（PC = 服务端拼装 = 公网全量下载，三方一致）

| 文件 | 字节 | SHA-256 |
| --- | --- | --- |
| `WeChat-Voice-Bridge-V1.10.5-win-x64.zip` | 92,273,836 | `0d2b3312d5f9f3bea0ade42673ab96ef08fe060a4ce330328c52caa7b8787b78` |
| `WeChat-Voice-Bridge-V1.10.5-Setup.exe` | 67,181,877 | `2c6c5435e7785b5bac523179839e6de3b5e77e3a0b70aab393103d2bbaedefe9` |

包内 `WeChatVoiceBridge.exe` ProductVersion = `1.10.5+a80ed7f20ef71df6ececa1e415131e453cea004c`、FileVersion `1.10.5.0`；Setup FileVersion/ProductVersion = `1.10.5`。哈希用 Python hashlib 分块流式实算。

## 上传与落盘

16 路分块共 32 块（`pc-to-a1-chunked-upload.ps1`、专用钥仅在脚本内存中使用，状态收尾 `ALLDONE`）；A1 服务端按 part00–part15 顺序拼装后大小与 SHA-256 与 PC 逐字节一致，`sudo install -o ubuntu -g ubuntu -m 644` 装入 `/var/www/aoliao/voice-bridge/`。1.10.4 的 ZIP 与 Setup 保留未删；分块、临时目录与本地暂存已清理。

## 清单

- URL：`https://iceland.de5.net/voice-bridge/latest.json`
- 大小：**759 字节**；SHA-256 `9c997a7d41c72893146247aa6aa494d6cd526a6f2b81edaf8dc9c29eb3b4966a`
- 字段严格 6 个、顺序 `version,publishedAt,url,sha256,size,notes`；`version=1.10.5`，`publishedAt=2026-12-28T02:52:46Z`，`url=https://iceland.de5.net/voice-bridge/WeChat-Voice-Bridge-V1.10.5-win-x64.zip`，`size=92273836`，notes 182 字；**未加 `wechatSupport` 或任何第七字段**
- 备份：`latest.json.bak-1.10.4`（749 字节 / `f328ae1d9f5affea1dd63c87eb09c0edf811c7e39d983e3c0dfb325b5c8f1d03`，`ubuntu:ubuntu` 644）

## 首页

- `https://iceland.de5.net/` **36,971 字节** / SHA-256 `cb718598f1ae4b271ebd1b5923789acb61eda57b61a31c850f944bd113b7f664`
- 4 处旧版本字样改为 1.10.5，3 条下载链接（导航、安装包按钮、ZIP 按钮）全指 `V1.10.5`，`当前版本 1.10.5`，旧 `1.10.4` 残留 0 处；属主 `caddy:caddy` 644
- 备份：`index.html.bak-1104`（36,971 字节 / `6274f3d06343030539a8092f637c5b4122635f3d27dff0645e6c0f7552b8244e`，`caddy:caddy` 644）

## 公网终验

| 项 | 结果 |
| --- | --- |
| 清单 | GET 200，759 字节，整字节哈希与服务端一致；严格六字段；版本 1.10.5、publishedAt/size/sha256 正确；notes 182 字中文正常 |
| 下载页 | GET 200，36,971 字节 / `cb718598…b7f664`；3 条链接全指 `V1.10.5`；旧版本残留 0 处 |
| 分发站 ZIP | HEAD 200 `application/zip`；公网全量下载 92,273,836 字节，SHA-256 一致（0.49 s） |
| 分发站 Setup | HEAD 200 `application/octet-stream`；公网全量下载 67,181,877 字节，SHA-256 一致（0.44 s） |
| GitHub Release | API 复核 id `500273779`、tag `v1.10.5`、name「微信语音桥 1.10.5」、非草稿/非预发布；两个资产均 `uploaded`，大小与本地一致 |
| GitHub 资产直链 | Setup 与 ZIP 两个 `browser_download_url` 全量下载字节数与 SHA-256 均一致（4.19 s / 7.01 s） |
| README | 公开 raw 复核含应用版本徽章 `1.10.5`、`V1.10.5` 两条链接（共 4 处）、微信支持范围 4.2.2.13，旧 `1.10.4` 残留 0 处 |

最终核验脚本输出 `FINAL_PUBLIC_VERIFY_OK`，三处（GitHub Release、下载页、latest.json）版本与下载链接一致，双包直链可下载且哈希一致。

## 本机运行副本升级与确认

- 旧宿主 pid `73612`（1.10.4+d1a5718）已通过界面关闭按钮正常退出（无强杀）。
- 将 `artifacts\win-x64-v1.10.5` 用 robocopy /MIR 原地升级到长期运行副本 `artifacts\win-x64-v1.5.1`；部署后 exe ProductVersion = `1.10.5+a80ed7f20ef71df6ececa1e415131e453cea004c`、FileVersion `1.10.5.0`；对部署目录重新执行 `Assert-CleanPayload` **PASS**（1,994 files）。
- 新宿主 pid `131224` 在 Session 1 启动并保持运行：UIA 确认主窗口出现且显示「已更新到 v1.10.5」「语音合成进度与超时提示更清楚」更新说明；已点「知道了」关闭说明并将窗口最小化；进程 Responding=True。
- `%LOCALAPPDATA%\WeChatVoiceBridge\release-notes-seen.json` 记为 `"1.10.5"`。`settings.json` 由应用正常关闭/收起时回写（当前 SHA-256 `F4CC9C794D651387A22A3196E8A46C82A0E185DFEF5137EF2524617AE650DD61`，发版检查时为 `9496E77A…C52E25`）；回读配置：`TimeoutSeconds=45`、模型 `s3-pro-free`、1 个语音服务、1 个音色、联系人配置计数 0、试听文本为空。`fish-keys.dpapi` SHA-256 保持 `1F2F7A6A…BF75DA` 未变。未修改微信数据、联系人配置、凭据、FlClash/TUN/系统代理。

## 回滚方法

- 线上清单：`latest.json.bak-1.10.4` → `/var/www/aoliao/voice-bridge/latest.json`（`sudo install -o ubuntu -g ubuntu -m 644`）。
- 首页：`index.html.bak-1104` → `/var/www/aoliao/index.html`（`sudo install -o caddy -g caddy -m 644`）。
- 1.10.4 两包仍在 `/var/www/aoliao/voice-bridge/` 未删，回滚后链接立即可用；本机运行副本如需回退可重新解压 1.10.4 ZIP 或从旧 payload 恢复。

## 未验证与说明

- 未做完整 WPF 手点巡检、全新机器上运行 Setup.exe 安装向导/卸载实测；本轮本机升级走 payload 原地更新，启动确认由 UIA 与进程检查完成。
- 本轮未重新做真实 Fish 合成试听（1.10.5 合成代码与已实测的 `d1a5718` 相同；上一轮已实测短句 29.1 秒完成、进度逐阶段刷新、252 字 45.0 秒按配置超时并显示配置秒数）。
