# ContextHub Architecture

## 1. 目標與定位

ContextHub 是一套給 Codex 使用的外部知識系統。它的目標不是把所有歷史資料直接塞進 prompt，而是讓 Codex 在需要時透過 MCP 或 REST 查詢：

Agent Skills 使用同一 Application/Infrastructure boundary：PostgreSQL 保存 stable Skill identity、不可變 SkillVersion、binding、index generation、resolution pin、telemetry 與 metadata proposal；embedding provider 建立 shadow search generation；檔案系統 adapter 只負責 content-addressed cache 與 execution-isolated materialization。完整契約與 lifecycle 見 [Agent Skills](agent-skills.md)。

AgentExecution 也沿用相同 Application/Infrastructure boundary：PostgreSQL 提供 immutable execution package、atomic claim、lease fencing、checkpoint、idempotent receipt 與 append-only audit；既有 Skills snapshot 與 attempt-scoped resource ResolutionSnapshot 是 runtime integration boundary。詳見 [Agent Execution](agent-execution.md) 與 [ADR](design/agent-execution-architecture.md)。

Foundation C 以同一 PostgreSQL database 內的 `authority`、`audit`、`monitoring` schema 建立明確責任邊界。Business/authorization mutation 與 sanitized immutable outbox 同 transaction 提交；worker 依 `TenantId + ProjectId` 隔離的 scope 非同步建立可刪除、可完整重建的 monitoring projection。Monitoring 故障不回滾既有 authority commit，也不得作為 business/security 決策來源。背景執行採 bounded scope paging 與 batch、fenced lease、cursor/generation、coverage/counts、retry/backoff/dead-letter 與 append-only run event。

- 長期記憶
- 專案事實與設計決策
- 程式碼 / 文件 / 錯誤脈絡
- 使用者顯式偏好
- 部署後的 runtime logs
- 工作上下文與建議測試

它的設計原則是：

- 單機部署
- 純 Docker Compose
- 無外部 embedding API
- PostgreSQL 作為唯一永久資料來源
- Redis 只做快取與協調
- MCP 與 REST 共用同一組 application use cases

## 2. 高階拓樸

```text
Codex / REST Client / Dashboard User
    |
    v
Memory.McpServer
  - /mcp
  - /api/*
  - /health/*
  - /api/performance/measure
    |
    +--> Memory.Application
    |      - memory use cases
    |      - working context builder
    |      - user preference orchestration
    |      - log promotion
    |      - reindex dispatch
    |
    +--> PostgreSQL + pgvector
    |      - memory items
    |      - revisions
    |      - chunks
    |      - vectors
    |      - jobs
    |      - runtime logs
    |
    +--> Redis
    |      - reconstructible cache and signals
    |      - search/context cache
    |      - job signal
    |
    +--> embedding-service
           - ONNX runtime
           - tokenizer
           - /embed
           - /info

Memory.Worker
    |
    +--> PostgreSQL jobs
    +--> embedding-service
    +--> Redis signal

Memory.Dashboard
    |
    +--> Memory.McpServer REST APIs
    +--> Docker socket (read-only)
```

## 3. 服務分層

### 3.1 `Memory.McpServer`

職責：

- 提供 MCP endpoint：`/mcp`
- 提供 REST 診斷與查詢 API：`/api/*`
- 提供 health endpoints：`/health/live`、`/health/ready`
- 提供 runtime status 與 performance probe
- 做 request validation、transport mapping、ProblemDetails

不負責：

- 實作核心業務邏輯
- 直接操作向量或背景 job 流程

`Memory.McpServer` 與 `Memory.ChatGptGateway` 共同引用 `Memory.McpTransport`，以單一 middleware 建立 canonical protocol negotiation boundary。此層只處理 HTTP/JSON-RPC transport 相容性：支援 MCP legacy initialize 與 `2026-07-28` stateless per-request metadata、對已知 ChatGPT legacy 混合形狀做版本限定 normalization，並讓真正的 header/meta mismatch fail closed。它不依賴或修改 governance、retention、OAuth、ACL 或 application/domain 邏輯。

### 3.2 `Memory.Application`

職責：

- `memory_upsert` / `memory_update` / `memory_get`
- hybrid search orchestration
- `build_working_context`
- `user preference` 顯式管理
- `promote_log_slice_to_memory`
- `enqueue_reindex`
- performance probe orchestration
- durable project information and project lifecycle orchestration
- participant-scoped cross-project discussions and project hierarchy metadata
- project work items and checklist completion guards
- non-destructive knowledge review across knowledge, discussions, work items, and governance records

這層是系統的用例核心，REST 與 MCP 都共用這一層。

### 3.3 `Memory.Domain`

職責：

- 定義核心 enum 與 entity
- 提供 memory scope/type、job type/status、vector status 等共識

目前核心 enum 包含：

- `MemoryScope`
  - `User`
  - `Repo`
  - `Project`
  - `Task`
- `MemoryType`
  - `Fact`
  - `Decision`
  - `Episode`
  - `Artifact`
  - `Summary`
  - `Preference`
- `UserPreferenceKind`
  - `CommunicationStyle`
  - `EngineeringPrinciple`
  - `ToolingPreference`
  - `Constraint`
  - `AntiPattern`

### 3.4 `Memory.Infrastructure`

職責：

- EF Core `DbContext`
- PostgreSQL / pgvector 資料存取
- Redis cache / signal
- health checks
- embedding provider adapter
- database log sink

### 3.5 `Memory.EmbeddingServer`

職責：

- 解析 `EMBEDDING_PROFILE`
- 第一次啟動下載 ONNX 模型資產
- 載入 tokenizer 與 ONNX session
- 提供內網 `/embed` API
- 提供 `/info` 給部署驗證

這個 service 是正式部署的 embedding 主路徑。模型、tokenizer 與向量世代的切換契約見 [Embedding tokenizer contract](embedding-tokenizer-contract.md)。

