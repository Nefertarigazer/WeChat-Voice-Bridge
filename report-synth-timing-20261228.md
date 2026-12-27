# 语音合成耗时异常诊断、日志/进度改进与本机验收报告（2026-12-28）

## 结论摘要

- **单条短句约 100 秒的等待点在 Fish Audio 服务端，不在本机网络、代理或客户端请求构造**：真实 `s3-pro-free` 请求的响应头 `Server-Timing` 显示 Cloudflare Worker 耗时（`cfWorker;dur`）约 **21–38 秒**才返回响应头，随后首个音频体字节在 5–10 ms 内到达、整包下载约 1–11 秒。更换音色、调整 `latency`/`normalize`、切换 mp3/wav/pcm、直连与经系统代理，服务端耗时均在 20 秒以上；错误 Key 的 401 仅约 0.6–0.7 秒。客户端 Fish 请求代码自 1.9.0 未改，Fish 官方文档也注明 `s3-pro-free` 是 fair-use 限定的免费测试模型。按任务边界未切换付费模型、未硬改。
- **配置超时本身有效**：本机运行中的 1.10.4 临时把 `TimeoutSeconds` 改为 5 秒后，252 字长文本在 **5.15 秒**准时提示超时；恢复 45 并重启后，同样长文本在点击后 **45.2 秒**准时超时（修复前实测）；部署修复版后长文本在 **45.0 秒**超时并显示「语音 API 请求超时（配置 45 秒）」。此前「试听完成」提示在播放结束后才出现，短句合成约 22–24 秒、播放约 3–4 秒；98 字合成约 44 秒、播放约 18 秒，因此单看结束提示会把播放时间算进去。
- **本次已交付的客户端修复**：新增合成分段计时日志（请求发出、收到响应头及状态码、首个音频数据、下载完成、开始播放、重试次数与状态码、失败/超时阶段）、试听阶段与已等待秒数实时进度、超时提示带配置秒数；按任务边界仅改与合成相关的 4 个源文件/测试文件，已回归、已部署到本机长期运行副本并完成真实短句/长文本验收。
- **发布卡点**：任务要求短句试听「实测恢复秒级」后才发布。当前服务端耗时 20–38 秒，短句实测修复前 26.7 秒、修复后 29.15 秒（含播放），均未达到秒级，故**未升版本号、未打标签、未创建 GitHub Release、未改 `latest.json` 与下载首页**；线上仍为 v1.10.4。需要 Ao 决定：等 Fish 服务端恢复后再发，或接受当前服务端等待、仅发布本次日志/进度/超时改进为 1.10.5。

## 1. 修复前实测证据

探针使用原版 1.10.4 的 `VoiceBridge.FishAudio.dll` 与真实 Fish Key（Key 仅在进程内 DPAPI 解密，不落盘、不写入日志或报告；探针输出不含消息正文与凭据）。

| 场景 | 结果 |
| --- | --- |
| 本地回环服务发响应头后停住响应体，`TimeoutSeconds=5` | 5.034 秒抛出「语音 API 请求超时」 |
| 直连真实 Fish，`TimeoutSeconds=5` | 5.058 秒超时中止 |
| 真实 Fish 错误 Key（代理/直连） | 401 约 0.63–0.70 秒返回 |
| 真实 Fish 短句（新聂聂，balanced） | 响应头约 24.8–38.5 秒；`cfWorker;dur` 约 23–38 秒；首音后 5–10 ms 出体；总下载 25.6–39.9 秒 |
| 真实 Fish 短句换音色（聂聂） | 响应头 24.8 秒，`cfWorker;dur=24235` |
| 241 字长文本 | 响应头约 28.2 秒，下载约 10 秒，总约 38.1 秒 |
| `latency=low` / `normalize=false` / wav / pcm / 短文本 | `cfWorker;dur` 仍约 21–27 秒，无数量级改善 |
| 运行中 1.10.4 应用，短句试听 | 约 26.7 秒到「试听完成」（合成约 22 秒 + 播放约 4 秒） |
| 运行中 1.10.4 应用，98 字试听 | 约 62.1 秒到「试听完成」（合成约 44 秒 + 播放约 18 秒） |
| 运行中 1.10.4 应用，临时 `TimeoutSeconds=5` + 252 字 | 5.15 秒显示「语音 API 请求超时，本条已跳过」 |
| 运行中 1.10.4 应用，恢复 45 秒 + 252 字 | 点击后约 45.2 秒显示超时 |

