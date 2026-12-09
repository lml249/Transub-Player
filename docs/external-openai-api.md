# External OpenAI-Compatible Translation API Guide

English | [简体中文](external-openai-api.zh-CN.md) | [Back to README](../README.md)

---

## 1. Overview & Use Cases

Transub Player can call any **OpenAI-compatible `/chat/completions` endpoint** for real-time subtitle translation. When this mode is enabled:

- **No local translation model download**: Skips downloading the ~2.5 GB local translation GGUF model and `llama-server` runtime, saving disk space and first-run setup time.
- **No GPU contention with Whisper**: Keeps your local GPU/CPU dedicated to local Whisper speech recognition while offloading translation to an external API, resulting in smoother playback on mid/low-VRAM or CPU-only machines.
- **Only subtitle translation uses the external API**: Speech recognition (Whisper) still runs locally. Your video/audio files are never uploaded — only recognized subtitle text lines are sent for translation.
- **Tuned batching for external LLMs**: External API mode translates up to **20 lines per batch** by default (compared to 8 lines in local mode) and dynamically computes `max_tokens` from the line count (`256` tokens per line, clamped to `2048–8192`; with the current 20-line batch cap, a live translation request uses at most **`5120`** tokens, compared to `256–2048` locally) for better throughput and complete long-line output.

This mode is ideal if you:
- Prefer not to download multi-gigabyte local translation models or want to reserve VRAM for Whisper;
- Already have API access to DeepSeek, OpenAI, OpenRouter, DashScope, SiliconFlow, or a custom gateway and want higher-quality LLM subtitle translation;
- Run an OpenAI-compatible local server such as Ollama or LM Studio on your machine or LAN.

---

## 2. Method 1: First-Time Setup Wizard (Recommended — Skip Local Model Download)

When launching Transub Player for the first time, you can configure the external API directly inside the **First-time setup** wizard so local translation models are never downloaded:

1. In step **1 · Preferences**, under the translation section:
   - Keep **Enable translation** checked and choose your target translation language;
   - Check **Use external OpenAI-compatible API instead of local translation model**.
2. Fill in the external API fields that appear:
   - **API Base URL**: Provider URL (root URL, versioned path, or full `/chat/completions` endpoint — see Section 4);
   - **Model Name**: Exact model ID expected by your provider (e.g., `deepseek-chat`, `gpt-4o-mini`);
   - **API Key (optional)**: Your provider key; leave empty for unauthenticated local services like Ollama or LM Studio;
   - **Thinking control (optional)**: If using a reasoning model that thinks by default, select the matching option to disable thinking;
   - **Custom HTTP Headers (optional)**: Add extra headers if required by your gateway.
3. Click **Test Connection**. The player sends a short test line (30-second timeout) and displays the latency (ms) along with a translated preview once verified.
4. Click **Next** to proceed to component installation:
   - The wizard immediately validates your inputs and **writes and saves your preferences and external API settings (including the API Key) to `settings.json`** (settings are only left unsaved if you close the wizard window before clicking **Next** on step 1);
   - It then shows **Translation: External API (ready)**, **automatically skips** downloading `llama-server` and local translation GGUF models, and only prepares the missing local **Whisper** speech recognition model (plus the `mpv` playback component if `mpv` is missing).
5. After component preparation finishes, click **Next** to reach the final summary page, review the file association option, and click **Finish** to apply file associations and mark first-time setup as complete (closing the wizard window after entering step 2 will not revert the external API settings already saved in step 1, but file associations will not be applied and the wizard may appear again on the next launch). Once finished, you can open a video and watch immediately.

> Tip: You can re-run the setup wizard anytime from **Settings → Advanced**.

---

## 3. Method 2: Enable or Switch Anytime in Settings

If you already completed setup or were using the local translation model, you can switch to an external API at any time:

1. Open **Settings → Advanced** and scroll to the **External Translation API (OpenAI-compatible)** card.
2. Check **Use external OpenAI-compatible API instead of local translation model**.
   - **Automatic toggle behavior**: Checking this box in Settings automatically enables the master translation switch under **General** if it was off.
   - If you later manually turn off the master translation switch under **General**, the **Advanced** tab displays a warning reminding you that the external translation API will not take effect while translation is off.
3. Enter **API Base URL**, **Model Name**, **API Key (optional)**, and optionally configure **Thinking control** and **Custom HTTP Headers**.
4. Click **Test Connection** to verify the translated preview and latency.
5. Click **Save**. Changes take effect **immediately without restarting the player**, and the **Models** tab will indicate that the external translation API is active so no local translation model is needed.

---

## 4. Parameters & Auto-Normalization Rules

### 4.1 API Base URL