### 3.6 `Memory.Worker`

職責：

- 消費 PostgreSQL durable jobs
- 重建 chunk vectors
- 切換 model/profile 後重跑 embedding
- 與 `embedding-service` 協作完成 reindex

### 3.7 `Memory.Dashboard`

職責：

- 提供高資訊密度的 operations dashboard
- 以 cookie auth 提供單一 admin 登入
- `/login` 採 static SSR，保留一般 HTTP POST 與 antiforgery 驗證；不在登入頁建立會被提交導頁中止的 Blazor circuit。
- 登入頁以 `ExcludeFromInteractiveRouting` 切換呈現方式；登入後的 Dashboard 頁面維持 `InteractiveServer`，包含 Graph 更新與鍵盤互動。
- 顯示 runtime 參數、Docker / Compose 資源、memory/log/job/storage explorer
- 透過 `mcp-server` 的 REST API 讀取業務資料
- 透過唯讀 Docker socket 顯示容器即時狀態

## 4. 容器與基礎設施

### 4.1 `embedding-service`

用途：

- 模型下載
- tokenization
- ONNX inference
- `query:` / `passage:` prefix 注入
- mean pooling + L2 normalization

對外介面：

- `GET /health/live`
- `GET /health/ready`
- `GET /info`
- `POST /embed`

### 4.2 `mcp-server`

用途：

- Codex MCP 入口
- REST 查詢與診斷入口
- 整體系統的主要 API gateway

對外介面：

- `POST/GET /mcp`
- `GET /api/status`
- `GET /api/memories/search`
- `GET /api/logs/search`
- `POST /api/context/build`
- `POST /api/performance/measure`
- `GET /api/user/preferences`
- `POST /api/user/preferences`
- `PATCH /api/user/preferences/{id}`

### 4.3 `worker`

用途：

- 處理 `memory_jobs`
- reindex vectors
- model switch 後補齊資料

### 4.4 `dashboard`

用途：

- 管理主控台
- Overview / Runtime / Memories / Preferences / Logs / Jobs / Storage / Performance
- Docker host / compose stack 即時監控

對外介面：

- `GET /health/live`
- `GET /health/ready`
- `/login`
- `/`
- `/runtime`
- `/memories`
- `/preferences`
- `/logs`
- `/jobs`
- `/storage`
- `/performance`

### 4.5 `postgres`

用途：

- 永久資料存放
- pgvector 向量檢索
- FTS keyword 檢索
- durable jobs
- runtime logs

### 4.6 `redis`

用途：

- search/context validity 依 PostgreSQL transactional scope revision；Redis 不作版本權威
- search/context cache
- job signal

限制：

- 不保存永久記憶
- 不是 background job source of truth

## 5. 資料模型

### 5.1 `memory_items`

系統中的記憶主體，代表一個可管理的 knowledge object。

主要欄位概念：

- `id`
- `external_key`
- `scope`
- `memory_type`
- `title`
- `content`
- `summary`
- `tags`
- `source_type`
- `source_ref`
- `importance`
- `confidence`
- `version`
- `status`
- `metadata_json`
- `created_at`
- `updated_at`

`importance` 與 `confidence` 的 canonical scale 是含端點的 `[0,1]` decimal；例如 `0.95` 合法，裸值 `95`、`100` 或 `101` 必須 fail fast，禁止以除以 100 等 heuristic 自動正規化。此契約同時套用於 `memory_items` 與 `conversation_insights`，由 API/MCP producer validation、`SaveChanges` 前的 tracked-entity validation，以及 PostgreSQL `CHECK` constraint 分層防守。若 migration 發現既有資料超出範圍，會拒絕套用並要求明確稽核，不會靜默改寫或刪除資料。`Percent100` scale 目前不受支援；只有直接 producer evidence 證明有實際需求時，才能另行設計明確且不可混用的 scale contract。

在 `[0,1]` 契約建立前已存在、且找不到可證明精確 replacement 值的 malformed 歷史資料，不得以數值大小推定 scale。這類資料只可透過 authority-bound、exact-set migration 進入 append-only `RequiresHumanDecision` quarantine：transaction 必須先保存原始 row 與所有會受關聯刪除影響的 aggregate、完成 hash/read-back，再將其移出正式 actionable tables。任何清單漂移、額外 malformed row、缺漏 aggregate 或非法 replacement 都必須整體 rollback。quarantine evidence 禁止 update、delete 與 truncate；正式 `memory_items`、`conversation_insights` 仍維持 unconditional `[0,1]` constraint，不因歷史例外形成第二套 numeric contract。

### 5.2 `memory_item_revisions`

用來記錄每次更新後的版本快照。

用途：

- provenance
- 歷史追蹤
- rollback 線索
- archive/restore 變更痕跡

### 5.3 `memory_item_chunks`

檢索單位，不直接拿整份文件做單一 embedding。

主要欄位概念：

- `memory_item_id`
- `chunk_kind`
- `chunk_index`
- `chunk_text`
- `metadata_json`
- `content_tsv`

### 5.4 `memory_chunk_vectors`

每個 chunk 的向量版本表。

主要欄位概念：

- `chunk_id`
- `model_key`
- `dimension`
- `status`
- `embedding`
- `created_at`

這個設計允許：

- 不同 model key 共存
- model switch 後保留舊向量一段時間
- 逐步平滑切換

### 5.5 `memory_jobs`

durable background jobs。

主要用途：

- `Reindex`
- `Cleanup`

### 5.6 `runtime_log_entries`

DB-first logs 的主表。

主要欄位概念：

- `service_name`
- `category`
- `level`
- `message`
- `exception`
- `trace_id`
- `request_id`
- `payload_json`
- `created_at`

### 5.7 `memory_links`

預留的關聯表，用來表達 item 與 item 之間的語意關係。

可用於未來擴充：

