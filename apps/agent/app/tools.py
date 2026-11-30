"""agent 的唯讀工具（spec 8.3）：全是薄包裝，以 HTTP 轉給 C# 的內部 tool API，只帶 run token。

不做任何業務判斷；權限（只能看該 run 的那張單）由 C# 依 token 把關。
"""
from collections.abc import Callable

import httpx


def _extract_error_message(r: httpx.Response) -> str:
    try:
        data = r.json()
    except ValueError:
        return r.text.strip()
    if isinstance(data, dict):
        for key in ("message", "detail", "error"):
            val = data.get(key)
            if isinstance(val, str) and val.strip():
                return val.strip()
    return r.text.strip()


def make_readonly_tools(base_url: str, run_token: str, transport: httpx.AsyncBaseTransport | None = None) -> list[Callable]:
    async def call(path: str, **params):
        try:
            async with httpx.AsyncClient(base_url=base_url, transport=transport, timeout=30,
                                         headers={"X-Run-Token": run_token}) as c:
                r = await c.get(f"/internal/tools/{path}", params=params)
            if r.is_error:
                msg = _extract_error_message(r)
                return {"error": f"tool API 失敗（HTTP {r.status_code}）：{msg}" if msg else f"tool API 失敗（HTTP {r.status_code}）"}
            try:
                return r.json()
            except ValueError:
                return {"error": f"tool API 回傳無效的 JSON（HTTP {r.status_code}）"}
        except httpx.HTTPError as e:  # 讓模型看到失敗原因，而不是整個 run 當掉（不回傳含內部 URL 的例外字串）
            return {"error": f"tool API 連線失敗：{type(e).__name__}"}

    async def list_mcp_tools():
        """列出 MCP Server List 中各 server 現有的工具（名稱、說明、input/output schema）。用來判斷 Reuse／Extend／New。"""
        return await call("mcp-tools")

    async def list_systems():
        """列出系統對照表：系統名稱與其 System Owner 工號。"""
        return await call("systems")

    async def get_requirement_ticket():
        """取得這張需求單（描述、狀態、CIM Engineer、Business User）。"""
        return await call("requirement-ticket")

    async def search_tool_specs(keyword: str):
        """查別張需求單進行中的 Tool Spec（比對用途、預期工具名稱、系統）。有相似的就提醒 CIM Engineer，由他決定等待或另開 New。"""
        return await call("tool-specs", keyword=keyword)

    async def naming_check(fields: list[str]):
        """對欄位名稱做 Naming Check（對照 Tier1Vocabulary）。fields 要列出所有欄位名稱，巢狀的子欄位名稱也要列。每個名稱回傳 pass／rename（附標準名 suggestion）／new（新名詞，只能標記並建議說明，由 CIM Engineer 確認）。"""
        return await call("naming-check", fields=fields)

    return [list_mcp_tools, list_systems, get_requirement_ticket, search_tool_specs, naming_check]