Only absolute `http://` or `https://` URLs are accepted. Three common formats are supported and **automatically normalized**, while preserving query parameters (such as Azure OpenAI's `?api-version=...`):

| Input Format | Example Input | Normalized Request Endpoint |
| --- | --- | --- |
| **Root URL** (no `/v<number>` segment in path) | `https://api.deepseek.com` | `https://api.deepseek.com/v1/chat/completions` |
| **Versioned path** (contains `/v1`, `/v3`, `/api/v3`, etc.) | `https://api.openai.com/v1` | `https://api.openai.com/v1/chat/completions` |
| **Versioned path** (custom prefix + version) | `https://openrouter.ai/api/v1` | `https://openrouter.ai/api/v1/chat/completions` |
| **Full endpoint** (ends with `/chat/completions`) | `https://your-gateway.example.com/v1/chat/completions` | Used as-is |

> **Security notes**:
> - External API requests disable HTTP auto-redirects by default (`AllowAutoRedirect = false`) so authentication headers (such as `Authorization` or `api-key`) are never forwarded to a third-party redirect target. If you receive an HTTP 3xx error, update the Base URL to the final destination URL (e.g., use `https://` or the final host/path).
> - Embedded URL credentials (`user:pass@`) and fragments (`#...`) are stripped automatically.

### 4.2 Model Name

Enter the model ID expected by your provider (for example `deepseek-chat`, `gpt-4o-mini`, or `qwen-turbo`). Check your provider's documentation or console for exact, case-sensitive model IDs.

### 4.3 API Key (optional)

- When provided, sent as `Authorization: Bearer <API Key>` by default;
- Masked in the UI password field;
- May be left blank for unauthenticated local servers such as Ollama or LM Studio.

### 4.4 Thinking Control (optional)

Models that enable chain-of-thought / reasoning by default can spend most or all of `max_tokens` on internal thinking, causing **translations to stay stuck at `0/xxx`, return empty text, or take excessively long**. Choose the matching option for your model family to disable thinking:

| UI Option | JSON Field Injected into Request Body | Typical Models / Providers |
| --- | --- | --- |
| `Default (no extra parameter)` | *None* | Non-reasoning models, or strict endpoints that reject extra parameters |
| `Disable thinking (DeepSeek: thinking=disabled)` | `"thinking": { "type": "disabled" }` | DeepSeek reasoning models supporting the `thinking` object |
| `Disable thinking (OpenAI: reasoning_effort=none)` | `"reasoning_effort": "none"` | OpenAI and compatible endpoints supporting `reasoning_effort` |
| `Disable thinking (Qwen/GLM: enable_thinking=false)` | `"enable_thinking": false` | Qwen3, GLM, and compatible endpoints supporting `enable_thinking` |

> The player also strips `<think>...</think>` blocks from responses automatically. However, to avoid wasted tokens and timeouts, using a non-reasoning model or enabling the matching "Disable thinking" option is strongly recommended.

### 4.5 Custom HTTP Headers (optional)

Use this when a provider or relay gateway requires extra headers or custom authentication. Two formats are supported:

1. **Line-by-line `Header-Name: Value`** (recommended; blank lines and `#` comment lines are ignored):
   ```text
   # Example custom headers for a gateway
   User-Agent: my-client/1.0
   X-Custom-Header: your-value
   ```
2. **Standard JSON object**:
   ```json
   {"User-Agent": "my-client/1.0", "X-Custom-Header": "your-value"}
   ```

**Header filtering & `Authorization` precedence**:
- **Filtered reserved headers**: All `Content-*` headers (e.g., `Content-Type`, `Content-Length`) and transport-reserved headers (`Host`, `Transfer-Encoding`, `Connection`, `Upgrade`, `Proxy-Connection`, `Keep-Alive`, `TE`, `Trailer`, `Expires`, `Last-Modified`, `Allow`) are automatically ignored. Headers containing line breaks or invalid characters are also skipped.
- **`Authorization` precedence (important)**: If you explicitly provide an `Authorization` header (case-insensitive) in **Custom HTTP Headers**, it **takes precedence** over the **API Key** field — the player will NOT also send `Authorization: Bearer <API Key>`. For standard Bearer keys, fill only the **API Key** field; only put `Authorization` in **Custom HTTP Headers** when your provider requires a non-Bearer scheme (such as a custom prefix or Basic auth).

---

## 5. Common Provider Examples

> All API keys and custom header values below are placeholders. Replace them with your own credentials and verify the latest model IDs with your provider.

| Provider / Scenario | API Base URL | Example Model Name | API Key | Recommended Thinking Control | Custom HTTP Headers |
| --- | --- | --- | --- | --- | --- |
| **DeepSeek** | `https://api.deepseek.com` | `deepseek-chat` | `sk-xxxxxxxx` | Default (for non-reasoning); `DeepSeek: thinking=disabled` for reasoning models | Leave empty |
| **OpenAI** | `https://api.openai.com/v1` | `gpt-4o-mini` | `sk-xxxxxxxx` | Default (or `OpenAI: reasoning_effort=none` for reasoning models) | Leave empty |
| **OpenRouter** | `https://openrouter.ai/api/v1` | `openai/gpt-4o-mini` | `sk-xxxxxxxx` | Depends on downstream model | Optional `HTTP-Referer: https://your-app.example.com`, `X-Title: Transub Player` |
| **Alibaba Cloud DashScope** | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `qwen-turbo` / `qwen-plus` | `sk-xxxxxxxx` | `Qwen/GLM: enable_thinking=false` for Qwen3 reasoning models | Leave empty |
| **SiliconFlow** | `https://api.siliconflow.cn/v1` | `Qwen/Qwen2.5-7B-Instruct` | `sk-xxxxxxxx` | Match model family if using a reasoning model | Leave empty |
| **Local Ollama** | `http://127.0.0.1:11434/v1` | `qwen2.5:7b` | Leave empty | Depends on local model | Leave empty |
| **Local LM Studio** | `http://127.0.0.1:1234/v1` | Loaded local model ID | Leave empty | Depends on local model | Leave empty |
| **Custom Relay Gateway** | `https://your-gateway.example.com/v1` | Gateway model ID | `sk-xxxxxxxx` | Depends on upstream model | As required by gateway, e.g.:<br>`User-Agent: my-client/1.0`<br>`X-Custom-Header: your-value` |

---

## 6. FAQ & Troubleshooting

### Q1: Translation stays stuck at `0/xxx` or reports that thinking exhausted `max_tokens`?
- **Cause**: The model has reasoning/thinking enabled by default and consumed the entire `max_tokens` budget on thinking without outputting translated subtitle lines (or timed out).
- **Fix**: Under **Settings → Advanced → External Translation API → Thinking control**, select the matching **Disable thinking** option for your model family (DeepSeek / OpenAI / Qwen/GLM), save, and click **Test Connection**. Alternatively, switch to a fast non-reasoning model (e.g., `deepseek-chat`, `gpt-4o-mini`, `qwen-turbo`).

### Q2: External API is configured, but no translated subtitles appear during playback?
Check the following:
1. Open **Settings → General** and verify the master translation checkbox is enabled (if disabled, the **Advanced** tab shows a red warning);
2. Ensure the **target language** differs from the video's **source language** (when source and target match, translation is skipped and source captions are shown directly);
3. Check whether a local sidecar subtitle file next to the video was loaded automatically (switch subtitle source to live from the control bar if needed);
4. Click **Test Connection** under **Settings → Advanced** to inspect the exact error message.

### Q3: What happens on HTTP 401/403 (auth failure) or HTTP 429 (rate limit)?
- **Circuit breaker & fallback behavior**:
  - Fatal configuration/auth errors such as HTTP `401`/`403` (auth failure), `404` (invalid endpoint/model), `400` (bad request), or `3xx` (redirect) **trip the circuit breaker immediately**;
  - Transient/non-fatal errors such as HTTP `429` (rate limit/quota), `5xx`, or timeouts continue to be retried on subsequent scheduled batches and **trip the circuit breaker after 3 consecutive failures**;
  - When the circuit breaker trips and no translated subtitles are available yet, the desktop player automatically switches to and saves **Source** mode so playback continues uninterrupted.
- **Recovery**:
  1. Fix your API Key, Base URL, Model Name, or Custom HTTP Headers under **Settings → Advanced** and click **Save** — this automatically clears the circuit breaker state;
  2. If the player previously fell back to **Source** mode, press **`1` (Translation)** or **`3` (Dual)** (or use the control bar) to switch translated subtitles back on.

### Q4: Test Connection fails with an HTTP 3xx redirect error?
- External API requests intentionally disable HTTP auto-redirects to prevent leaking credentials across hosts.
- Update your **API Base URL** to the final target URL (for example, use `https://` or the final redirected host and path).

### Q5: Privacy & Local Storage Notes
- **Where settings are stored**: External API settings (including your API Key and custom headers) are stored locally in `settings.json` inside the app data folder:
  - **Portable build**: `data\settings.json` next to `TransubPlayer.exe`;
  - **Installed build**: `%LocalAppData%\Transub Player\data\settings.json`.
- **Sharing / backing up**: Before zipping or sharing a portable folder, remove or sanitize `data\settings.json` so you do not leak your API Key or custom auth headers.
- **Log files & redaction boundaries**:
  - The ready external API endpoint is logged to `player.log`, while error and thinking-truncation diagnostics are written to `engine.log`;
  - Endpoint formatting strips embedded URL credentials (`user:pass@`) and query parameters (`?key=...`), and **never logs the API Key field or Custom HTTP Header values**, but it does retain the **URL scheme, host, port, and path**;
  - If your custom gateway embeds a key or token directly inside a URL path segment, inspect and redact `player.log` before sharing it.