- `depends_on`
- `related_bug`
- `derived_from`
- `related_decision`

### 5.8 專案協作資料

專案協作資料與 durable memory 分開儲存，避免把尚未定案的討論或待辦混入檢索知識。

- `project_information`
  - 每個 `ProjectId` 的正式名稱、描述與 lifecycle 狀態
  - `build_working_context` 會將其作為固定背景帶回
- `project_hierarchies`
  - 父子 repo 的組織關係；不授予 token 存取權，也不會複製記憶
- `discussion_threads`、`discussion_participants`、`discussion_messages`
  - host project 與明確 participant scope 的跨專案討論
  - 討論訊息不會自動成為 memory 或 conversation insight
- `project_work_items`、`project_work_item_checklist_items`
  - 使用者管理的專案代辦、tag、priority、due date 與檢核清單
  - 代辦有未完成的 checklist item 時不得轉為 `Completed`

這些資料都必須通過相同的 tenant、owner 與 `ProjectId` authorization 檢查；它們不是共享知識或自動化 governance suggested action 的替代品。

## 6. User Preference 設計

這是 ContextHub 用來「顯式了解使用者」的正式能力。

### 6.1 設計原則

- 不做自動偷存
- 不做背景自動人格抽取
- 只有 MCP tool / REST API 顯式寫入才算正式偏好

### 6.2 存放方式

user preference 仍然存進既有 memory tables，不新增獨立 preference table。

固定規則：

- `scope = User`
- `memory_type = Preference`
- `source_type = user-preference`
- `source_ref = stable preference key`

`metadata_json` 目前至少包含：

- `kind`
- `rationale`

### 6.3 為什麼這樣設計

優點：

- 可控
- 可稽核
- 不容易產生髒記憶
- 維護成本低

代價：

- 需要顯式整理偏好
- 不會自動從對話推斷新偏好

### 6.4 在 working context 裡的作用

`build_working_context` 會固定帶回：

- `userPreferences`

排序規則：

1. 先對 user preference 做 hybrid search
2. 若 query 完全沒有命中，再用 `importance + confidence + updated_at` fallback

## 7. Chunking 策略

ContextHub 的檢索不是以整份文件為單位，而是以 chunk 為單位。

### 7.1 原因

- 避開模型 token 上限
- 提高搜尋精度
- 降低無關內容污染
- citation 更精準

### 7.2 目前策略

- 文件
  - 以段落 / heading 分段
- 程式碼
  - 以 function / class / block 為優先
- 日誌
  - 以時間窗、incident window、關聯訊息為主

### 7.3 檢索粒度

```text
source document / code / logs
    -> chunking
    -> memory_item_chunks
    -> FTS + vector retrieval
    -> regroup to memory_items
```

## 8. Hybrid Search 流程

Keyword 與 vector SQL 在排序及候選 `LIMIT` 前套用 project、tenant 與 owner 範圍，避免其他使用者的高分 chunks 耗盡可見候選。一般 Member／Admin 僅取自己的資料；具 tenant/user 的 service actor 保留同 tenant 範圍，背景 global service 保留全域範圍。Application 層仍複核授權及資料可見性，store 每次讀取呼叫當下的 actor，不能在建構時固定。已登入但缺少 tenant/user 的非 service actor 直接讀取 store 時也會被拒絕。

Search、WorkingContext 與 SemanticHits 結果鍵使用 `cache:v4`，隔離舊版候選篩選與 ProjectId identity 契約；Dashboard memory 與 log 結果鍵使用 `cache:v3`，embedding 快取仍依各自 model key 區隔。ProjectId 保留原始拼寫，大小寫等價與 revision 別名彙總見 [Project identity](project-identity-contract.md)。升級初期結果需重新暖機，舊鍵由原 TTL 到期回收。此篩選保證候選符合既有 actor 範圍，不保證每次搜尋都能回傳完整文件數；chunk 重複、狀態篩選與模型品質仍會影響召回。

```text
query
  -> keyword search on chunks
  -> query embedding
  -> vector search on chunk vectors
  -> merge score
  -> regroup to memory items
  -> build working context
```

### 8.1 Keyword Search

- 使用 PostgreSQL FTS
- 搜尋目標是 `memory_item_chunks.content_tsv`

### 8.2 Semantic Search

- query 先轉 embedding
- 對 `memory_chunk_vectors.embedding` 做 pgvector nearest-neighbor search

### 8.3 Merge Score

目前是簡單加權融合：

- keyword score
- semantic score
- item importance / confidence

### 8.4 Regroup

chunk 命中後再 regroup 成 item，避免同一份 memory 因多個 chunk 重複灌入結果。

## 9. Working Context Builder

`build_working_context` 不回傳單一自由文字 blob，而是回傳結構化結果。

輸出欄位：

- `facts`
- `decisions`
- `episodes`
- `artifacts`
- `recentLogs`
- `userPreferences`
- `suggestedTests`
- `citations`
- `projectInformation`

`projectInformation` 是固定的專案背景；task-shaped query 命中的 facts、decisions、artifacts 與 episodes 則仍由檢索層決定。跨專案 discussion 與 project work item 不會因為同一個 `ProjectId` 而被自動併入 working context。

### 9.1 為什麼要結構化

優點：

- Codex 可以穩定消費
- 容易做前後版本比較
- 不會把所有上下文揉成一團

## 10. MCP 與 REST 合約

### 10.1 MCP

入口：

- `POST/GET /mcp`

主要 tools：

- `memory_search`
- `memory_get`
- `memory_upsert`
- `memory_update`
- `build_working_context`
- `enqueue_reindex`
- `log_read`
- `log_search`
- `promote_log_slice_to_memory`
- `user_preference_upsert`
- `user_preference_list`
- `user_preference_archive`
- `project_information_get` / `project_information_upsert` / `project_information_update_lifecycle`
- `discussion_thread_*`（含 close / archive / restore）與 `project_hierarchy_*`
- `project_work_item_create` / `project_work_item_update` / `project_work_item_checklist_update` / `project_work_item_archive` / `project_work_item_restore` / `project_work_items_list`
- `daily_memory_review`

