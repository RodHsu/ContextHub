# AGENTS.md

## 專案

- ContextHub ProjectId 為 `<PROJECT_ID>`。以 ContextHub 或 repo 已確認的正式 ID 為準。
- 專案用途與主要入口為 `<PROJECT_PURPOSE_AND_ENTRY_POINTS>`。
- 開發、測試與 Linter 指令為 `<PROJECT_COMMANDS>`。

## 取得工作脈絡

- 開始實質新任務、切換專案或恢復工作時，先以本專案的 `projectId`、本次目標及 `queryMode = CurrentOnly` 呼叫 `build_working_context`。同一任務可沿用仍有效的工作脈絡。
- 工具接受 `projectId` 時，明確傳入本專案 ID。工具僅接受資料 ID 時，先確認該資料屬於本專案。需要跨專案讀取時，使用目前的 `projectId`、明確的 `includedProjectIds` 與 `CurrentPlusReferencedProjects`。
- Working context 用於定位資料。依任務補讀直接相關的正式規格、Work Item 或決策，並從程式碼、部署或執行環境查證現況。
- 若專案身分不明、工具不可用或必要資料無法讀取，回報缺口並暫停依賴該資料的改動。可繼續獨立的唯讀確認。禁止回退到 `default` 或用其他入口繞過存取限制。

## 更新與收尾

- 有待辦、阻塞或後續驗證需追蹤時，優先沿用該專案既有的 `project_work_item_*`。實質跨專案協調使用 `discussion_thread_*`。
- 將已確認且可重用的事實、決策及正式資料索引記在權責專案。僅對多個專案長期有用且移除單一專案細節的資訊可存到 `shared`。
- 任務需要交接或日後恢復時，用 `conversation_ingest` 保存精簡 checkpoint，記錄成果、驗證、阻塞與現有追蹤 ID。
- 寫入前確認授權及工具 schema，寫入後讀回結果。需核准的操作保留提案狀態，正式資料經批准並讀回確認後才算生效。
- 禁止寫入密碼、權杖、私鑰、完整日誌或大型原始 diff。
