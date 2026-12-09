# 外部 OpenAI 兼容翻译 API 使用教程

[English](external-openai-api.md) | 简体中文 | [返回 README](../README.zh-CN.md)

---

## 1. 简介与适用场景

Transub Player 支持接入任意 **OpenAI 兼容的 `/chat/completions` 接口**进行实时字幕翻译。开启该模式后：

- **免下载本地翻译模型**：直接跳过约 2.5 GB 的本机翻译模型（GGUF）与 `llama-server` 运行库下载，大幅节省磁盘空间与首次准备时间。
- **不与语音识别抢占显存**：本机显存/算力全部留给本地 Whisper 语音识别，字幕翻译交由外部 API 完成，中低配显卡或纯 CPU 机器观影更流畅。
- **仅字幕翻译走外部 API**：语音识别（Whisper）仍在本地运行，音视频文件本身不会上传到外部服务，仅发送识别出的字幕文本行。
- **专为实时字幕优化的批处理策略**：外部 API 模式默认每批最多翻译 **20 句**（本地模式为 8 句），并按句数动态计算 `max_tokens`（每句预留 `256` tokens，公式范围 `2048–8192`；按当前单批最多 20 句的上限，单次实时翻译请求实际最高为 **`5120`**；本地模式为 `256–2048`），在保证响应速度的同时兼顾长句与批量译文的完整度。

适合以下场景：
- 不想下载数 GB 本机翻译模型，或本机显存较小（希望把显存专用于 Whisper 识别）；
- 已有 DeepSeek、OpenAI、OpenRouter、阿里云百炼、硅基流动或自建网关的 API 额度，希望获得更自然流畅的大模型字幕翻译质量；
- 在本机或局域网运行了 Ollama / LM Studio 等 OpenAI 兼容推理服务，想直接复用。

---

## 2. 方式一：首次启动向导配置（推荐，免下载本地翻译模型）

首次启动播放器时，可以直接在**初次配置**向导中完成外部 API 设置，从而完全跳过本地翻译模型下载：

1. 在向导第 1 步 **「1 · 偏好」** 的翻译区域中：
   - 保持勾选 **「开启翻译」**，并按需选择目标译文语言（如简体中文、繁體中文、English 等）；
   - 勾选 **「使用外部 OpenAI 兼容 API 替代本机翻译模型」**。
2. 展开外部 API 配置区后，依次填写：
   - **API Base URL**：服务商地址（支持根地址、带版本路径或完整 `/chat/completions` 端点，详见第 4 节）；
   - **模型名称（Model）**：对应的模型 ID（如 `deepseek-chat`、`gpt-4o-mini`）；
   - **API Key（可选）**：服务商密钥；本机 Ollama / LM Studio 等免鉴权服务可留空；
   - **思考控制（可选）**：若使用默认开启深度思考的推理模型，请按模型规范选择对应的关闭思考选项；
   - **自定义 HTTP 请求头（可选）**：如中转网关要求额外请求头，可在此补充。
3. 点击 **「测试连接」**。程序会发送一条简短测试句（超时 30 秒），成功后会显示耗时（ms）与返回译文预览，确认结果正常即可。
4. 点击 **「下一步」** 进入组件安装步骤：
   - 此时向导会先校验参数，并将当前偏好与外部 API 配置（含 API Key）**立即写入并保存到 `settings.json`**（仅在第 1 步点击「下一步」之前直接关闭窗口才不会保存）；
   - 同时向导会显示 **「翻译：使用外部 API（已就绪）」**，并**自动跳过**本机 `llama-server` 与翻译模型下载，仅准备缺失的本地 **Whisper 语音识别模型**（若缺少 `mpv` 也会一并准备 `mpv` 播放组件）。
5. 组件准备完成后，继续点击 **「下一步」** 进入最终完成页，确认文件关联选项并点击 **「完成」**，以应用文件关联并标记首次配置向导已完成（若在进入第 2 步后直接关闭向导窗口，第 1 步已保存的外部 API 配置不会撤销，但不会应用文件关联且下次启动可能再次弹出向导）。完成后即可直接打开影片边看边译。