### 10.2 REST

用途：

- 存活檢查
- 黑箱測試
- probes and external automation
- 人工查詢與除錯

主要 endpoints：

- `GET /health/live`
- `GET /health/ready`
- `GET /api/status`
- `GET /api/dashboard/overview`
- `GET /api/dashboard/runtime`
- `GET /api/memories`
- `GET /api/memories/search`
- `GET /api/memories/{id}`
- `GET /api/memories/{id}/details`
- `GET /api/logs/search`
- `GET /api/logs/{id}`
- `POST /api/context/build`
- `POST /api/performance/measure`
- `GET /api/jobs`
- `GET /api/jobs/{id}`
- `POST /api/jobs/reindex`
- `GET /api/storage/tables`
- `GET /api/storage/{table}`
- `GET /api/user/preferences`
- `POST /api/user/preferences`
- `PATCH /api/user/preferences/{id}`
- `GET/PUT/POST /api/project-information/*`
- `GET/POST/PUT /api/discussions/threads/*`
- `GET/POST/PUT /api/work-items/*`
  - 待辦清單的選用 `query` 會在既有專案、執行狀態、定義成熟度及封存條件內，比對標題、描述和標籤，然後依原排序與 `offset`、`limit` 分頁。搜尋文字最多 200 字元，空白沿用原清單查詢。
- `POST /api/knowledge-reviews`

### 10.3 MCP 與 REST 的關係

- 不拆第二套 `memory-api`
- REST 與 MCP 共用 `Memory.Application`
- 這能降低契約分裂與維護成本

## 11. Background Jobs

### 11.1 基本流程

```text
memory_upsert / memory_update / enqueue_reindex
    -> create memory_jobs row
    -> publish Redis signal
    -> worker polls pending jobs
    -> worker calls embedding-service
    -> worker writes memory_chunk_vectors
```

### 11.2 為什麼 source of truth 在 PostgreSQL

因為 Redis 不適合當永久 job ledger。

目前分工：

- PostgreSQL
  - durable state
  - status transition
  - error record
- Redis
  - job wake-up signal
  - cache invalidation 協調

## 12. DB-first Logs

ContextHub 不依賴大量實體 log files 作為主要查詢來源。

### 12.1 流程

```text
app structured logs
  -> in-memory queue
  -> background batch writer
  -> runtime_log_entries
  -> log_search / log_read
  -> promote_log_slice_to_memory
```

### 12.2 好處

- 適合讓 Codex 查詢事實
- 不需要去 tail 不同容器的原始檔案
- 可以直接以 `service / level / trace_id / request_id / time range` 做查詢

### 12.3 角色分工

- Docker container logs
  - 短期保底
  - rotation
- PostgreSQL runtime logs
  - 正式查詢來源
  - 可被 MCP / REST 使用

## 13. Embedding 架構

### 13.1 正式主路徑

正式路徑是：

- `mcp-server` / `worker`
  - 使用 `HttpEmbeddingProvider`
- `embedding-service`
  - 實際執行 ONNX inference

### 13.2 為什麼不讓每個服務自己載 ONNX

如果 `mcp-server` 和 `worker` 都各自載模型：

- 容器更重
- 模型切換更複雜
- 記憶體重複消耗
- 部署驗證更分散

因此採單一 `embedding-service` 是較穩妥的 production 方案。

### 13.3 `EMBEDDING_PROFILE`

主要主參數：

- `compact`
  - `intfloat/multilingual-e5-small`
  - 384 維
  - 512 tokens
- `balanced`
  - `intfloat/multilingual-e5-base`
  - 768 維
  - 512 tokens

覆寫參數：

- `EMBEDDING_MODEL_ID`
- `EMBEDDING_DIMENSIONS`
- `EMBEDDING_MAX_TOKENS`
- `EMBEDDING_INFERENCE_THREADS`
- `EMBEDDING_BATCH_SIZE`

### 13.4 為什麼只推薦平常改 `EMBEDDING_PROFILE`

因為它能同時改變：

- 模型
- 維度
- 預設 token 上限
- 推論 threads
- 批次策略
- 整體 CPU / RAM 壓力

這是最符合團隊維運成本的主入口。

## 14. 模型切換與 reindex

切換 profile / model 時的正式流程：

1. 修改 `.env`
2. 重啟 `embedding-service`、`mcp-server`、`worker`
3. 驗證 `/api/status` 與 `/info`
4. 執行 `enqueue_reindex`
5. 等 worker 重建向量

### 14.1 為什麼一定要重跑向量

因為模型一旦換掉，向量空間就變了。

即使：

- 維度相同
- 模型名稱很像

舊向量也不能安全當成新模型的檢索基礎。

## 15. 配置與運維

### 15.1 三層資源概念

#### Docker host memory

這是 Docker Desktop / WSL2 的總 RAM 配額，不是專案參數。

#### 應用層資源策略

這是 ContextHub 的主入口：

- `EMBEDDING_PROFILE`

#### Container hard limit

Compose `mem_limit` 是可選保護機制，不是主要調整手段。

### 15.2 一般建議

- 先調整 Docker host memory
- 再用 `EMBEDDING_PROFILE` 決定整體 embedding 資源壓力
- 最後才考慮 per-container hard limit

## 16. 安全邊界

### 16.1 目前系統邊界

- `embedding-service` 只透過 compose 內網呼叫
- `mcp-server` 是唯一外部 API 入口
- `dashboard` 是外部管理 UI 入口，但業務資料仍回到 `mcp-server`
- `dashboard` 透過 read-only Docker socket 讀取 compose metrics
- PostgreSQL / Redis 由 compose 管理