对照 Muse 给出的 1.10.4 观测（短句连接 2.7–2.9 秒建立、108.10–108.65 秒断开后出声）：本次在相同配置（45 秒超时）下无法复现为同一链路；当前 45 秒配置下长文本必在约 45 秒中止，短句多在 20–40 秒内完成。已把服务端 `Server-Timing` 与超时的实测证据留档，供复核。

## 2. 代码改动

提交 **`d1a5718006e1dc9db7ea7753138eb5233aea8354`**（6 文件，198 增 / 9 删；不含任务前 staged 的 `docs/TASK-MIMO-TTS.md`）：

- `src/VoiceBridge.FishAudio/SpeechProviderFactory.cs`
  - 工厂构造新增可选 `log` / `progress` 回调（默认 null，不影响既有调用方）。
  - `ProviderSpeech.SynthesizeAsync` / `SynthesizeEdgeAsync` 输出分段日志：`合成开始 kind=… model=… timeout=…s chars=…`（不含 Key/正文）、`合成请求发出 attempt=N`、`合成收到响应头 attempt=N status=… elapsed=…ms`（附脱敏截断的 `Server-Timing`）、`合成首个音频数据`、`合成下载完成 bytes=…`、`合成重试 attempt=N status=… delayMs=…`、`合成失败 status=…`、`合成超时 stage=… timeout=…`、网络/传输异常类型。
  - 超时提示改为带配置秒数：`语音 API 请求超时（配置 45 秒），本条已跳过。`
  - 重试时通过 `progress` 回调输出「语音服务暂时不可用（HTTP 状态码），N 秒后重试第 K 次…」。
- `src/VoiceBridge.App/MainWindow.Library.cs`、`src/VoiceBridge.App/MainWindow.xaml.cs`
  - 工厂日志接入 `AppLog.Write`（`%LOCALAPPDATA%\WeChatVoiceBridge\app.log`），进度接入试听提示。
  - 试听合成期间每 0.5 秒刷新「当前阶段（已等待 X 秒）」，阶段含等待服务响应、已收到响应/音频数据正在下载、音频下载完成准备播放；开始播放与播放完成分别写入 `合成音频开始播放 bytes=… elapsed=…ms`、`合成播放完成`。
- `tests/VoiceBridge.Tests/ProviderTests.cs`
  - 新增 `SynthesisLogsStagesRetriesAndProgressWithoutLeakingSecretOrText`：覆盖 503 重试、各阶段日志、进度文案，并断言日志/进度不含凭据与消息正文。
  - 超时用例补充断言提示含配置秒数。

## 3. 回归测试与构建

- `scripts\Test.ps1 -Dotnet %TEMP%\wvb-sdk\sdk-tmp\dotnet.exe`：Release 构建 **0 警告 / 0 错误**；.NET **409/409 PASS**（原 408 + 新增 1）；Python **70/70 PASS**。
- `scripts\Verify-Source.ps1`：**PASS**（Static boundary and obvious-secret scan: PASS）。
- `scripts\Publish.ps1` 到暂存目录：Clean-payload **PASS**（1,994 files，无 per-user data / live API key）。

## 4. 本机部署与验收

