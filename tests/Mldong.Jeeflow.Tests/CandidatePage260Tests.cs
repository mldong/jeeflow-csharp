using Mldong.Jeeflow.Core;
using Mldong.Jeeflow.Facade;
using Xunit;

namespace Mldong.Jeeflow.Tests;

/// <summary>issues/260：candidatePage 的候选并集、失败隔离与“配置后为空不回退全量用户”。</summary>
public class CandidatePage260Tests
{
    private const string FqPost = BuiltinCandidateHandlers.PostName;
    private const string FqDeptLeader = BuiltinCandidateHandlers.DeptLeaderName;
    private const string FqSame = BuiltinCandidateHandlers.SameAsAssigneeName;
    private const string FqForm = BuiltinCandidateHandlers.FormFieldName;

    private sealed class OrgProv : IOrgUserProvider
    {
        public List<string> RoleCalls { get; } = new();
        public HashSet<string> RoleFailures { get; } = new();

        public Task<List<string>> FindDeptLeadersAsync(string deptId) =>
            Task.FromResult(deptId switch
            {
                "D1" => new List<string> { "leader1", "leader2" },
                "D2" => new List<string> { "leader2", "leader3" },
                _ => new List<string>(),
            });

        public Task<List<string>> FindDeptMainLeadersAsync(string deptId) =>
            Task.FromResult(new List<string> { "main" + deptId });

        public Task<List<string>> FindByRoleAsync(string roleCode)
        {
            RoleCalls.Add(roleCode);
            if (RoleFailures.Contains(roleCode)) throw new InvalidOperationException("role lookup failed");
            return Task.FromResult(roleCode switch
            {
                "R1" => new List<string> { "role1", "role2" },
                _ => new List<string>(),
            });
        }
    }

    private sealed class PostProv : IPostUserProvider
    {
        public List<string> Calls { get; } = new();
        public HashSet<string> Failures { get; } = new();

        public Task<List<string>> FindByPostAsync(string postCode)
        {
            Calls.Add(postCode);
            if (Failures.Contains(postCode)) throw new InvalidOperationException("post lookup failed");
            return Task.FromResult(postCode switch
            {
                "P1" => new List<string> { "post1", "post2" },
                "P2" => new List<string> { "post2", "post3" },
                _ => new List<string>(),
            });
        }
    }

    private sealed class SearchProv : IUserSearchProvider
    {
        public int PageCalls { get; private set; }
        public string? LastKeywords { get; private set; }

        public Task<PageResult<Dictionary<string, object?>>> PageAsync(PageQuery query)
        {
            PageCalls++;
            LastKeywords = query.Keywords;
            var rows = new List<Dictionary<string, object?>>
            {
                new() { ["id"] = "all-user", ["realName"] = "All User" },
            };
            return Task.FromResult(PageResult<Dictionary<string, object?>>.Of(1, 10, 1, rows));
        }

        public Task<Dictionary<string, object?>?> FindByIdAsync(string userId) =>
            Task.FromResult<Dictionary<string, object?>?>(null);
    }

    private sealed record Stack(
        JeeflowFacade Facade, MemoryRepository Repo, ServiceContext Context, long ApplyTaskId, SearchProv Search);

    [Fact]
    public async Task UnconfiguredStillFallsBackToUserSearchEvenWhenTargetHasAssignee()
    {
        var stack = await StartAsync(new Dictionary<string, object?>());
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Equal(1, stack.Search.PageCalls);
        Assert.Equal(1, Convert.ToInt32(data["recordCount"]));
        Assert.Equal("all-user", RowIds(data)[0]);
    }