### 16.2 尚未納入的進階議題

目前沒有重點實作：

- 多租戶 auth
- row-level isolation
- secret rotation
- API rate limiting / quota

這些可視需求在後續版本再加入。

## 17. 測試策略

### 17.1 Unit Tests

驗證：

- chunking
- deterministic embedding
- profile resolver

### 17.2 Integration Tests

驗證：

- memory workflow
- user preferences
- reindex / model key switch
- DB log ingestion

### 17.3 MCP Protocol Tests

驗證：

- `/mcp` Streamable HTTP
- MCP `2026-07-28` stateless request/response lifecycle with per-request protocol metadata
- legacy `initialize` compatibility without server-side transport sessions
- `tools/list`
- `tools/call`
- `user_preference_*`
- memory / log / context flow

### 17.4 Compose Smoke Tests

驗證：

- `docker compose up`
- `health/ready`
- `/api/status`
- `/api/performance/measure`
- `dashboard` login / overview

## 18. 目前值得現在做與不值得現在做的事

### 值得現在做

- 明確 user preference 管理
- 自建 ONNX embedding service
- `EMBEDDING_PROFILE` 單一配置入口
- DB-first logs
- MCP + REST 共用用例層
- Dashboard 管理台

### 建議延後

- 多租戶
- 自動從對話抽取人格偏好
- 複雜 reranker
- 額外拆獨立 `memory-api`
- 完整 RBAC / 多管理者後台

原因很直接：

- 現在先做這些，會增加 deploy、auth、telemetry、維運複雜度
- 對當前單機 Codex integration 的直接價值不高

## 19. 架構結論

ContextHub 的核心價值不在於「多一個資料庫」，而在於把這些能力收斂成可被 Codex 使用的穩定系統：

- 明確的 memory model
- 結構化 working context
- 可查詢的 runtime facts
- 顯式的 user preference
- 可演進的 embedding runtime
- 單機可落地的 Docker Compose 拓樸

這讓它更像一個可維護的外部記憶系統，而不是一堆散落的 prompt 與腳本。
## 20. Durable knowledge governance snapshots

`knowledge_review` reuses the Application-layer governance engine for every governed data surface: Project Information, project hierarchy, Project/Shared knowledge, preferences, artifacts, discussions, work items, conversation insights, Suggested Actions, proposals, and bounded runtime-log partitions. A unified compact item model supplies classification, recommended action, risk, authority and related resources, reason codes, and `governanceRunId`. Each surface reports independent coverage counters; global coverage is complete only when every surface is complete and has no remaining pagination. Normal unfinished business work items are counted separately and never prevent knowledge/data convergence.

`governance_batch_execute` consumes that plan through the shared Application use cases used by REST, `/mcp`, and `/mcp-chat`. Both MCP publications use one canonical request/result type and one versioned tool description containing `ToolContractVersion`, `SchemaHash`, and `PublishedCatalogVersion`; a caller that supplies a mismatched version or hash fails closed with `SchemaCapabilityMismatch`. The restricted publication also derives a deterministic hash from the complete tool-name set and includes release, App-facing catalog version, and hash in MCP `serverInfo.version`, preventing connector discovery caches from silently reusing an older catalog for a newer release. The three contract/receipt reads explicitly publish the complete ChatGPT-compatible annotation tuple (`readOnlyHint=true`, `destructiveHint=false`, `openWorldHint=false`, `idempotentHint=true`); leaving the SDK default `destructiveHint=true` on a read-only tool creates a contradictory descriptor that can be omitted by the final App projection even though raw `tools/list` still contains it. Its versioned cursor binds the actor/tenant, project scope, execution-policy hash, logical position, item key, version, and expiry. It deliberately does not bind continuation to one snapshot ID: after same-run re-review, the execution ledger suppresses already terminal items and maps the previously issued cursor to the new snapshot. Retention lifecycle transitions use distinct item keys, while semantic exceptions use evidence-versioned keys so a related evidence or policy change can reopen an item without replaying unrelated terminal work. Re-review snapshots are generation-based: a completed batch after the latest generation creates the next immutable generation, while retrying a re-review without another completed batch replays the same generation. Each execution remains bounded by mutation count, elapsed time, and cancellation. Successful, no-op, deferred, and user-decision items advance independently, while failed or unknown outcomes retain their cursor and audit evidence; dry-run results never enter the terminal ledger. Exact request replay returns the persisted result instead of repeating proposals or mutations, even after later snapshot generations exist.

Scheduled Automation does not use that broad interactive catalog. A second deployment mode of the same authenticated gateway publishes `/mcp-automation` with a distinct OAuth resource audience and mandatory `governance:scheduled` scope. Its four-tool catalog contains contract read, full server-side review, a fixed-policy reversible executor, and receipt read-back only. The execute schema cannot express ProjectIds, arbitrary actions, risk levels, dry-run, execution mode, hard-delete, matured-delete, or retention maturity. Internally it maps to the shared Application executor with `Scheduled`, low-risk, fixed reversible actions and both deletion flags false; an additional actor-scope guard rejects any persisted plan item that is non-reversible, approval-required, above Low risk, or outside the fixed allowlist before mutation. The existing OAuth issuer may authorize both gateway resource audiences, but tokens remain audience-bound: an automation token is accepted only by `/mcp-automation`, while the general gateway does not map `governance:scheduled` into its application actor scopes. This keeps `/mcp`, `/mcp-chat`, REST, and interactive admin behavior compatible while making the Automation connector's discoverable authority structurally least privilege.