- 关闭旧宿主（正常 UI 关闭，退出码正常），把修复后的 payload 镜像到本机长期运行副本 `artifacts\win-x64-v1.5.1`；`WeChatVoiceBridge.exe` ProductVersion **`1.10.4+d1a5718006e1dc9db7ea7753138eb5233aea8354`**、FileVersion `1.10.4.0`；部署后 Clean-payload 再次 PASS。
- 启动新宿主后 `settings.json` 与测试前备份逐字节一致（SHA-256 `5B6023BA…C646E8`），`TimeoutSeconds=45`、模型 `s3-pro-free`、`TestText` 默认；`fish-keys.dpapi` SHA-256 未变（`1F2F7A6A…BF75DA`）。窗口测试后已最小化，应用保持运行。
- 真实短句试听「你好，这是微信语音桥的试音。」：
  - 界面进度实测：点击后 0.6 秒出现「正在等待语音服务响应…（已等待 0.5 秒）」并每约 0.5 秒刷新秒数；约 23.8 秒进入「已收到音频数据，正在下载…」；26.1 秒「正在播放…」；29.1 秒「试听完成」。
  - `app.log` 对应分段（时间戳 19:53:46–19:54:15）：`合成请求发出 elapsed=7ms` → `合成收到响应头 status=200 elapsed=23823ms serverTiming="…cfWorker;dur=23011"` → `合成首个音频数据 elapsed=23826ms` → `合成下载完成 bytes=46947 elapsed=25455ms` → `合成音频开始播放 elapsed=25474ms` → `合成播放完成 elapsed=28993ms`。
- 真实 252 字长文本试听（验证 45 秒超时与下载阶段日志）：
  - `app.log`：`合成请求发出 elapsed=0ms` → `合成收到响应头 status=200 elapsed=19585ms serverTiming="…cfWorker;dur=19238"` → `合成首个音频数据 elapsed=19586ms` → `合成超时 stage=下载音频 timeout=45s elapsed=45013ms`。
  - 界面在点击后 45.127 秒显示「语音 API 请求超时（配置 45 秒），本条已跳过」。
- 检查 `app.log` 全文（1,112 字节）只有时间戳、阶段、状态码、耗时、字节数、服务端 `Server-Timing`，**没有 API Key、没有消息正文、没有联系人信息**；测试前的旧测试行等均已保留在本次运行日志中。真实请求未遇到 429/5xx，重试可见性由单测 `SynthesisLogsStagesRetriesAndProgressWithoutLeakingSecretOrText` 覆盖。

## 5. 修复前后对比（短句试听）

| 指标 | 修复前（1.10.4，同一环境实测） | 修复后（1.10.4+d1a5718 部署） |
| --- | --- | --- |
| 服务端响应头耗时 | 约 23–38 秒（`cfWorker` 约 23–38 秒） | 23.8 秒（`cfWorker` 23.0 秒） |
| 首个音频数据 | 响应头后 5–10 ms | 响应头后 3 ms |
| 下载完成 | 总约 25–40 秒 | 25.5 秒（46,947 字节） |
| 开始播放 / 试听完成 | 约 25.5 秒开始播放 / 29.9 秒完成（单看完成含播放） | 25.5 秒开始播放 / 29.1 秒完成 |
| 合成中可见信息 | 仅「正在合成…」，5 秒后清空，之后无提示 | 阶段 + 已等待秒数持续刷新，直到播放/完成/超时 |
| 超时配置与提示 | 实测 5 秒/45 秒均生效，但提示不含秒数、且无超时阶段日志 | 实测 45 秒下载阶段超时，提示「配置 45 秒」，日志记 `stage=下载音频` |
| 分段日志 | 无 | 请求发出/响应头+状态码/首音/下载完成/开始播放/播放完成/重试/失败/超时均有 |

**结论**：客户端超时、日志、重试可见性与试听进度已修复并部署验收；短句总耗时仍受 Fish `s3-pro-free` 服务端约 20–38 秒推理/排队限制，无法在客户端恢复秒级；252 字长文本在当前 45 秒配置下会在下载阶段按配置超时。

## 6. 清理与遗留

- 已删除暂存 payload `artifacts\win-x64-v1.10.4-fix`，清理本次探针/脚本/日志/设置备份/临时 SDK 等中间产物；计划任务无残留；未触碰微信数据、联系人配置、凭据与其他并行任务文件。
- 工作区仅保留任务前原本就 staged 的 `docs/TASK-MIMO-TTS.md`（未纳入任何提交）。
- **未发布**：版本仍为 1.10.4（`Directory.Build.props`、`ReleaseHistory.cs`、README、下载页、`latest.json` 均未改），未创建 tag 或 GitHub Release。发布前置条件「短句恢复秒级」由 Fish 服务端耗时决定，需 Ao 决定等待服务端恢复或接受现状后另行发版。
