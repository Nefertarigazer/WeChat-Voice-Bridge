# Fish Audio 模型目录动态获取 · 交付报告

- 日期：2026-12-03
- 项目：`D:\OneDrive\文档\ChatGPT\微信语音`（原版）
- 状态：源码已改，测试通过；**未升版本、未打包、未发布**
- 范围：只改原版。简历版 `D:\li167\WeChat-Voice-Bridge-resume-rebuild\` 未动。

## 结论

Fish Audio 官方服务不再使用写死的「免费 / 付费」二元模型列表，也不再向选择器注入过期的固定 id。
模型目录在启动时从 Fish 官方文档动态合并，并缓存在本机；启动只读上次成功的缓存，网络刷新在后台进行，不阻塞首帧。

- 当前在售目录、API 可接受的模型 id、已退役模型分别来自三个官方页面，见下一节的核实记录。
- 网络失败或文档格式变化时保留缓存 / 内置安全目录，不阻塞启动，也不会把已配置的旧模型从设置里抹掉。
- 已退役模型从新选择列表隐藏，但旧设置仍能通过校验读取；编辑旧服务时当前保存值仍会作为未勾选卡片显示，不会被静默改掉。
- 本机 `fish-speech` 仍不列模型：它由本地服务自行选择模型，不能把 Fish 官方 id 发过去。

## 官方数据源与核实依据

### 1. API 接受哪些模型：官方 OpenAPI

- 地址：<https://docs.fish.audio/api-reference/openapi.json>
- 字段：`paths["/v1/tts"].post.parameters[name="model"].schema.enum`。
- 2026-12-03 实测值：`s1`、`s2-pro`、`s2.1-pro`、`s2.1-pro-free`、`drama-3`、`s3-pro`、`s3-pro-free`。
- 用途：保存设置时校验模型 header 是否能安全发给 Fish，属于「官方接受的 id」的机器可读来源。
- 注意：该 enum 仍保留部分退役 id，所以不能直接拿它当在售列表。

### 2. 当前提供哪些模型：官方定价页

- 地址：<https://docs.fish.audio/developer-guide/models-pricing/pricing-and-rate-limits.md>
- 字段：`### Text-to-Speech (TTS) Models` 下的 Markdown 表格，取每行第一列的反引号模型 id。
- 2026-12-03 实测表格：`s3-pro-free`、`s3-pro`（recommended）、`drama-3`、`s2.1-pro`、`s2-pro`、`s1`（deprecated）。
- 用途：这是选择器的主数据源；退役过滤后再成为「新可选模型」。

### 3. 哪些模型退役：官方 Deprecations 页

- 地址：<https://docs.fish.audio/developer-guide/models-pricing/deprecations.md>
- 字段：`## Deprecated Models` 下的列表项。
- 2026-12-03 实测：`s1`、`transcribe-1`、`s2.1-pro-free`、`speech-1.6`、`speech-1.5`。
- 用途：从在售列表隐藏；`transcribe-1` 是语音转写（ASR）模型，虽然出现在同一页，但不会被加入 TTS 的可接受列表。
- 解析只认列表项/表格行里的**第一个**模型 id，不把行内后续提到的替换模型当退役模型。实际页面在 `## Support` 前有一条 NOTE，推荐 `s3-pro`；旧实现会把 NOTE 里的 `s3-pro` 也当退役，导致在售的推荐模型消失。这个问题已在联调中发现并修复，并有回归测试覆盖。

### 为什么不是 `GET /model`

Fish 的 `GET /model` 是**用户音色模型库**（OpenAPI summary 为 `List Models`，查询参数是 `title` / `tag` / `self` / `author_id` / `language` 等），不是 TTS 引擎目录。Fish 没有另一条专门列出 TTS 引擎的接口，因此本项目不臆造接口，而是合并上述三个官方静态文档。

## 失败与兼容策略

- 每次抓取：8 秒超时；OpenAPI 最多 8 MB，Markdown 最多 2 MB；只接受成功状态；重定向关闭（沿用应用现有 `HttpClient`）。
- 三个页面并行抓取。OpenAPI 和定价页都失败，或都解析不出模型时，本次刷新视为失败。
- 失败时保留上次缓存；没有缓存时保留内置默认 `s3-pro-free` / `s3-pro` / `drama-3` / `s2.1-pro` / `s2-pro`。
- 缓存位置：`%LOCALAPPDATA%\WeChatVoiceBridge\fish-models.json`，schema 1；坏 JSON、截断文件、异常字段范围都会当作无缓存。
- 启动流程：先 `FishModelRefresh.Load()` 应用缓存，再后台 `RefreshIfStaleAsync(..., 24h)`；刷新不等待、不阻塞窗口。
- 旧设置：`Accepted` 包含 OpenAPI、定价页、内置默认/内置退役 id，以及上一次成功刷新见过的 id；已退役模型只从 `Offered` 隐藏，不从 `Accepted` 删除。
- 缓存并发：刷新用 `SemaphoreSlim` 门禁；同一时刻只有一个刷新任务，失败不会覆盖好缓存。

