import asyncio
import json
import logging
import threading
import time

from fastapi.testclient import TestClient
from pydantic_ai.messages import ModelMessagesTypeAdapter, ModelRequest, UserPromptPart
from pydantic_ai.models.function import AgentInfo, FunctionModel
from pydantic_ai.models.test import TestModel

from app.main import create_app

KEY = {"X-Agent-Key": "k"}


def body(run_id="r1", text="你好"):
    msg = ModelRequest(parts=[UserPromptPart(content=text)])
    return {
        "run_id": run_id,
        "messages": ModelMessagesTypeAdapter.dump_python([msg], mode="json"),
        "opening_context": "需求描述 X",
        "run_token": "tok",
        "tool_api_base_url": "http://127.0.0.1:5080",
    }


def events(resp):
    out, ev = [], None
    for line in resp.iter_lines():
        if line.startswith("event:"):
            ev = line[6:].strip()
        elif line.startswith("data:"):
            out.append((ev, json.loads(line[5:])))
    return out


def client(model=None):
    return TestClient(create_app(model=model or TestModel(custom_output_text="哈囉", call_tools=[]), api_key="k"))


def test_runs_requires_api_key():
    r = client().post("/runs", json=body())
    assert r.status_code == 401


def test_run_streams_text_then_done_with_new_messages_and_usage():
    with client().stream("POST", "/runs", json=body(), headers=KEY) as r:
        assert r.status_code == 200
        evs = events(r)
    assert "".join(d["text"] for e, d in evs if e == "text") == "哈囉"
    last_ev, last = evs[-1]
    assert last_ev == "done"
    # 只回本次新增的 messages：agent 的回覆（user 訊息 C# 已經存了）
    assert [m["kind"] for m in last["messages"]] == ["response"]
    assert last["model"] == "test"
    assert last["usage"]["requests"] == 1
    assert last["usage"]["input_tokens"] > 0


def test_model_failure_becomes_error_event():
    async def boom(messages, info: AgentInfo):
        yield "x"
        raise RuntimeError("quota exceeded 429")

    with client(FunctionModel(stream_function=boom)).stream("POST", "/runs", json=body(), headers=KEY) as r:
        evs = events(r)
    assert evs[-1][0] == "error"
    assert "429" in evs[-1][1]["message"]


def test_cancel_unknown_run_is_404():
    assert client().post("/runs/nope/cancel", headers=KEY).status_code == 404


def test_cancel_running_run_ends_with_cancelled_error_event():
    async def slow(messages, info: AgentInfo):
        yield "開始"
        await asyncio.sleep(10)
        yield "不會到"

    c = client(FunctionModel(stream_function=slow))
    got = []

    def consume():
        with c.stream("POST", "/runs", json=body("r9"), headers=KEY) as r:
            got.extend(events(r))

    t = threading.Thread(target=consume)
    t.start()
    for _ in range(50):
        if c.post("/runs/r9/cancel", headers=KEY).status_code == 200:
            break
        time.sleep(0.1)
    t.join(5)
    assert not t.is_alive()
    assert got[-1][0] == "error" and got[-1][1]["code"] == "cancelled"


def test_agent_gets_three_readonly_tools_that_forward_to_csharp_with_run_token():
    import httpx

    seen = []

    def handler(req: httpx.Request) -> httpx.Response:
        seen.append((str(req.url), req.headers.get("x-run-token")))
        return httpx.Response(200, json={"path": req.url.path})

    c = TestClient(create_app(model=TestModel(custom_output_text="好", call_tools=["list_mcp_tools", "list_systems", "get_requirement_ticket"]), api_key="k", tool_transport=httpx.MockTransport(handler)))  # #20 起還有草稿工具，這裡只驗唯讀三個
    with c.stream("POST", "/runs", json=body(), headers=KEY) as r:
        evs = events(r)
    assert evs[-1][0] == "done", evs[-1]
    # TestModel 會呼叫所有已註冊的工具；只有這三個，全部帶 run token 打到 C# 的 tool API
    assert sorted(u for u, _ in seen) == [
        "http://127.0.0.1:5080/internal/tools/mcp-tools",
        "http://127.0.0.1:5080/internal/tools/requirement-ticket",
        "http://127.0.0.1:5080/internal/tools/systems",
    ]
    assert {t for _, t in seen} == {"tok"}
    tool_names = {p["tool_name"] for m in evs[-1][1]["messages"] for p in m["parts"] if p["part_kind"] == "tool-call"}
    assert tool_names == {"list_mcp_tools", "list_systems", "get_requirement_ticket"}


def test_tool_http_error_does_not_crash_the_run():
    import httpx

    c = TestClient(create_app(model=TestModel(custom_output_text="好"), api_key="k",
                              tool_transport=httpx.MockTransport(lambda req: httpx.Response(401))))
    with c.stream("POST", "/runs", json=body(), headers=KEY) as r:
        evs = events(r)
    assert evs[-1][0] == "done", evs[-1]


