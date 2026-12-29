# AI Agent 串接 ContextHub

先在 Agent 客戶端建立 MCP 連線，再把 [公用 AGENTS.md 範本](AGENTS.template.md) 放入專案指令。連線帳號與端點決定可用工具和存取範圍。專案指令告訴 Agent 要在哪個專案、什麼時候使用工具，不能授予額外權限。

## 設定 MCP 連線

| 使用情境 | MCP URL | 驗證方式 |
| --- | --- | --- |
| 受信任的 Codex 或開發 Agent | `https://context-hub.example.com/mcp` | 使用部署管理者核發的 Bearer token，或依部署設定選用授權方式 |
| ChatGPT 等對話型 Agent | `https://context-hub.example.com/mcp-chat` | 透過該客戶端的 MCP 連線或 App 完成 OAuth 登入 |

將範例網域換成部署的實際網域。使用本機 Docker Compose 時，可在能存取同一主機的客戶端使用 `http://localhost:8092/mcp`，並依該部署的認證設定連線。排程知識治理使用專用的 `/mcp-automation`。端點與權限細節見 [MCP Usage Guide](mcp-usage-guide.md#endpoints)。

### Codex

使用支援 TOML 的 Codex 客戶端時，可在使用者層級的 `config.toml` 加入以下設定。環境變數名稱可依部署調整。

```toml
[mcp_servers.contexthub]
url = "https://context-hub.example.com/mcp"
bearer_token_env_var = "CONTEXTHUB_MCP_TOKEN"
```

讓 Codex 執行程序能讀到 `CONTEXTHUB_MCP_TOKEN` 環境變數。權杖值應透過環境變數或密鑰管理服務提供，請勿放入 repo、`AGENTS.md` 或對話。重新載入客戶端設定，在新的工作階段確認工具是否可用。

### ChatGPT 或其他 MCP 客戶端

ChatGPT 請依 [ChatGPT App connections](../README.md#chatgpt-app-connections) 使用一般 ContextHub App，完成 OAuth 登入後在對話中選用該 App。其他客戶端請依其設定畫面或設定檔選擇 Streamable HTTP，填入對應的 MCP URL 及部署支援的驗證方式。

## 設定 AGENTS.md

1. 確認 repo 在 ContextHub 的正式 `ProjectId`。現有專案沿用原 ID。新專案先決定穩定的 ID，並依 [repo onboarding 指南](repo-onboarding.md#initialize-project-information) 設定 Project Information。
2. 將 [AGENTS.template.md](AGENTS.template.md) 複製到 repo 根目錄並命名為 `AGENTS.md`。已有指令檔的 repo 可合併 ContextHub 段落。換掉 `<PROJECT_ID>`、`<PROJECT_PURPOSE_AND_ENTRY_POINTS>`、`<PROJECT_COMMANDS>`。ContextHub repo 的正式 ID 是 `ContextHub`，可參考 [本 repo 的 AGENTS.md](../AGENTS.md)。
3. 若目錄已有 `AGENTS.override.md`，依客戶端的指令載入規則確認實際使用的檔案，避免兩份指令指定不同的專案。
4. 若客戶端不會讀取 repo 內的 `AGENTS.md`，將相關段落貼入該 Agent 的專案指令，並填入正式 `ProjectId`。

## 驗證串接

從目標 repo 啟動新工作階段，給 Agent 一個需要專案脈絡的唯讀任務，例如「接手這個 repo，整理專案用途、驗證指令與本次工作適用的規範，先不要修改任何檔案」。檢查 Agent 是否讀取預期的指令並主動呼叫 `build_working_context`，以及實際送出的 `projectId`。若要單獨確認 MCP 連線，可在客戶端直接要求呼叫該工具。

工具名稱為 `build_working_context`。請以客戶端顯示的工具 schema 為準，並將 `ExampleProject` 換成正式 ID。

```json
{
  "request": {
    "projectId": "ExampleProject",
    "query": "確認此專案的用途、開發驗證指令與相關工作規範",
    "queryMode": "CurrentOnly"
  }
}
```

- 有 `projectInformation` 時，核對 `projectInformation.projectId` 和專案說明。新專案可以沒有搜尋結果。
- 若 `projectInformation` 缺少或為 `null`，用同一個 `projectId` 呼叫 `project_information_get`，確認是否已建立專案資訊。未確認前先暫停依賴專案身分的寫入。
- 若找不到工具，檢查工作階段的工具清單、端點與授權。若專案不符，核對載入的指令、請求的 `projectId` 和帳號的專案存取權限。