> 提示：你也可以随时在 **设置 → 高级** 中点击重新运行初次配置向导。

---

## 3. 方式二：在设置中随时启用或切换

如果已经跳过向导或之前在使用本机翻译模型，可以随时在设置中切换为外部 API：

1. 打开 **设置 → 高级**，向下滚动找到 **「外部翻译 API（OpenAI 兼容）」** 卡片。
2. 勾选 **「使用外部 OpenAI 兼容 API 替代本机翻译模型」**。
   - **自动联动说明**：在设置界面主动勾选该项时，程序会自动联动开启 **「常用」** 页的实时翻译总开关；
   - 若你之后又到 **「常用」** 页手动关闭了翻译总开关，回到 **「高级」** 页时会看到红色提示，提醒当前实时翻译未开启、外部 API 暂不会生效。
3. 填写 **API Base URL**、**模型名称（Model）**、**API Key（可选）**，按需配置 **思考控制** 与 **自定义 HTTP 请求头**。
4. 点击 **「测试连接」**，确认返回正常译文与延迟。
5. 点击右下角 **「保存」**，新配置**即时生效，无需重启程序**；同时在 **「模型」** 页会提示已启用外部翻译 API，无需再下载本机翻译模型。

---

## 4. 参数详解与自动补全规则

### 4.1 API Base URL

仅接受 `http://` 或 `https://` 绝对地址，支持以下三种常见写法并**自动归一化补全**，同时保留 URL 中的查询参数（例如 Azure OpenAI 的 `?api-version=...`）：

| 填写方式 | 示例输入 | 自动归一化后的请求端点 |
| --- | --- | --- |
| **根地址**（路径不含 `/v<数字>` 版本段） | `https://api.deepseek.com` | `https://api.deepseek.com/v1/chat/completions` |
| **带版本段**（路径含 `/v1`、`/v3`、`/api/v3` 等） | `https://api.openai.com/v1` | `https://api.openai.com/v1/chat/completions` |
| **带版本段**（自定义前缀 + 版本号） | `https://openrouter.ai/api/v1` | `https://openrouter.ai/api/v1/chat/completions` |
| **完整端点**（以 `/chat/completions` 结尾） | `https://your-gateway.example.com/v1/chat/completions` | 原样使用 |

> **安全说明**：
> - 外部 API 客户端默认**禁用 HTTP 自动重定向（`AllowAutoRedirect = false`）**，防止认证头（如 `Authorization`、`api-key`）在跨主机 3xx 重定向时泄露给第三方。如果测试时返回 HTTP 3xx 错误，请将 Base URL 修改为最终目标地址（例如从 `http://` 改为 `https://` 或补全最终域名/路径）。
> - URL 中若误含 `user:pass@` 或 `#fragment`，会自动剥离。

### 4.2 模型名称（Model）

填写目标服务商对应的模型 ID，例如 `deepseek-chat`、`gpt-4o-mini`、`qwen-turbo` 等，具体名称请以服务商官方文档或控制台为准（注意区分大小写）。

### 4.3 API Key（可选）

- 填写后，默认以标准请求头 `Authorization: Bearer <API Key>` 发送；
- 界面中以密码框掩码显示；
- 本机运行的 Ollama、LM Studio 或免鉴权内网代理可留空。

### 4.4 思考控制（Thinking control，可选）

部分默认开启深度思考（CoT / Reasoning）的模型在翻译字幕时，可能把大量甚至全部 `max_tokens` 消耗在思考过程中，导致**译文长期停在 `0/xxx`、返回正文为空或单批耗时极长**。此时请根据所用模型/接口规范，选择对应的关闭思考选项：

| 界面选项 | 请求体附加字段 | 常见适用模型 / 平台 |
| --- | --- | --- |
| `默认（不传参数）` | *不附带额外字段* | 非思考模型，或不想向不支持扩展字段的严格接口传额外参数 |
| `关闭思考（DeepSeek: thinking=disabled）` | `"thinking": { "type": "disabled" }` | DeepSeek 系列思考模型（如 DeepSeek V3.1/V4 等支持 `thinking` 字段的接口） |
| `关闭思考（OpenAI: reasoning_effort=none）` | `"reasoning_effort": "none"` | OpenAI 及兼容 `reasoning_effort` 参数的接口 |
| `关闭思考（Qwen/GLM: enable_thinking=false）` | `"enable_thinking": false` | 通义千问 Qwen3、智谱 GLM 等支持 `enable_thinking` 的接口 |