def test_model_429_becomes_model_busy_error_event():
    from pydantic_ai.exceptions import ModelHTTPError

    async def limited(messages, info: AgentInfo):
        raise ModelHTTPError(429, "test", {"error": "rate limit"})
        yield "x"

    with client(FunctionModel(stream_function=limited)).stream("POST", "/runs", json=body(), headers=KEY) as r:
        evs = events(r)
    assert evs[-1][0] == "error" and evs[-1][1]["code"] == "model_busy"


def test_client_disconnect_aborts_the_run():
    stopped = threading.Event()

    async def slow(messages, info: AgentInfo):
        yield "開始"
        try:
            await asyncio.sleep(10)
        except asyncio.CancelledError:
            stopped.set()
            raise
        yield "不會到"

    c = client(FunctionModel(stream_function=slow))
    with c.stream("POST", "/runs", json=body("r10"), headers=KEY) as r:
        next(r.iter_lines())  # 收到第一行後直接斷線
    assert stopped.wait(5)


def test_tool_validation_retries_allow_up_to_three_retries():
    import httpx
    from pydantic_ai.messages import ToolReturnPart
    from pydantic_ai.models.function import DeltaToolCall

    calls = []

    def handler(req: httpx.Request) -> httpx.Response:
        calls.append((req.method, req.url.path, json.loads(req.content)))
        return httpx.Response(200, json={"version": 2, "missing": []})

    attempt = 0

    async def script(messages, info: AgentInfo):
        nonlocal attempt
        ok_returns = [
            p for m in messages for p in getattr(m, "parts", [])
            if isinstance(p, ToolReturnPart) and "HTTP 200" in str(p.content)
        ]
        if ok_returns:
            yield "完成"
            return
        attempt += 1
        if attempt <= 3:
            # 連續三次傳入格式錯誤的 inputs，驗證 retries=3 允許重試三次
            yield {0: DeltaToolCall(name="upsert_tool_spec", json_args=json.dumps({"spec_id": "ts1", "inputs": "bad"}))}
            return
        # 第 4 次嘗試（第 3 次 retry）修正為正確格式
        yield {0: DeltaToolCall(name="upsert_tool_spec", json_args=json.dumps({"spec_id": "ts1", "purpose": "查工單"}))}

    c = TestClient(create_app(model=FunctionModel(stream_function=script), api_key="k",
                              tool_transport=httpx.MockTransport(handler)))
    with c.stream("POST", "/runs", json=body(), headers=KEY) as r:
        evs = events(r)
    assert evs[-1][0] == "done", evs[-1]
    assert attempt == 4
    assert len(calls) == 1 and calls[0][1] == "/internal/tools/tool-specs/ts1"


def test_tool_validation_exhausted_logs_cause_and_traceback(caplog):
    from pydantic_ai.models.function import DeltaToolCall

    async def always_invalid(messages, info: AgentInfo):
        yield {0: DeltaToolCall(name="upsert_tool_spec", json_args=json.dumps({"spec_id": "ts1", "inputs": "bad"}))}

    with caplog.at_level(logging.ERROR, logger="app.main"):
        with client(FunctionModel(stream_function=always_invalid)).stream("POST", "/runs", json=body("r-val-fail"), headers=KEY) as r:
            evs = events(r)

    assert evs[-1][0] == "error"
    assert evs[-1][1]["code"] == "error"
    assert set(evs[-1][1].keys()) == {"code", "message"}
    assert "bad" not in evs[-1][1]["message"]

    error_records = [rec for rec in caplog.records if rec.name == "app.main" and rec.levelno >= logging.ERROR]
    assert len(error_records) == 1
    assert "r-val-fail" in caplog.text
    assert "UnexpectedModelBehavior" in caplog.text
    assert "ValidationError" in caplog.text
    assert "inputs" in caplog.text
    assert "bad" in caplog.text


def test_cancel_does_not_log_error(caplog):
    async def slow(messages, info: AgentInfo):
        yield "開始"
        await asyncio.sleep(10)

    c = client(FunctionModel(stream_function=slow))
    got = []

    def consume():
        with c.stream("POST", "/runs", json=body("r-cancel-log"), headers=KEY) as r:
            got.extend(events(r))

    with caplog.at_level(logging.ERROR, logger="app.main"):
        t = threading.Thread(target=consume)
        t.start()
        for _ in range(50):
            if c.post("/runs/r-cancel-log/cancel", headers=KEY).status_code == 200:
                break
            time.sleep(0.1)
        t.join(5)

    assert not t.is_alive()
    assert got[-1] == ("error", {"code": "cancelled", "message": "已中止"})
    assert [rec for rec in caplog.records if rec.name == "app.main" and rec.levelno >= logging.ERROR] == []



