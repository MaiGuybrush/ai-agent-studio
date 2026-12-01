using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiAgentStudio.Api.Interviews;
using AiAgentStudio.Api.Studio;
using AiAgentStudio.Api.Tickets;
using AiAgentStudio.Api.Vocabulary;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AiAgentStudio.Api.Tests.VocabularyServiceTests;

namespace AiAgentStudio.Api.Tests;

/// <summary>#52：首次訪談中 Restart Interview 與歷史來源標示。</summary>
public class RestartInterviewTests : IDisposable
{
    readonly string path = Path.Combine(Path.GetTempPath(), $"studio-{Guid.NewGuid():N}.json");
    public void Dispose() { if (File.Exists(path)) File.Delete(path); }

    class FakeProposals : IVocabularyProposalClient
    {
        public Task<ProposalIssue> CreateAsync(VocabularyProposal p, CancellationToken ct) => Task.FromResult(new ProposalIssue(1, "https://gitea.test/issues/1"));
    }

    class Factory(string path) : InterviewFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            base.ConfigureWebHost(b);
            b.ConfigureServices(s =>
            {
                s.RemoveAll<StudioConfigProvider>(); s.AddSingleton(new StudioConfigProvider(path, _ => "k"));
                s.RemoveAll<IMcpTransportFactory>(); s.AddSingleton<IMcpTransportFactory>(McpToolCatalogTests.GwFactory());
                s.RemoveAll<IVocabularySource>(); s.AddSingleton<IVocabularySource>(new FakeSource { Sha = "sha1", Text = "class T { static object[] E = new[] { new GlossaryEntry(\"eqptId\", \"EqptId\", \"d\", new[] { \"a\" }), new GlossaryEntry(\"status\", \"Status\", \"d\", new[] { \"b\" }) }; }" });
                s.RemoveAll<IVocabularyAlert>(); s.AddSingleton<IVocabularyAlert>(new FakeAlert());
                s.RemoveAll<IVocabularyProposalClient>(); s.AddSingleton<IVocabularyProposalClient>(new FakeProposals());
            });
        }
    }

    async Task<Factory> Make()
    {
        File.WriteAllText(path, """{ "mcpServers": { "gw": { "type": "http", "url": "http://gw/mcp" } }, "systems": { "MES": "10000001" } }""");
        var f = new Factory(path);
        f.Names["10000001"] = "MES 負責人";
        await f.Seed();
        return f;
    }

    static HttpClient Agent(InterviewFactory f)
    {
        var c = f.CreateClient();
        c.DefaultRequestHeaders.Add("X-Run-Token", f.Services.GetRequiredService<RunTokenService>().Issue("T-1", "CIM1"));
        return c;
    }

    static object Spec(string purpose = "查工單", string kind = "New") => new Dictionary<string, object?>
    {
        ["kind"] = kind, ["purpose"] = purpose, ["system"] = "MES", ["side_effect"] = "read",
        ["system_owner"] = kind == "Reuse" ? null : "10000001",
        ["ref"] = kind is "Reuse" or "Extend" ? new { server = "gw", tool = "get_order" } : null,
        ["inputs"] = new { type = "object", properties = new { eqptId = new { type = "string" } } },
        ["outputs"] = new { type = "object", properties = new { status = new { type = "string" } } },
    };

    static Task<HttpResponseMessage> Restart(HttpClient c, string id = "T-1") => c.PostAsync($"/api/tickets/{id}/interview/restart", null);

    [Fact]
    public async Task CanRestartInterview_is_true_only_for_responsible_cim_engineer_while_interviewing()
    {
        using var f = await Make();

        var cim1 = (await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1"))).GetProperty("permissions");
        var cim2 = (await TicketFactory.Json(await f.As("CIM2").GetAsync("/api/tickets/T-1"))).GetProperty("permissions");
        var biz1 = (await TicketFactory.Json(await f.As("BIZ1").GetAsync("/api/tickets/T-1"))).GetProperty("permissions");
        Assert.True(cim1.GetProperty("canRestartInterview").GetBoolean());
        Assert.False(cim2.GetProperty("canRestartInterview").GetBoolean());
        Assert.False(biz1.GetProperty("canRestartInterview").GetBoolean());

        // 送出後為 false
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec());
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);
        var submitted = (await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1"))).GetProperty("permissions");
        Assert.False(submitted.GetProperty("canRestartInterview").GetBoolean());

        // 取消後為 false
        await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/cancel", new { reason = "x" });
        var cancelled = (await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1"))).GetProperty("permissions");
        Assert.False(cancelled.GetProperty("canRestartInterview").GetBoolean());
    }

    [Fact]
    public async Task Restart_requires_responsible_cim_engineer_existing_ticket_and_interviewing_status()
    {
        using var f = await Make();

        Assert.Equal(HttpStatusCode.Forbidden, (await Restart(f.As("CIM2"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Restart(f.As("BIZ1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Restart(f.As("SSO1"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Restart(f.As("CIM1"), "NO-SUCH")).StatusCode);

        // 已送出 → 409
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec());
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);

        // 已取消 → 409
        await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/cancel", new { reason = "x" });
        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);
    }

    [Fact]
    public async Task Restart_returns_409_while_an_agent_run_is_active()
    {
        using var f = await Make();
        f.Agent.Script = (_, a) => a.Blocked("a", "b");
        using var stream = await Sse.Open(await f.Send("CIM1", "進行中的問題"));
        await stream.Next(1);

        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);

        f.Agent.Gate.TrySetResult();
        await stream.Next();
    }

    [Fact]
    public async Task Initial_restart_archives_old_conversation_resets_drafts_and_logs_event_without_touching_runs_or_terms()
    {
        using var f = await Make();

        // 1. 進行一輪對話（建立 Initial interview 與 AgentRun）
        await Sse.Read(await f.Send("CIM1", "原本走偏的需求討論"));
        var beforeConv = await f.Conversation("CIM1");
        var oldInterviewId = beforeConv.GetProperty("interviewId").GetInt64();
        Assert.Equal("Initial", beforeConv.GetProperty("origin").GetString());
        Assert.Single(f.Runs());

        // 2. 建立 workflow 與 tool_specs 草稿並留下人工修改標記
        var wf0 = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/workflow-draft"));
        var wfSave = await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/workflow-draft", new
        {
            version = wf0.GetProperty("version").GetInt32(),
            steps = new[] { new { id = "s1", description = "手動編輯步驟" } },
        });
        Assert.Equal(HttpStatusCode.OK, wfSave.StatusCode);
        var wfBefore = await TicketFactory.Json(wfSave);
        var oldWfVersion = wfBefore.GetProperty("version").GetInt32();
        Assert.NotEmpty(wfBefore.GetProperty("humanEdits").EnumerateArray());

        var ts0 = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/tool-spec-draft"));
        var tsSave = await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/tool-spec-draft", new
        {
            version = ts0.GetProperty("version").GetInt32(),
            steps = new[] { new { id = "ts1", kind = "New", purpose = "手動草稿" } },
        });
        Assert.Equal(HttpStatusCode.OK, tsSave.StatusCode);
        var tsBefore = await TicketFactory.Json(tsSave);
        var oldTsVersion = tsBefore.GetProperty("version").GetInt32();
        Assert.NotEmpty(tsBefore.GetProperty("humanEdits").EnumerateArray());

        // 3. 建立一筆 PendingTerm
        var termRes = await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/pending-terms", new { term = "waferLot", explanation = "晶圓批次" });
        Assert.Equal(HttpStatusCode.Created, termRes.StatusCode);

        // 4. 執行 Restart Interview
        var res = await Restart(f.As("CIM1"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await TicketFactory.Json(res);
        var newInterviewId = body.GetProperty("interviewId").GetInt64();
        Assert.True(newInterviewId > oldInterviewId);
        Assert.Equal("訪談中", body.GetProperty("status").GetString());

        // 5. 驗證新對話空白、origin = Restart，舊對話移入 previous 且 origin = Initial
        var afterConv = await f.Conversation("CIM1");
        Assert.Equal(newInterviewId, afterConv.GetProperty("interviewId").GetInt64());
        Assert.Equal("Restart", afterConv.GetProperty("origin").GetString());
        Assert.Equal(JsonValueKind.Null, afterConv.GetProperty("reopenReason").ValueKind);
        Assert.Empty(afterConv.GetProperty("messages").EnumerateArray());

        var prev = Assert.Single(afterConv.GetProperty("previous").EnumerateArray());
        Assert.Equal(oldInterviewId, prev.GetProperty("id").GetInt64());
        Assert.Equal("Initial", prev.GetProperty("origin").GetString());

        // 任何 CIM Engineer 可唯讀檢視舊對話與來源
        var oldViewRes = await f.As("CIM2").GetAsync($"/api/tickets/T-1/interview/{oldInterviewId}");
        Assert.Equal(HttpStatusCode.OK, oldViewRes.StatusCode);
        var oldView = await TicketFactory.Json(oldViewRes);
        Assert.Equal("Initial", oldView.GetProperty("origin").GetString());
        Assert.Equal("原本走偏的需求討論", oldView.GetProperty("messages")[0].GetProperty("text").GetString());

        // 6. 驗證草稿已清空、humanEdits 已清除、版本號遞增（舊分頁存檔被 409 擋下）
        var wfAfter = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/workflow-draft"));
        Assert.Empty(wfAfter.GetProperty("steps").EnumerateArray());
        Assert.Empty(wfAfter.GetProperty("humanEdits").EnumerateArray());
        Assert.True(wfAfter.GetProperty("version").GetInt32() > oldWfVersion);
        Assert.Equal(HttpStatusCode.Conflict, (await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/workflow-draft", new { version = oldWfVersion, steps = Array.Empty<object>() })).StatusCode);

        var tsAfter = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/tool-spec-draft"));
        Assert.Empty(tsAfter.GetProperty("steps").EnumerateArray());
        Assert.Empty(tsAfter.GetProperty("humanEdits").EnumerateArray());
        Assert.True(tsAfter.GetProperty("version").GetInt32() > oldTsVersion);
        Assert.Equal(HttpStatusCode.Conflict, (await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/tool-spec-draft", new { version = oldTsVersion, steps = Array.Empty<object>() })).StatusCode);

        // 7. 驗證 RestartInterview 審計事件
        var ev = f.Events().Last();
        Assert.Equal(("RestartInterview", "CIM1", oldInterviewId.ToString(), newInterviewId.ToString(), (string?)null),
            (ev.Type, ev.ActorEmpNo, ev.FromValue, ev.ToValue, ev.Reason));

        // 8. 驗證既有 AgentRun 與 PendingTerm 皆保留不受影響
        Assert.Single(f.Runs());
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            Assert.Single(db.PendingTerms, x => x.Term == "waferLot");
        }

        // 9. 重啟後送出新訊息能正常開啟對話，且開場脈絡為需求單原始描述、不含舊對話
        await Sse.Read(await f.Send("CIM1", "重新開始的新問題"));
        var req = f.Agent.Requests[^1];
        Assert.Equal("貼上的需求描述", req.OpeningContext);
        var sentConv = await f.Conversation("CIM1");
        Assert.Equal(2, sentConv.GetProperty("messages").GetArrayLength());
        Assert.Equal("重新開始的新問題", sentConv.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Interview_origins_distinguish_initial_restart_and_reopen_in_current_and_previous()
    {
        using var f = await Make();

        // Initial
        await Sse.Read(await f.Send("CIM1", "第一輪"));
        Assert.Equal("Initial", (await f.Conversation("CIM1")).GetProperty("origin").GetString());

        // Restart
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);
        Assert.Equal("Restart", (await f.Conversation("CIM1")).GetProperty("origin").GetString());

        // Submit + Reopen
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec());
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/interview/reopen", new { reason = "補需求" })).StatusCode);

        var cur = await f.Conversation("CIM1");
        Assert.Equal("Reopen", cur.GetProperty("origin").GetString());
        var prev = cur.GetProperty("previous").EnumerateArray().ToList();
        Assert.Equal(2, prev.Count);
        Assert.Equal("Restart", prev[0].GetProperty("origin").GetString());
        Assert.Equal("Initial", prev[1].GetProperty("origin").GetString());
    }
}