    [Fact]
    public async Task ConfiguredButEmptyDoesNotFallbackToAllUsers()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "",
            ["candidateGroups"] = "missing",
        });
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Equal(0, Convert.ToInt32(data["recordCount"]));
        Assert.Empty(RowIds(data));
        Assert.Equal(0, stack.Search.PageCalls);
    }

    [Fact]
    public async Task ConfiguredButEmptySucceedsWithoutUserSearchProvider()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "",
            ["candidateGroups"] = "missing",
        });
        stack.Context.UserSearchProvider = null;
        var response = await CandidatePageAsync(stack);
        Assert.Equal(0, Convert.ToInt32(response["code"]));
        var data = (Dictionary<string, object?>)response["data"]!;
        Assert.Equal(0, Convert.ToInt32(data["recordCount"]));
        Assert.Empty(RowIds(data));
    }

    [Fact]
    public async Task MultipleSourcesUnionAndDedupeWithStableRowShape()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "user1,post2",
            ["candidateGroups"] = "R1",
            ["candidatePosts"] = new object?[] { "P1", "P2", "P1" },
            ["candidateDeptIds"] = new object?[] { "D1", "D2", "D1" },
            ["candidateHandler"] = FqDeptLeader,
        });
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Equal(new[]
        {
            "post1", "post2", "post3", "leader1", "leader2", "leader3", "user1", "role1", "role2",
        }, RowIds(data));
        Assert.Equal(9, Convert.ToInt32(data["recordCount"]));
        Assert.Equal(0, stack.Search.PageCalls);

        var rows = (List<object?>)data["rows"]!;
        foreach (var row in rows.Cast<Dictionary<string, object?>>())
        {
            Assert.True(row.ContainsKey("id"));
            Assert.True(row.ContainsKey("realName"));
            Assert.False(string.IsNullOrEmpty(row["id"]?.ToString()));
            Assert.False(string.IsNullOrEmpty(row["realName"]?.ToString()));
        }
    }

    [Fact]
    public async Task PartialSourceFailuresDoNotEraseSuccessfulSources()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "user1",
            ["candidateGroups"] = "R1,BAD",
            ["candidatePosts"] = new object?[] { "P1", "BAD" },
        });
        var org = (OrgProv)stack.Context.OrgUserProvider!;
        var post = (PostProv)stack.Context.PostUserProvider!;
        org.RoleFailures.Add("BAD");
        post.Failures.Add("BAD");

        var data = PageData(await CandidatePageAsync(stack));
        Assert.Equal(new[] { "post1", "post2", "user1", "role1", "role2" }, RowIds(data));
        Assert.Equal(new[] { "P1", "BAD" }, post.Calls);
        Assert.Equal(new[] { "R1", "BAD" }, org.RoleCalls);
        Assert.Equal(0, stack.Search.PageCalls);
    }

    [Fact]
    public async Task AllSourcesFailReturnsEmptyPageWithoutThrowingOrFallingBack()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "",
            ["candidateGroups"] = "BAD",
            ["candidatePosts"] = new object?[] { "BAD" },
            ["candidateHandler"] = FqPost,
        });
        ((OrgProv)stack.Context.OrgUserProvider!).RoleFailures.Add("BAD");
        ((PostProv)stack.Context.PostUserProvider!).Failures.Add("BAD");
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Empty(RowIds(data));
        Assert.Equal(0, Convert.ToInt32(data["recordCount"]));
        Assert.Equal(0, stack.Search.PageCalls);
    }

    [Fact]
    public async Task SameAsAssigneeIgnoresRequestNextNodeOperator()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["assignee"] = "applicant,leader",
            ["candidateHandler"] = FqSame,
        });
        var data = PageData(await CandidatePageAsync(stack, new FlowData
        {
            [FlowConst.NextNodeOperator] = "wrong1,wrong2",
        }));
        Assert.Equal(new[] { "applicant", "leader" }, RowIds(data));
        Assert.Equal(0, stack.Search.PageCalls);
    }

    [Fact]
    public async Task SameAsAssigneeWithoutDefaultActorsReturnsEmptyPage()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["assignee"] = "",
            ["candidateHandler"] = FqSame,
        });
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Empty(RowIds(data));
        Assert.Equal(0, stack.Search.PageCalls);
    }

    [Fact]
    public async Task FormFieldUsesMergedInstanceAndRequestVariables()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateHandler"] = FqForm,
        }, new FlowData
        {
            ["f_review_01"] = "instanceWrong",
            ["review"] = "instanceAlsoWrong",
        });
        var data = PageData(await CandidatePageAsync(stack, new FlowData
        {
            ["f_review_01"] = "request1,request2",
            ["f_review"] = "requestWrong",
        }));
        Assert.Equal(new[] { "request1", "request2" }, RowIds(data));
    }

    [Fact]
    public async Task CandidateLookupStillPenetratesForkAndJoin()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "userA,userB",
        }, throughForkJoin: true);
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Equal(new[] { "userA", "userB" }, RowIds(data));
        Assert.Equal(0, stack.Search.PageCalls);
    }

    [Fact]
    public async Task FailingCustomSourceDoesNotEraseDefaultCandidateUsers()
    {
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "user1",
        });
        stack.Context.RegisterCandidateHandler("broken.CandidateHandler", new FailingCandidateHandler());
        var data = PageData(await CandidatePageAsync(stack));
        Assert.Equal(new[] { "user1" }, RowIds(data));
    }

    [Fact]
    public async Task CandidateBranchRepaginatesAndFiltersKeywords()
    {
        var users = string.Join(",", Enumerable.Range(1, 13).Select(i => $"u{i}"));
        var stack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = users,
            ["candidateGroups"] = "missing",
        });
        var data = PageData(await CandidatePageAsync(stack, new FlowData
        {
            ["pageNum"] = 2,
            ["pageSize"] = 5,
        }));
        Assert.Equal(2, Convert.ToInt32(data["pageNum"]));
        Assert.Equal(5, Convert.ToInt32(data["pageSize"]));
        Assert.Equal(13, Convert.ToInt32(data["recordCount"]));
        Assert.Equal(3, Convert.ToInt32(data["totalPage"]));
        Assert.Equal(new[] { "u6", "u7", "u8", "u9", "u10" }, RowIds(data));

        var filtered = PageData(await CandidatePageAsync(stack, new FlowData
        {
            ["keywords"] = "U1",
            ["pageNum"] = 2,
            ["pageSize"] = 2,
        }));
        Assert.Equal(5, Convert.ToInt32(filtered["recordCount"]));
        Assert.Equal(3, Convert.ToInt32(filtered["totalPage"]));
        Assert.Equal(new[] { "u11", "u12" }, RowIds(filtered));

        var legacy = PageData(await CandidatePageAsync(stack, new FlowData
        {
            ["m_LIKE_realName"] = "u1",
        }));
        Assert.Equal(13, Convert.ToInt32(legacy["recordCount"]));

        var emptyStack = await StartAsync(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "",
            ["candidateGroups"] = "missing",
        });
        var empty = PageData(await CandidatePageAsync(emptyStack, new FlowData
        {
            ["pageNum"] = 2,
            ["pageSize"] = 5,
        }));
        Assert.Equal(2, Convert.ToInt32(empty["pageNum"]));
        Assert.Equal(5, Convert.ToInt32(empty["pageSize"]));
        Assert.Equal(0, Convert.ToInt32(empty["recordCount"]));
        Assert.Empty(RowIds(empty));
    }

    [Fact]
    public async Task SearchLegPassesKeywordsToProvider()
    {
        var stack = await StartAsync(new Dictionary<string, object?>());
        var response = await CandidatePageAsync(stack, new FlowData
        {
            ["keywords"] = " 张三 ",
        });
        Assert.Equal(0, Convert.ToInt32(response["code"]));
        Assert.Equal("张三", stack.Search.LastKeywords);
    }

    private static async Task<Dictionary<string, object?>> CandidatePageAsync(Stack stack, FlowData? extra = null)
    {
        var args = new FlowData
        {
            [FlowConst.ProcessTaskIdKey] = stack.ApplyTaskId,
            ["operator"] = "applicant",
            ["pageNum"] = 1,
            ["pageSize"] = 10,
        };
        if (extra != null)
            foreach (var kv in extra) args[kv.Key] = kv.Value;
        return await stack.Facade.FlowAsync("processTask/candidatePage", args);
    }

    private static Dictionary<string, object?> PageData(Dictionary<string, object?> response)
    {
        Assert.Equal(0, Convert.ToInt32(response["code"]));
        return (Dictionary<string, object?>)response["data"]!;
    }

    private static List<string> RowIds(Dictionary<string, object?> data) =>
        ((List<object?>)data["rows"]!).Cast<Dictionary<string, object?>>()
            .Select(row => row["id"]!.ToString()!).ToList();

    private static async Task<Stack> StartAsync(
        Dictionary<string, object?> candidateProperties, FlowData? variables = null, bool throughForkJoin = false)
    {
        var (engine, repo, ctx) = TestInfra.NewEngineWithCtx();
        var org = new OrgProv();
        var post = new PostProv();
        var search = new SearchProv();
        ctx.OrgUserProvider = org;
        ctx.PostUserProvider = post;
        ctx.UserSearchProvider = search;

        var reviewProperties = new Dictionary<string, object?> { ["assignee"] = "reviewer" };
        foreach (var kv in candidateProperties) reviewProperties[kv.Key] = kv.Value;
        var json = FlowJson(reviewProperties, throughForkJoin);
        var defineId = await TestInfra.SaveFlowDefineAsync(repo, "candidate-page-260", json);
        var instance = await engine.StartProcessInstanceByIdAsync(defineId, "applicant", variables ?? new FlowData());
        var apply = Assert.Single(await repo.FindDoingTasksAsync(instance.InstanceId!.Value, null));
        var parsed = ModelParser.Parse(System.Text.Encoding.UTF8.GetBytes(json), ctx);
        Assert.Equal("apply", apply.TaskName);
        Assert.Single(parsed.GetNextTaskModels(apply.TaskName));
        return new Stack(new JeeflowFacade(ctx), repo, ctx, apply.TaskId!.Value, search);
    }

    private static string FlowJson(Dictionary<string, object?> reviewProperties, bool throughForkJoin)
    {
        Dictionary<string, object?> Node(string id, string type, Dictionary<string, object?> properties) =>
            new()
            {
                ["id"] = id,
                ["type"] = "snaker:" + type,
                ["text"] = new Dictionary<string, object?> { ["value"] = id },
                ["properties"] = properties,
            };
        var nodes = new List<object?>
        {
            Node("start", "start", new Dictionary<string, object?>()),
            Node("apply", "task", new Dictionary<string, object?> { ["assignee"] = "applicant" }),
        };
        var edges = new List<object?> { Edge("e0", "start", "apply") };
        if (throughForkJoin)
        {
            nodes.Add(Node("fork", "fork", new Dictionary<string, object?>()));
            nodes.Add(Node("join", "join", new Dictionary<string, object?>()));
            edges.Add(Edge("e1", "apply", "fork"));
            edges.Add(Edge("e2", "fork", "join"));
            edges.Add(Edge("e3", "join", "review_01"));
        }
        else
        {
            edges.Add(Edge("e1", "apply", "review_01"));
        }
        nodes.Add(Node("review_01", "task", reviewProperties));
        nodes.Add(Node("end", "end", new Dictionary<string, object?>()));
        edges.Add(Edge("e4", "review_01", "end"));
        return DefaultJsonProvider.Instance.ToJson(new Dictionary<string, object?>
        {
            ["name"] = "candidate-page-260",
            ["nodes"] = nodes,
            ["edges"] = edges,
        });
    }

    private static Dictionary<string, object?> Edge(string id, string source, string target) =>
        new()
        {
            ["id"] = id,
            ["type"] = "snaker:transition",
            ["sourceNodeId"] = source,
            ["targetNodeId"] = target,
            ["properties"] = new Dictionary<string, object?>(),
        };

    private sealed class FailingCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            throw new InvalidOperationException("candidate source failed");

        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution) =>
            throw new InvalidOperationException("candidate source failed");
    }
}
