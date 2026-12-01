import httpx
import pytest

from app.tools import make_readonly_tools


async def _call_with_mock(tool_name: str, handler, **kwargs) -> dict:
    tools = {
        t.__name__: t
        for t in make_readonly_tools(
            base_url="http://127.0.0.1:5080",
            run_token="tok",
            transport=httpx.MockTransport(handler),
        )
    }
    result = await tools[tool_name](**kwargs)
    assert "error" in result
    assert "127.0.0.1:5080" not in result["error"]
    assert "http://" not in result["error"]
    return result


@pytest.mark.anyio
async def test_readonly_tool_http_error_returns_backend_message_without_internal_url():
    def handler(req: httpx.Request) -> httpx.Response:
        return httpx.Response(503, json={"message": "Naming Check 暫停"})

    result = await _call_with_mock("naming_check", handler, fields=["lotId"])

    assert "503" in result["error"]
    assert "Naming Check 暫停" in result["error"]


@pytest.mark.anyio
@pytest.mark.parametrize(
    ("status_code", "content", "expected_snippet"),
    [
        (401, b"", "401"),
        (502, b"Bad Gateway", "Bad Gateway"),
    ],
)
async def test_readonly_tool_http_error_handles_empty_and_non_json_bodies(status_code, content, expected_snippet):
    def handler(req: httpx.Request) -> httpx.Response:
        return httpx.Response(status_code, content=content)

    result = await _call_with_mock("list_systems", handler)

    assert str(status_code) in result["error"]
    assert expected_snippet in result["error"]


@pytest.mark.anyio
async def test_readonly_tool_invalid_json_on_200_returns_error_without_crashing():
    def handler(req: httpx.Request) -> httpx.Response:
        return httpx.Response(200, content=b"<html>not json</html>")

    await _call_with_mock("get_requirement_ticket", handler)


@pytest.mark.anyio
async def test_readonly_tool_network_error_hides_internal_url():
    def handler(req: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError(f"Connection refused for {req.url}", request=req)

    result = await _call_with_mock("list_mcp_tools", handler)

    assert "ConnectError" in result["error"]
