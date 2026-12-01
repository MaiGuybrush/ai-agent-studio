# AI Agent Studio

工廠 CIM 部門的內部網站：CIM 工程師與 agent 協作訪談使用者，把日常工作流程轉成「MCP 工具規格」並追蹤評估與實作；skills 由使用者在公司雲端 agent 平台上撰寫。

## Language

**Requirement Ticket**:
使用者在 eCIM 系統提出的 AI agent 需求單，以需求單號識別；Studio 內以該單號串起後續所有成品。由一位 CIM Engineer 建單並負責（可改派），綁定一位 Business User；建單時貼上需求描述。
_Avoid_: 工單、case

**CIM Engineer**:
被指派訪談使用者、開發 MCP 工具的 CIM 工程師，以所屬部門是否為 CIM 部門認定；在 Studio 中主導 Interview。
_Avoid_: 開發者、IT

**Business User**:
了解系統功能、提出需求並撰寫 skills 的使用者；不負責串接系統資料。在 Studio 中只能檢視，意見由 CIM Engineer 轉述。
_Avoid_: 客戶、end user

**System Owner**:
某個系統的負責人，由 Studio 系統設定的系統對照表指定；對該系統的 Tool Spec 做 Feasibility Review，可轉派給他人，但不能修改 Tool Spec。
_Avoid_: 管理員、維運

**Interview**:
CIM Engineer 與 agent 以 grill 方式逐題追問（Business User 不直接與 agent 對話，由 CIM Engineer 轉述），釐清一張 Requirement Ticket 的需求，直到產出 Workflow Definition 與 Tool Spec 的一次協作。
_Avoid_: 問卷、chat

**Reopen Interview**:
在 Requirement Ticket 已送出後，因需求變更由負責的 CIM Engineer 附原因開啟的新一次 Interview；以最新送出快照與重開原因作為開場脈絡，並保留先前對話紀錄。
_Avoid_: 重啟訪談、退回訪談

**Restart Interview**:
在 Requirement Ticket 處於訪談中（尚未送出本次成果）時，由負責的 CIM Engineer 放棄目前進行中的對話與草稿，回到本次訪談起點（首次訪談為建單初始狀態；Reopen 後為該次重開基準快照）重新開始的新一次 Interview，舊對話保留供查閱。
_Avoid_: 重開訪談、清空對話、刪除訪談

**Workflow Definition**:
Business User 日常任務的步驟序列，含各步使用的工具、輸入輸出與需人工核准之處。
_Avoid_: 流程圖、pipeline

**Tool Spec**:
一個 MCP 工具的規格：用途、input/output 欄位、對應系統與 System Owner、是否有副作用；欄位名稱須通過 Naming Check。只屬於一張 Requirement Ticket。
_Avoid_: 規格書、API 文件

**Tool Spec Revision**:
送出 Interview 時凍結的一份 Tool Spec 內容，不可變；Feasibility Review 針對特定 revision。內容有任何改動（含說明文字）才產生新 revision。
_Avoid_: 版本、草稿

**Tool Spec Kind**:
Tool Spec 對照 MCP Server List 的分類：直接套用（Reuse）、擴增（Extend）或新增（New）。Reuse 不需 Feasibility Review 與實作。
_Avoid_: 工具類型

**MCP Server List**:
Studio 後端設定的 MCP server 清單；agent 由此列舉現有工具，判斷可直接套用、需擴增或需新增。
_Avoid_: 工具清單、Registry

**MCP Tool Catalog**:
由 MCP Server List 列舉出的各 server 工具及其介面（說明、輸入輸出欄位、提示），在 Studio 內唯讀瀏覽與搜尋；不呼叫任何工具。
_Avoid_: 工具清單、Registry

**Naming Check**:
以 `Tier1Vocabulary` 檢查 Tool Spec 欄位名稱：與標準名稱完全一致才通過；僅大小寫不同或命中別名則提醒改為標準名稱；查無則視為新名詞交由使用者確認。
_Avoid_: lint、驗證

**Pending Term**:
經 CIM Engineer 確認、已提案但尚未收錄進 `Tier1Vocabulary` 的新名詞；Naming Check 視為已知，收錄後即移除。
_Avoid_: 自訂詞彙、Tier 2

**Feasibility Review**:
System Owner 對單一 Tool Spec Revision 回覆的評估，結果為可行、不可行或附條件，並記錄原因、條件與預估工時（人日）；CIM Engineer 處理前可修改。
_Avoid_: 審核、簽核

**Skill**:
Business User 撰寫的任務說明，指示雲端 agent 如何使用 MCP 工具完成 Workflow Definition；在 Cloud Agent Platform 上撰寫與註冊，不在 Studio 內產出。
_Avoid_: prompt、腳本

**Cloud Agent Platform**:
公司的雲端 agent 平台；Skill 在此撰寫，Skill 與 MCP 工具在此手動註冊才能使用，不在 Studio 範圍內。
_Avoid_: 正式環境

**Personal API Key**:
UAC 發給使用者本人、用來呼叫特定系統 MCP 工具的金鑰，以 scope 限定可用系統（`*` 表示全部系統）；使用者在 Studio 自行建立與撤銷，完整金鑰只在建立當下顯示一次。
_Avoid_: 單獨使用「API key」（易與 C# 到 Python 的服務金鑰、MCP Server List 的 `X-Api-Key` 混淆）、token

**Requirement Ticket Status**:
Requirement Ticket 的進度；除「訪談中」「已取消」由人觸發外，其餘由所屬 Tool Spec 的狀態推導——全部 Tool Spec 已實作即為「已完成」。
_Avoid_: 工單狀態

**Cancellation**:
CIM Engineer 附原因終止一張 Requirement Ticket；可重開，重開後回到取消前狀態。
_Avoid_: 刪除、結案

**Interface Compliance Check**:
Tool Spec 標為已實作前的檢查：以 CIM Engineer 提供的 MCP server 與工具名稱取得已發佈工具介面，確認工具存在且 Tool Spec 欄位名稱與型別相符；通過時保存介面快照。
_Avoid_: 驗收、上線檢查