> 即使未关闭思考，程序也会自动剥离响应正文中的 `<think>...</think>` 区块；但为避免浪费 token 与超时，仍强烈建议优先选用非思考模型或开启对应的「关闭思考」选项。

### 4.5 自定义 HTTP 请求头（可选）

用于需要额外标识或自定义鉴权头的服务商与中转网关，支持以下两种输入格式：

1. **逐行键值对**（推荐）：每行一条 `Header-Name: Value`，空行和 `#` 开头的行会作为注释自动忽略：
   ```text
   # 示例：向网关附带自定义请求头
   User-Agent: my-client/1.0
   X-Custom-Header: your-value
   ```
2. **标准 JSON 对象**：
   ```json
   {"User-Agent": "my-client/1.0", "X-Custom-Header": "your-value"}
   ```

**过滤规则与 `Authorization` 优先级**：
- **自动忽略的保留头**：所有以 `Content-` 开头的请求头（如 `Content-Type`、`Content-Length`），以及传输层保留头（`Host`、`Transfer-Encoding`、`Connection`、`Upgrade`、`Proxy-Connection`、`Keep-Alive`、`TE`、`Trailer`、`Expires`、`Last-Modified`、`Allow`）会被自动忽略；含换行符或非法字符的请求头也会被跳过。
- **`Authorization` 优先级（重要）**：如果自定义 HTTP 请求头中显式传入了 `Authorization`（不区分大小写），程序会**优先使用自定义请求头中的 `Authorization`**，此时 **API Key** 栏的值将不会再附加为 `Authorization: Bearer ...`。日常使用标准 Bearer Key 时建议只填 **API Key** 栏；仅在服务商要求非 Bearer 格式（如自定义前缀或 Basic 鉴权）时，才在自定义请求头中填写 `Authorization`。

---

## 5. 常见服务商配置示例表

> 下表中的地址与模型名为常见公开示例，密钥与自定义头均为占位符，请替换为实际可用值并核对各平台最新模型 ID。

| 服务商 / 场景 | API Base URL | 模型名称示例 | API Key | 思考控制建议 | 自定义 HTTP 请求头 |
| --- | --- | --- | --- | --- | --- |
| **DeepSeek 官方** | `https://api.deepseek.com` | `deepseek-chat` | `sk-xxxxxxxx` | 默认（非思考模型）；若用思考模型选 `DeepSeek: thinking=disabled` | 留空 |
| **OpenAI 官方** | `https://api.openai.com/v1` | `gpt-4o-mini` | `sk-xxxxxxxx` | 默认（或按推理模型选 `OpenAI: reasoning_effort=none`） | 留空 |
| **OpenRouter** | `https://openrouter.ai/api/v1` | `openai/gpt-4o-mini` | `sk-xxxxxxxx` | 视所选下游模型而定 | 可选 `HTTP-Referer: https://your-app.example.com`、`X-Title: Transub Player` |
| **阿里云百炼（DashScope）** | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `qwen-turbo` / `qwen-plus` | `sk-xxxxxxxx` | 若使用 Qwen3 思考模型，选 `Qwen/GLM: enable_thinking=false` | 留空 |
| **硅基流动（SiliconFlow）** | `https://api.siliconflow.cn/v1` | `Qwen/Qwen2.5-7B-Instruct` | `sk-xxxxxxxx` | 若使用思考模型，按模型系列选对应关闭思考项 | 留空 |
| **本机 Ollama** | `http://127.0.0.1:11434/v1` | `qwen2.5:7b` | 留空 | 视本地模型而定 | 留空 |
| **本机 LM Studio** | `http://127.0.0.1:1234/v1` | 本地加载的模型 ID | 留空 | 视本地模型而定 | 留空 |
| **自建第三方中转网关** | `https://your-gateway.example.com/v1` | 网关提供的模型 ID | `sk-xxxxxxxx` | 视上游模型而定 | 按网关要求填写，例如：<br>`User-Agent: my-client/1.0`<br>`X-Custom-Header: your-value` |