Durable knowledge authority is explicit rather than inferred only from semantic similarity. A Memory may be `Current`, `Superseded`, `Historical`, or `Pending`, with optional validity windows, reciprocal `supersedes` / `supersededBy` links, and separate successor evidence. PostgreSQL constraints and triggers keep those relationships within one tenant, owner, ProjectId, and memory scope, reject self-reference, branching, and cycles, and preserve historical rows instead of deleting them. Retrieval applies authority precedence after actor/project filtering and on both cache-hit and cache-miss paths: Current claims rank ahead of Superseded or Historical evidence, while ambiguous competing claims remain visible with a conflict marker instead of selecting a silent winner. Governance may reversibly archive a stale predecessor only after immediate read-back proves one active Current successor, reciprocal same-scope links, effective validity windows, separate durable evidence, and no critical, legal/privacy, protected, read-only, high-risk, or irreversible human gate. Legacy metadata alone never authorizes that mutation. An exact mechanical duplicate merge persists the reciprocal typed pair atomically and records its durable governance-finding reference for audit, but that external reference is not promoted to strong successor evidence for a later unrelated stale-archive decision.

Governed exceptions persist the block time, last reevaluation, stable last-evidence-change time, reason taxonomy, and retry count. A missing legacy fingerprint is backfilled without reopening; later authority, relationship, raw retrieval-hit, retention, or scoped lifecycle evidence changes can reopen `Deferred` and `RequiresUserDecision` work for bounded reevaluation. `HostBlocked` remains latched even if the candidate disappears or evidence changes, records the new evidence watermark once, and requires an exact, audited manual reopen. Exact manual retry replay does not increment the retry counter or emit another audit event.

Scheduled execution binds an automatic Insight skip to the exact Memory that the review selected. The skip transaction takes a PostgreSQL row share lock on that Memory and rechecks that it is the only currently effective, active authority matching the Insight's normalized title and summary. When the Insight or its evidence changes, the batch records a decision requiring fresh review and leaves the Insight unchanged. An Insight that another run already closed is recorded as a no-op.

Scheduled review and execution persist the current run's reliability evidence without rebuilding the historical summary. `scheduled_governance_run_get` reads the authorized receipt, related batch state, and lineage from one database snapshot. A commit after that snapshot becomes visible on the next read. Recovery callers can set `includeReliabilityHistory: false` to omit the historical summary and its derived proofs. By default, the service loads that history after releasing the receipt snapshot. Gateway timing logs distinguish review, single-run receipt, and receipt with history.

Reliability qualification requires the configured environment, configuration digest, and epoch digest to match the current committed authority epoch for the authenticated tenant and owner. The service checks the configuration and epoch generation before and after reading evidence. If either becomes unavailable or changes, the observation has no current authority. Historical observations retain their captured epoch.

Scheduled reliability evidence is persisted as an actor-scoped server projection and exposed only as nested read-only data on `scheduled_governance_run_get`; it does not add a fifth tool or broaden OAuth authority. Verified natural-origin records are stored as minimal append-only digests rather than raw attestation, audit, prompt, token, or user payloads. A run qualifies only when a platform-signed `NaturalSchedule` attestation and an authenticated immutable control-plane execution audit independently bind the exact actor, project scope, run, slot, initial review request, receipt, audience, contract, catalog, runtime, and the current server-owned authority epoch, while the immutable server receipt separately proves coverage, decision obedience, mutation safety, and executor boundaries. Authority values come only from trusted deployment configuration; missing or malformed values fail closed. A tenant/owner/environment-scoped append-only authority-epoch ledger provides the internal predecessor compare-and-advance, durable generation ordering, and non-reuse primitive required by a future trusted verifier. It exposes no HTTP/MCP writer or additional OAuth scope and is not, by itself, platform cryptographic authority. The internal evidence writer checks the expected epoch and its bound configuration digest under the same transaction-scoped PostgreSQL lock as epoch advancement. It holds the lock through evidence commit and rejects a replay from a historical epoch. Production ingestion still requires a trusted platform verifier. Missing, invalid, unavailable, replay-conflicting, or ambiguous evidence fails closed as `Unattested`; a later authoritative audit may be reflected by read-only re-evaluation without rewriting the receipt or reliability ledger. The calculator canonicalizes exact replay, ignores manual and non-scheduled runs, detects missing, duplicate, and out-of-order schedule slots, rejects an absent or reused signed slot identity independently of cadence timestamps, binds runs to contract/catalog/runtime identity, and resets continuity on relevant deployment or configuration changes. A signed `ExpectedAtUtc` is the only slot authority for qualification. The nearest intended slot resolved from `IntendedTimeZoneId` and `IntendedLocalRunTimes` remains useful for drift observability but cannot establish provenance. `SchedulerTimeZoneId` and `SchedulerLocalRunTimes` are persisted audit metadata describing host compensation, not an alternate authority; tests require the configured Asia/Tokyo compensation to map to the same UTC slots as the intended Asia/Taipei cadence. ContextHub cannot change the host scheduler timezone, and schedule-aligned timing alone is never accepted as natural-run provenance.

OAuth client registration is CIMD-first for MCP `2026-07-28`, with DCR retained as a bounded
compatibility path and configured static clients preserved. The authorization server advertises
CIMD only when enabled. Each CIMD fetch requires a stable HTTPS URL `client_id`, exact document
identity and redirect binding, public-only DNS answers, connection pinning to the validated DNS
result, and per-hop validation across bounded redirects. Response type, size, timeout, and JSON
ambiguity are fail-closed. Authorization codes bind client, redirect, PKCE `S256`, scope, resource,
and issuer; issued access tokens use the resource as their sole audience. General and automation
gateway metadata publish distinct scope/resource contracts, so a token or scheduled scope cannot
cross surfaces. Public routing keeps `/oauth/chat/*` and `/userinfo` on the shared issuer hosted by
the general gateway. That issuer may validate the two explicitly configured audiences so OIDC
userinfo remains usable, while a separate resource-endpoint boundary requires the exact local
audience on `/mcp` and `/api/status`; recognizing an issuer token is therefore not equivalent to
granting general gateway authority.

