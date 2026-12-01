using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiAgentStudio.Api.Interviews;
using AiAgentStudio.Api.Studio;
using AiAgentStudio.Api.Tickets;
using AiAgentStudio.Api.Vocabulary;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    class ConcurrencyFaultInterceptor : SaveChangesInterceptor
    {
        public bool ThrowConcurrencyOnce { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (ThrowConcurrencyOnce)
            {
                ThrowConcurrencyOnce = false;
                throw new DbUpdateConcurrencyException("simulated concurrent draft update");
            }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    class Factory(string path) : InterviewFactory
    {
        public readonly ConcurrencyFaultInterceptor Fault = new();

        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            base.ConfigureWebHost(b);
            b.ConfigureServices(s =>
            {
                s.AddDbContext<StudioDb>(o => o.AddInterceptors(Fault));
                s.RemoveAll<StudioConfigProvider>(); s.AddSingleton(new StudioConfigProvider(path, _ => "k"));
                s.RemoveAll<IMcpTransportFactory>(); s.AddSingleton<IMcpTransportFactory>(new McpToolCatalogTests.FakeServers(new()
                {
                    ["gw"] = [new ModelContextProtocol.Protocol.Tool
                    {
                        Name = "get_order",
                        InputSchema = McpToolCatalogTests.Obj("""{"eqptId":{"type":"string"}}"""),
                        OutputSchema = McpToolCatalogTests.Obj("""{"status":{"type":"string"}}"""),
                    }],
                }));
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

    [Fact]
    public async Task Restart_after_reopen_restores_workflow_and_tool_spec_baselines_keeps_reopen_context_and_preserves_history()
    {
        using var f = await Make();

        // 1. 首次訪談：對話、建立 workflow steps 與兩份 tool specs、建立 PendingTerm，然後送出
        await Sse.Read(await f.Send("CIM1", "首次訪談訊息"));
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "步驟一：查工單", tool_spec = "ts1" });
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s2", new { description = "步驟二：查設備", tool_spec = "ts2" });
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec("查工單"));
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts2", Spec("查設備"));
        Assert.Equal(HttpStatusCode.Created, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/pending-terms", new { term = "waferLot", explanation = "晶圓批次" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);

        // 2. 產生 FeasibilityReview 與 InterfaceSnapshot（歷史成果）
        Assert.Equal(HttpStatusCode.OK, (await f.As("10000001").PutAsJsonAsync("/api/reviews/T-1/ts1", new { result = "Feasible", estimatedDays = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/specs/ts1/implementing", new { })).StatusCode);
        var implRes = await TicketFactory.Json(await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/specs/ts1/implemented", new { serverKey = "gw", toolName = "get_order" }));
        Assert.True(implRes.GetProperty("passed").GetBoolean());

        // 3. Reopen Interview
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/interview/reopen", new { reason = "補新流程需求" })).StatusCode);
        await Sse.Read(await f.Send("CIM1", "重開後走偏的討論"));
        var beforeConv = await f.Conversation("CIM1");
        var reopenInterviewId = beforeConv.GetProperty("interviewId").GetInt64();
        Assert.Equal("Reopen", beforeConv.GetProperty("origin").GetString());
        Assert.Equal(2, f.Runs().Count);

        // 4. 在 Reopen 後的訪談中弄亂 workflow steps 與 tool specs（修改既有項目、新增未送出項目、留下人工修改標記）
        var wf0 = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/workflow-draft"));
        var wfDirtyRes = await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/workflow-draft", new
        {
            version = wf0.GetProperty("version").GetInt32(),
            steps = new object[]
            {
                new { id = "s1", description = "被改壞的步驟一", tool_spec = "ts1" },
                new { id = "s3", description = "本次新增未送出步驟" },
            },
        });
        Assert.Equal(HttpStatusCode.OK, wfDirtyRes.StatusCode);
        var wfBefore = await TicketFactory.Json(wfDirtyRes);
        var oldWfVersion = wfBefore.GetProperty("version").GetInt32();
        Assert.NotEmpty(wfBefore.GetProperty("humanEdits").EnumerateArray());

        var ts0 = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/tool-spec-draft"));
        var tsDirtyRes = await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/tool-spec-draft", new
        {
            version = ts0.GetProperty("version").GetInt32(),
            steps = new object[]
            {
                new
                {
                    id = "ts1", kind = "New", purpose = "被改壞的查工單", system = "MES", side_effect = "read", system_owner = "10000001",
                    inputs = new { type = "object", properties = new { eqptId = new { type = "string" } } },
                    outputs = new { type = "object", properties = new { status = new { type = "string" } } },
                },
                new
                {
                    id = "ts3", kind = "New", purpose = "本次新增未送出規格", system = "MES", side_effect = "read", system_owner = "10000001",
                    inputs = new { type = "object", properties = new { eqptId = new { type = "string" } } },
                    outputs = new { type = "object", properties = new { status = new { type = "string" } } },
                },
            },
        });
        Assert.Equal(HttpStatusCode.OK, tsDirtyRes.StatusCode);
        var tsBefore = await TicketFactory.Json(tsDirtyRes);
        var oldTsVersion = tsBefore.GetProperty("version").GetInt32();
        Assert.NotEmpty(tsBefore.GetProperty("humanEdits").EnumerateArray());

        // 5. 執行 Restart Interview（免填原因）
        var res = await Restart(f.As("CIM1"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await TicketFactory.Json(res);
        var newInterviewId = body.GetProperty("interviewId").GetInt64();
        Assert.True(newInterviewId > reopenInterviewId);

        // 6. 驗證 Workflow Definition 草稿完全還原為最新 Submission 的 Workflow 快照，humanEdits 清除，version 遞增
        var wfAfter = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/workflow-draft"));
        var wfSteps = wfAfter.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(2, wfSteps.Count);
        Assert.Equal(("s1", "步驟一：查工單"), (wfSteps[0].GetProperty("id").GetString(), wfSteps[0].GetProperty("description").GetString()));
        Assert.Equal(("s2", "步驟二：查設備"), (wfSteps[1].GetProperty("id").GetString(), wfSteps[1].GetProperty("description").GetString()));
        Assert.Empty(wfAfter.GetProperty("humanEdits").EnumerateArray());
        Assert.True(wfAfter.GetProperty("version").GetInt32() > oldWfVersion);
        Assert.Equal(HttpStatusCode.Conflict, (await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/workflow-draft", new { version = oldWfVersion, steps = Array.Empty<object>() })).StatusCode);

        // 7. 驗證 Tool Spec 草稿完全還原為最新凍結 Revision（ts1 還原、ts2 還原、ts3 移除），humanEdits 清除，version 遞增
        var tsAfter = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/tool-spec-draft"));
        var tsItems = tsAfter.GetProperty("steps").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);
        Assert.Equal(2, tsItems.Count);
        Assert.Equal("查工單", tsItems["ts1"].GetProperty("purpose").GetString());
        Assert.Equal("查設備", tsItems["ts2"].GetProperty("purpose").GetString());
        Assert.False(tsItems.ContainsKey("ts3"));
        Assert.Empty(tsAfter.GetProperty("humanEdits").EnumerateArray());
        Assert.True(tsAfter.GetProperty("version").GetInt32() > oldTsVersion);
        Assert.Equal(HttpStatusCode.Conflict, (await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/tool-spec-draft", new { version = oldTsVersion, steps = Array.Empty<object>() })).StatusCode);

        // 8. 驗證新 Interview：origin = Restart，空白對話，延續原 ReopenReason 與最新送出快照作為 OpeningContext，舊對話移入 previous
        var afterConv = await f.Conversation("CIM1");
        Assert.Equal(newInterviewId, afterConv.GetProperty("interviewId").GetInt64());
        Assert.Equal("Restart", afterConv.GetProperty("origin").GetString());
        Assert.Equal("補新流程需求", afterConv.GetProperty("reopenReason").GetString());
        Assert.Empty(afterConv.GetProperty("messages").EnumerateArray());
        var ctx = afterConv.GetProperty("openingContext").GetString()!;
        Assert.Contains("補新流程需求", ctx);
        Assert.Contains("步驟一：查工單", ctx);
        Assert.Contains("查設備", ctx);
        Assert.DoesNotContain("本次新增未送出規格", ctx);

        var prev = afterConv.GetProperty("previous").EnumerateArray().ToList();
        Assert.Equal(2, prev.Count);
        Assert.Equal((reopenInterviewId, "Reopen", "補新流程需求"), (prev[0].GetProperty("id").GetInt64(), prev[0].GetProperty("origin").GetString(), prev[0].GetProperty("reopenReason").GetString()));
        Assert.Equal("Initial", prev[1].GetProperty("origin").GetString());

        // 9. 驗證所有歷史 Submission、ToolSpecRevision、FeasibilityReview、InterfaceSnapshot、AgentRun、PendingTerm 皆原封不動
        Assert.Equal(2, f.Runs().Count);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            Assert.Single(db.Submissions, x => x.TicketId == "T-1" && x.Number == 1);
            Assert.Equal(2, db.ToolSpecRevisions.Count(x => x.TicketId == "T-1"));
            Assert.Single(db.FeasibilityReviews, x => x.TicketId == "T-1" && x.SpecId == "ts1");
            Assert.Single(db.InterfaceSnapshots, x => x.TicketId == "T-1" && x.SpecId == "ts1");
            Assert.Single(db.PendingTerms, x => x.Term == "waferLot");
        }
    }

    [Fact]
    public async Task Resubmit_after_reopen_and_restart_creates_new_revision_only_for_subsequently_changed_specs()
    {
        using var f = await Make();

        // 1. 首次訪談並送出兩份 Tool Spec
        await Sse.Read(await f.Send("CIM1", "首次對話"));
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "原步驟", tool_spec = "ts1" });
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec("查工單"));
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts2", Spec("查設備"));
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);

        // 2. Reopen 後改壞 ts1、新增未送出的 ts3
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/interview/reopen", new { reason = "需求微調" })).StatusCode);
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", new { purpose = "重開後誤改" });
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts3", Spec("未送出新增"));

        // 3. 第一次 Restart：確認對話送出時 agent 收到的是 Reopen 基準 OpeningContext（不含 ts3）
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);
        await Sse.Read(await f.Send("CIM1", "重啟後第一輪"));
        var firstReq = f.Agent.Requests[^1];
        Assert.Contains("需求微調", firstReq.OpeningContext);
        Assert.Contains("查工單", firstReq.OpeningContext);
        Assert.DoesNotContain("未送出新增", firstReq.OpeningContext);

        // 4. 連續第二次 Restart：仍延續原 ReopenReason，且 previous 依序為 Restart、Reopen、Initial
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);
        var conv = await f.Conversation("CIM1");
        Assert.Equal("Restart", conv.GetProperty("origin").GetString());
        Assert.Equal("需求微調", conv.GetProperty("reopenReason").GetString());
        var prevOrigins = conv.GetProperty("previous").EnumerateArray().Select(x => x.GetProperty("origin").GetString()).ToList();
        Assert.Equal(["Restart", "Reopen", "Initial"], prevOrigins);

        // 5. 僅修改 ts2 後再次送出：ts1 維持 revision 1、ts2 進版至 revision 2、未送出的 ts3 不存在
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts2", new { purpose = "查設備 v2" });
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);

        var sub = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/submission"));
        Assert.Equal(2, sub.GetProperty("submissions").GetArrayLength());
        var specs = sub.GetProperty("toolSpecs").EnumerateArray().ToDictionary(x => x.GetProperty("specId").GetString()!);
        Assert.Equal(2, specs.Count);
        Assert.Equal(1, specs["ts1"].GetProperty("revision").GetInt32());
        Assert.Equal(2, specs["ts2"].GetProperty("revision").GetInt32());
        Assert.False(specs.ContainsKey("ts3"));
    }

    [Fact]
    public async Task Initial_blank_state_and_post_restart_blank_state_return_409_without_creating_records()
    {
        using var f = await Make();

        // 1. 剛建單（無 Interview、草稿皆空、無人工修改標記）→ hasRestartableChanges=false，呼叫 restart 回 409 並帶 error=nothing_to_restart
        var initialConv = await f.Conversation("CIM1");
        Assert.False(initialConv.GetProperty("hasRestartableChanges").GetBoolean());
        var blankRes = await Restart(f.As("CIM1"));
        Assert.Equal(HttpStatusCode.Conflict, blankRes.StatusCode);
        var blankBody = await TicketFactory.Json(blankRes);
        Assert.Equal("nothing_to_restart", blankBody.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(blankBody.GetProperty("detail").GetString()));

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            Assert.Empty(db.Interviews.Where(x => x.TicketId == "T-1"));
        }
        Assert.DoesNotContain(f.Events(), e => e.Type == "RestartInterview");

        // 2. 進行對話後執行第一次 Restart 成功
        await Sse.Read(await f.Send("CIM1", "先聊一下"));
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);

        int interviewsBefore;
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            interviewsBefore = db.Interviews.Count(x => x.TicketId == "T-1");
        }
        var restartEventsBefore = f.Events().Count(e => e.Type == "RestartInterview");

        // 3. 剛重啟完（無對話、草稿皆空、無人工修改標記）→ hasRestartableChanges=false，再次呼叫 restart 回 409 且不新增紀錄
        var afterRestartConv = await f.Conversation("CIM1");
        Assert.False(afterRestartConv.GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            Assert.Equal(interviewsBefore, db.Interviews.Count(x => x.TicketId == "T-1"));
        }
        Assert.Equal(restartEventsBefore, f.Events().Count(e => e.Type == "RestartInterview"));
    }

    [Fact]
    public async Task Reopen_blank_state_and_post_restart_reopen_blank_state_return_409_without_creating_records()
    {
        using var f = await Make();

        // 1. 首次訪談並送出
        await Sse.Read(await f.Send("CIM1", "首次對話"));
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "查工單步驟", tool_spec = "ts1" });
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec("查工單"));
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);

        // 2. Reopen 後讀取 tool-spec-draft（會寫入衍生欄位 naming_check），但未開始對話且未改動草稿
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/interview/reopen", new { reason = "補需求" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").GetAsync("/api/tickets/T-1/tool-spec-draft")).StatusCode);

        int interviewsBefore;
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            interviewsBefore = db.Interviews.Count(x => x.TicketId == "T-1");
        }
        var restartEventsBefore = f.Events().Count(e => e.Type == "RestartInterview");

        // 3. Reopen 空白初始狀態 → hasRestartableChanges=false，呼叫 restart 回 409 且不新增 Interview 或 TicketEvent
        var reopenConv = await f.Conversation("CIM1");
        Assert.False(reopenConv.GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            Assert.Equal(interviewsBefore, db.Interviews.Count(x => x.TicketId == "T-1"));
        }
        Assert.Equal(restartEventsBefore, f.Events().Count(e => e.Type == "RestartInterview"));

        // 4. 修改草稿後執行 Restart 成功，回到 Reopen 基準空白狀態；再次立即 Restart 應回 409 且不新增紀錄
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", new { purpose = "改過一次" });
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            interviewsBefore = db.Interviews.Count(x => x.TicketId == "T-1");
        }
        restartEventsBefore = f.Events().Count(e => e.Type == "RestartInterview");

        Assert.False((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StudioDb>();
            Assert.Equal(interviewsBefore, db.Interviews.Count(x => x.TicketId == "T-1"));
        }
        Assert.Equal(restartEventsBefore, f.Events().Count(e => e.Type == "RestartInterview"));
    }

    [Fact]
    public async Task Restart_succeeds_whenever_messages_or_either_draft_or_human_edits_deviate_from_baseline()
    {
        using var f = await Make();

        // A. 首次訪談：無對話，但修改 Workflow Definition 草稿 → 允許重啟
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "只有步驟" });
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);

        // B. 首次訪談：無對話，但修改 Tool Spec 草稿 → 允許重啟
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec("只有規格"));
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);

        // C. 首次訪談：人工新增再刪除步驟（內容回到空，但留下 humanEdits 標記）→ 允許重啟並清除標記
        var wf0 = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/workflow-draft"));
        var wf1 = await TicketFactory.Json(await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/workflow-draft", new
        {
            version = wf0.GetProperty("version").GetInt32(),
            steps = new[] { new { id = "s1", description = "暫時新增" } },
        }));
        var wf2 = await TicketFactory.Json(await f.As("CIM1").PutAsJsonAsync("/api/tickets/T-1/workflow-draft", new
        {
            version = wf1.GetProperty("version").GetInt32(),
            steps = Array.Empty<object>(),
        }));
        Assert.Empty(wf2.GetProperty("steps").EnumerateArray());
        Assert.NotEmpty(wf2.GetProperty("humanEdits").EnumerateArray());
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);
        var wfAfter = await TicketFactory.Json(await f.As("CIM1").GetAsync("/api/tickets/T-1/workflow-draft"));
        Assert.Empty(wfAfter.GetProperty("humanEdits").EnumerateArray());

        // 送出後 Reopen
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "原步驟", tool_spec = "ts1" });
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec("原規格"));
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/interview/reopen", new { reason = "補規格" })).StatusCode);

        // D. Reopen 後：無對話，僅修改 Workflow Definition → 允許重啟
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "改步驟" });
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);

        // E. Reopen 後：無對話，僅修改 Tool Spec → 允許重啟
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", new { purpose = "改規格" });
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);

        // F. Reopen 後：草稿未變，僅送出一則對話訊息 → 允許重啟
        await Sse.Read(await f.Send("CIM1", "只有對話沒有改草稿"));
        Assert.True((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);
    }

    [Fact]
    public async Task Reopen_with_non_alphabetical_tool_specs_still_treats_initial_state_as_blank()
    {
        using var f = await Make();

        // 1. 首次訪談以非字母序建立 tool_specs（ts_b 在 ts_a 之前）並送出
        await Sse.Read(await f.Send("CIM1", "首次對話"));
        await Agent(f).PutAsJsonAsync("/internal/tools/workflow-steps/s1", new { description = "步驟一", tool_spec = "ts_b" });
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts_b", Spec("規格 B"));
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts_a", Spec("規格 A"));
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);

        // 2. Reopen 後未做任何修改：即使草稿順序是 [ts_b, ts_a]，仍應判定為空白初始狀態
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/interview/reopen", new { reason = "補需求" })).StatusCode);
        Assert.False((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);
    }

    [Fact]
    public async Task Restart_returns_409_on_draft_concurrency_conflict_and_releases_exclusive_lock()
    {
        using var f = await Make();
        await Sse.Read(await f.Send("CIM1", "先聊一下"));

        f.Fault.ThrowConcurrencyOnce = true;
        var conflictRes = await Restart(f.As("CIM1"));
        Assert.Equal(HttpStatusCode.Conflict, conflictRes.StatusCode);

        // 衝突後獨占鎖必須已釋放，重試應成功
        var okRes = await Restart(f.As("CIM1"));
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
    }

    [Fact]
    public async Task Restart_exclusive_lock_blocks_concurrent_restart_and_send_with_409()
    {
        using var f = await Make();
        await Sse.Read(await f.Send("CIM1", "先聊一下"));

        var runner = f.Services.GetRequiredService<InterviewRunner>();
        Assert.True(runner.TryReserveExclusive("T-1"));
        try
        {
            Assert.False(runner.TryReserveExclusive("T-1"));
            Assert.Null(runner.Find("T-1"));
            Assert.False((await f.Conversation("CIM1")).GetProperty("running").GetBoolean());
            Assert.Equal(HttpStatusCode.Conflict, (await Restart(f.As("CIM1"))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await f.Send("CIM1", "併發送出")).StatusCode);
        }
        finally
        {
            runner.ReleaseExclusive("T-1");
        }

        Assert.Equal(HttpStatusCode.OK, (await Restart(f.As("CIM1"))).StatusCode);
    }

    [Fact]
    public async Task Get_interview_returns_hasRestartableChanges_false_when_ticket_is_not_interviewing()
    {
        using var f = await Make();
        await Sse.Read(await f.Send("CIM1", "首次對話"));
        await Agent(f).PutAsJsonAsync("/internal/tools/tool-specs/ts1", Spec());
        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsync("/api/tickets/T-1/submit", null)).StatusCode);

        Assert.False((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await f.As("CIM1").PostAsJsonAsync("/api/tickets/T-1/cancel", new { reason = "不需要了" })).StatusCode);
        Assert.False((await f.Conversation("CIM1")).GetProperty("hasRestartableChanges").GetBoolean());
    }
}