---

## 6. 常见问题与排错（FAQ）

### Q1：译文一直卡在 `0/xxx`，或者提示「模型思考耗尽 `max_tokens`」？
- **原因**：所选模型默认开启了深度思考，响应中的思考内容占满了 `max_tokens`，导致最终没有输出字幕译文正文（或响应超时）。
- **解决**：在 **设置 → 高级 → 外部翻译 API → 思考控制** 中，按模型所属系列选择对应的 **关闭思考** 选项（DeepSeek / OpenAI / Qwen/GLM），保存后点击 **测试连接** 验证；或直接更换为非思考、低延迟的对话模型（如 `deepseek-chat`、`gpt-4o-mini`、`qwen-turbo`）。

### Q2：已经配置好了外部 API，但播放视频时没有译文？
请依次排查：
1. 打开 **设置 → 常用**，确认实时翻译总开关已勾选（否则 **高级** 页会出现红色提示）；
2. 确认**译文语言**与当前视频的**片源语言**不同（当片源语与目标语一致时，播放器会自动跳过翻译，直接显示识别原文）；
3. 确认视频同目录没有自动加载现成的本地外挂字幕（如需使用实时生成，可在控制栏切换字幕来源）；
4. 在 **设置 → 高级** 点击 **「测试连接」**，根据返回的详细错误信息排查 Base URL、模型名、网络或鉴权问题。

### Q3：遇到 HTTP 401/403（鉴权失败）或 HTTP 429（限流）会怎样？
- **熔断与降级行为**：
  - 遇到 HTTP `401`/`403`（鉴权失败）、`404`（地址或模型不存在）、`400`（请求参数无效）或 `3xx`（重定向）等配置/鉴权类致命错误时，会**直接触发熔断**；
  - 遇到 HTTP `429`（限流/配额不足）、`5xx` 或超时等瞬时/非致命错误时，后续批次会沿用正常调度继续尝试，**连续失败 3 次后触发熔断**；
  - 触发熔断时，若当前尚无可用译文，桌面播放器会自动切回并保存 **「原文」** 模式，保证观影不中断。
- **如何恢复**：
  1. 在 **设置 → 高级** 修正 API Key、Base URL、模型名或自定义请求头并点击 **「保存」**，程序会自动清除熔断状态；
  2. 如果此前已被自动切回「原文」模式，还需按快捷键 **`1`（译文）** 或 **`3`（双语）**（或在控制栏）切回译文显示。

### Q4：测试连接报错「接口发生重定向（HTTP 3xx）」？
- 为防止敏感认证头跨主机泄露，外部 API 请求默认禁用 HTTP 自动重定向。
- 请检查 Base URL 是否缺少 `https://`、末尾路径或需要填写服务商重定向后的最终域名。

### Q5：隐私与本地配置文件安全提醒
- **配置存储位置**：外部 API 配置（包括 API Key 与自定义请求头）保存在本机软件数据目录的 `settings.json` 中：
  - **便携版**：程序同级目录 `data\settings.json`；
  - **安装版**：`%LocalAppData%\Transub Player\data\settings.json`。
- **备份与分享注意**：打包、备份或向他人分享整个便携版目录时，请务必先移除或清理 `data\settings.json`，避免泄露你的 API Key 或自定义鉴权头。
- **日志去向与脱敏边界**：
  - 外部 API 就绪端点信息会写入 `player.log`，错误及思考截断诊断信息会写入 `engine.log`；
  - 日志格式化会自动剥离 URL 中的用户信息（`user:pass@`）与查询参数（`?key=...`），且**不会记录 API Key 栏或自定义 HTTP 请求头的值**，但会保留 **URL 的协议、主机、端口与路径部分**；
  - 若你使用的自建网关将密钥或 token 直接嵌在 URL 路径段中，分享 `player.log` 前请先自行检查并脱敏路径。