Autonomous retention is a separate lifecycle, not a hard-delete switch. Typed policy classifies protected durable knowledge and short-lived machine data, then persists `memory_retention_states` through `Quarantined -> Eligible -> Matured`. Every review revalidates hits, links, authority, replacement completeness, legal/security holds, active jobs, related active Work Items and Discussions, project relationships, importance, confidence, and policy version. Any blocker clears `DeleteEligibleAt`; removal of that blocker starts a new full grace period. Scheduled `AllowHardDelete` remains invalid, and an external scheduled `MaturedDelete` request fails closed as `HostBlockedMaturedDelete` without mutation. The existing Worker hosts a policy-bound executor that accepts no resource identifier: it claims bounded owner-scoped queue batches with `FOR UPDATE SKIP LOCKED`, releases failed or cancelled claims durably, establishes the owning tenant/user boundary, and calls the same retention service for immediate full revalidation. The final delete transaction also coordinates with the writers of text-based Work Item, Discussion, hierarchy, and job evidence so a newly committed reference cannot race past revalidation. A valid item produces one atomic logical effect: create `resource_tombstones` plus security audit and remove original content, chunks, vectors, revisions, links, and retention state. The tombstone contains identifiers, hashes, classification, archive/delete times, policy, reason codes, replacement, run, and audit references, but not original content. Existing unique constraints make retries and queue replay return the original logical result without a second delete or tombstone. If a worker stops after tombstone commit but before receipt commit, recovery pages run identities first and then reads every tombstone for each selected run, so a run larger than the discovery page cannot be sealed with a partial receipt.

Every review, received execution request, terminal contract/host-blocked outcome, and internal retention batch appends an immutable `governance_run_receipts` event. `governance_run_get` reads the latest cumulative receipt for one run and enriches it from the durable batch ledger with request identity hashes, received/executed state, cursor, latest snapshot generation, re-review state, result counters, and audit IDs. This is the read-only recovery path after a client timeout, 502, or otherwise unknown host outcome; callers inspect it before deciding whether an exact replay is necessary. The receipt preserves the tool-contract version, schema hash, and published catalog version that produced the run instead of relabeling historical evidence with the server's current contract. `governance_runs_list` returns a bounded actor/project-scoped list. Receipts separate current candidates, execution-actionable items, governed exceptions, and new/resolved/unchanged/escalated exception deltas; they never store governed request content and revalidate tenant, owner, and current project grants on every read.

The autonomous semantic decision layer resolves reversible, non-Critical candidates only when their evidence meets the configured confidence threshold and deterministic authority read-back succeeds. Decision, Fact, high-importance knowledge, legal/privacy decisions, protected destruction, external authorization, and unresolved equal-authority conflicts remain human decisions. Deferred and RequiresUserDecision findings/insights persist an evidence fingerprint; related Memory, Project Information, hierarchy, Work Item, Discussion, proposal/action, or policy changes automatically reopen them. HostBlocked remains explicitly audited and does not auto-loop.

## 21. Managed Files, DLP, and canonical tag governance

Managed Files separate logical identity from encrypted storage. `FileAsset` is the stable logical file, `FileVersion` is immutable content history, and `ManagedObject` remains an internal data-plane reference. Public contracts expose logical IDs, lifecycle, DLP state, and safe display metadata only. They never expose object keys, provider routing, encryption metadata, or cross-owner dedup evidence.

The create-intent path acquires an owner-scoped advisory lock before evaluating authorized candidates. Exact same-name/same-content uploads reuse the existing logical version, same-name/different-content creates a new version, and different-name/same-content may reuse the encrypted blob while keeping a distinct logical asset. Candidates outside the actor's effective project/owner scope are indistinguishable from absence. Unassigned uploads remain visible only to their owner or an administrator.

The DLP state machine preserves or raises existing classification during ordinary assessments. Scanner or parser failure, malware, credential material, unsupported content, archive bombs, embedded payloads, and classification ambiguity are quarantined or blocked. A critical finding that requires quarantine still takes effect when an available scanner reports it and the parser does not support the file. Download authorization first resolves the logical version, then requires an allowed DLP state and the Foundation A `download` right. Representations inherit their source classification.

The optional file scan policy reconciles Ready versions against the scanner-set and policy versions configured for the deployment. Set `MANAGED_FILE_SCAN_POLICY_SCANNER_SET_VERSION` and `MANAGED_FILE_SCAN_POLICY_VERSION` to the approved current versions before enabling `MANAGED_FILE_SCAN_POLICY_ENABLED`. Apply the same policy to every assessment replica and worker together. At startup and on the existing managed transfer reconciliation interval, the worker checks at most twice the configured batch size and marks at most one batch. It keeps an in-memory cursor through the highest matching UUID observed at the start of the pass. The next pass can retry locked rows. Each affected version becomes NeedsRescan in one transaction with its audit event and projection invalidation. Its classification and last actual scan evidence remain intact. A scanner integration must submit the reassessment through the existing authorized endpoint. A pending reassessment requires the current classification revision and both configured version identifiers.

The file search projection sweep reads up to 64 candidates per page through the highest UUID seen at the start of the sweep. It attempts the existing file security transaction lock without waiting and rereads each candidate after acquiring the lock. The sweep continues past a busy file or an individual database failure. A later sweep checks the persisted state again. The worker records repair, deferral, and failure counts and postpones legacy physical deletion for any incomplete sweep.

An external high-assurance approval binds the quarantine release to the actor, file version, and current classification revision. A successful request returns `StartedRescan` and records an approved pending review. The file version keeps its `Quarantined` lifecycle and classification with `NeedsRescan` set. When the authority is unavailable, the operation returns `RequiresExternalApproval` and keeps the file version's state.