## 改动文件

新增：

- `src/VoiceBridge.Core/FishModels.cs`：模型记录、不可变快照、校验/标签/免费判断、`Build` / `Apply`。
- `src/VoiceBridge.FishAudio/FishModelSource.cs`：官方文档抓取、OpenAPI/定价/退役页解析、合并、缓存、启动刷新。
- `tests/VoiceBridge.Tests/FishModelSourceTests.cs`：解析、合并、网络失败、缓存往返、NOTE 污染和 ASR 隔离的回归测试。

修改：

- `src/VoiceBridge.Core/ProviderCatalog.cs`：Fish 预设的模型列表改为活目录；旧显式列表中的已接受 id 仍作为未勾选项保留。
- `src/VoiceBridge.Core/ServiceIdentity.cs`：`FishFree` 改为 `s3-pro-free`；无保存列表的官方 Fish 设置跟随活目录，本地 fish-speech 保留固定免费/付费对。
- `src/VoiceBridge.FishAudio/SpeechProviderFactory.cs`：Fish 模型解析、显式列表校验和免费/付费判断改用 `FishModelCatalog`。
- `src/VoiceBridge.FishAudio/FishSpeech.cs`：请求 header 校验和流式 PCM 判断改用活目录；付费模型仍为 `drama-3`。
- `src/VoiceBridge.App/LocalSettings.cs`：Fish 新设置默认模型改为 `s3-pro-free`。
- `src/VoiceBridge.App/ProfileEditors.cs`：新建官方 Fish 服务时用活目录，而不是静态的过期列表。
- `src/VoiceBridge.App/App.xaml.cs`：启动时加载缓存并在后台刷新（24 小时）。
- `tests/VoiceBridge.Tests/ProviderTests.cs`、`tests/VoiceBridge.Tests/FishTests.cs`：测试基线同步到活目录。

工作区原有的 `docs/TASK-MIMO-TTS.md` 是任务开始前就已暂存的文档，本次没有修改，也没有纳入本提交。

## 验证结果

- `scripts\Test.ps1`：Release 构建 **0 警告、0 错误**；.NET **383/383 PASS**。
- Python：`Ran 55 tests`，**13 通过 + 42 跳过**（跳过项是既有的 SQLCipher 依赖门禁）；`Python tests: PASS`。
- `tests/wx-multi/test_audited_wechat_keys.py`（内置 Python 3.12）：**58/58 PASS**。
- `scripts\Verify-Source.ps1`：**PASS**。
- 真实官方文档联调：通过实际 `FishModelSource.FetchAsync` 抓取三个线上文档，耗时约 0.3 秒，得到：
  - 在售：`s3-pro-free`、`s3-pro`、`drama-3`、`s2.1-pro`、`s2-pro`；
  - 退役：`s1`、`transcribe-1`、`s2.1-pro-free`、`speech-1.6`、`speech-1.5`；
  - `transcribe-1` 未进入 TTS 可接受列表；
  - 修复 NOTE 污染后，`s3-pro` 重新出现在在售列表。

测试还覆盖：OpenAPI enum 解析、定价表解析、退役列表遇到下一标题停止、退役行只取第一个 id、NOTE/下一节不污染、空定价回退、三文档并行合并、网络失败返回 null、缓存往返和坏文件忽略、ASR 模型不进入 TTS 可接受列表，以及已退役但仍是当前保存值的模型会以未勾选卡片留在编辑器里。

## 未完成 / 未验证

- 未用真实 Fish API Key 做一次合成请求；本次验证的是官方文档抓取、合并、校验和本项目测试，不是 Fish 账号计费/音质/延迟。
- 未等待满 24 小时验证「缓存在 24 小时后触发刷新」的真实时间条件；已通过代码路径和缓存时间判断覆盖，未做时钟注入测试。
- 未启动完整 WPF 窗口并手点「语音服务 → Fish」做一次 UI 端到端（启动加载缓存、后台刷新、选择器显示）验证；`ProfileEditors` 和启动接线已编译通过。
- 未升版本、未打 ZIP/Setup、未推送、未发布。线上仍为 1.9.0；发布需要按项目规则走 Muse。
- 文档格式是外部页面契约；若 Fish 改版，解析会安全失败并保留缓存，但需要新规则才能跟上新模型。