The security assessment endpoint returns `409 FileClassificationConflict` for a stale classification revision and `409 FileSecurityAssessmentConflict` when the current version requires a recorded rescan approval or would be downgraded automatically. A complete reassessment can resolve an initial scanner or parser outage when the version is pending rescan, the accepted assessment history contains no completed scan, and the only stored findings are recorded system failures. The request must include the current classification revision. Once authority and revision checks pass, invalid assessment fields return `400 InvalidFileSecurityAssessment` without including the submitted report. Each report accepts up to 256 finding entries and 1,024 completed scanner rule entries before deduplication. Reports above either limit return the same 400 response and leave the file and its review state unchanged. Identical findings within one report are counted once. If an approved rescan is incomplete, a valid report returns the existing version and records the denial in the audit log.

To complete the approved review, a security-authorized assessment must supply the returned `expectedClassificationRevision`, a complete scanner and parser assessment using the configured version pair when the scan policy is enabled or the recorded version pair otherwise, and `completedScannerRuleIds` covering every active finding absent from the report. Current high-severity findings and reproduced prior high-severity evidence keep the version quarantined. A qualifying assessment preserves historical finding evidence, resolves findings covered by the rescan, and records the new classification and audit outcome. Both file security endpoints return HTTP 409 with `FileClassificationConflict` when the expected revision is stale or a pending rescan omits it.

Logical deletion is archive-first and preserves legal holds and references. Primary deletion, backup-retention pending, fully expired, and verified states remain distinct so user-visible status does not claim provider backup deletion before evidence exists. Reconciliation is bounded and idempotent.

Canonical tag telemetry stores a normalized query hash, result count, selected tag, locale, and source but not the raw query. Daily aggregates feed deterministic 7/30/90-day quality windows. Merge preview and apply preserve bindings and a redirect from the superseded tag; split preview never guesses membership and requires an explicit candidate set. Rename and deprecation are lifecycle operations, while background reconciliation rebuilds aggregates and expires stale suggestions without silently deleting canonical history.

The explicit telemetry endpoint accepts optional `resultCount` and `locale` fields. It records events only for a canonical tag owned by the authenticated caller in an authorized project. A result count of zero represents a search with no results. Omitting either field leaves its stored value unset, including for historical events. The endpoint validates the locale and stores its canonical form. Existing telemetry events remain the unit counted by daily quality aggregates.

`POST /api/canonical-tags/split-preview?projectId=…` prepares a pending split proposal for the tag owner with security-management and project-write access. The existing project-in-path route uses the same checks. Send the source tag ID and up to 5,000 explicit resource IDs. Each distinct ID must identify one active binding of the source tag in the same tenant, owner, and project. Missing, historical, and ambiguous bindings all return the same conflict. Validation and proposal creation share the tag mutation lock. A successful response includes the pending proposal ID, source revision, candidate IDs, and active binding total. Repeating the same verified snapshot returns the existing pending proposal. The preview records a proposal and leaves bindings unchanged.

`GET /api/canonical-tags/split-review?projectId=…&proposalId=…&targetId=…` reviews one verified pending proposal against a distinct active target owned by the same user. It returns both revisions, the affected binding count, active and historical target conflicts, and an impact fingerprint. `POST /api/canonical-tags/split/confirm?projectId=…` accepts that proposal ID, target ID, both reviewed revisions, and the impact fingerprint. The service recomputes the review under the tag mutation lock. Changed observations or historical target bindings prevent the entire operation. Confirmation moves the reviewed memberships, retaining the source binding history and any existing active target binding. Both tags remain active, and unselected bindings stay in place. The proposal records the committed outcome, and an exact retry returns the same receipt with `replayed` set.

Project Information exposes this workflow in the tag registry. Select or enter active tag IDs, create a proposal from explicitly supplied resource IDs or resume an existing proposal, and review the impact before confirming. Paste a short list or import a UTF-8 text file with one resource ID per line for larger candidate sets. If the confirmation response is interrupted, the Dashboard can resend the exact reviewed request within the same account, session, and project.

In the Dashboard project’s tag registry, eligible owners and administrators can review the count of active bindings before confirming a rename or deprecation. Rename preserves the previous canonical name as an alias in the original owner’s scope. Deprecation prevents new use of the tag in assignment while preserving existing bindings. Apply checks the reviewed revision and binding count under the tag mutation lock. The Dashboard checks the new status, revision, and committed governance audit ID before refreshing the registry. A conflicting or uncertain response requires a fresh registry read before another action.

The account-bound registry and lifecycle routes accept a query parameter `projectId` so a project ID can include a literal slash. `GET /api/canonical-tags/registry` reads the registry, and `GET /api/canonical-tags/lifecycle-preview` reads one active definition’s revision and binding count. `POST /api/canonical-tags/lifecycle` accepts the selected definition, change, expected revision and optional `expectedActiveBindings` from the preview. Pass `includeReceipt=true` to request a result with the audit ID, definition ID, name, status, and revision. The existing project-in-path lifecycle route also supports this opt-in and continues returning `204` by default.

### Memory revision reads

The Dashboard Memory detail API includes the newest 20 revision summaries and
`hasMoreRevisions`. The summary payload omits historical bodies. Use
`GET /api/memories/{memoryId}/revisions?projectId={projectId}&page=1&pageSize=20`
for stable, bounded summary pages. Summaries are ordered by version, creation
time, and revision ID, newest first. To read one body's source text and
metadata, use
`GET /api/memories/{memoryId}/revisions/{revisionId}?projectId={projectId}`.
Specify the current ProjectId on both routes. The current memory's access
rules continue to apply to the historical records, and inaccessible or
mismatched resources return 404. The general MCP tools `memory_revisions_list`
and `memory_revision_get` apply the same scope and ordering. Revision ID identifies a record even when
legacy data contains duplicate version numbers. Both reads use `Cache-Control:
no-store`.

`CurrentOnly` controls project scope. Freshness, authority, archive state,
and time validity are separate properties. A project Artifact preview links to
the same memory ID for full current text. Binary file references use the
managed file transfer contract.
