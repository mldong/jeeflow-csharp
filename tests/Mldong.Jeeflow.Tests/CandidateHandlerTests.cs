using Mldong.Jeeflow.Core;
using Xunit;

namespace Mldong.Jeeflow.Tests;

/// <summary>issues/260：六枚内置候选人处理类、上下文兼容、元数据与运行时一致性。</summary>
public class CandidateHandlerTests
{
    private const string FqGlobal = BuiltinCandidateHandlers.GlobalName;
    private const string FqPost = BuiltinCandidateHandlers.PostName;
    private const string FqDeptLeader = BuiltinCandidateHandlers.DeptLeaderName;
    private const string FqDeptMain = BuiltinCandidateHandlers.DeptMainLeaderName;
    private const string FqSame = BuiltinCandidateHandlers.SameAsAssigneeName;
    private const string FqForm = BuiltinCandidateHandlers.FormFieldName;
    private const string FqOperator =
        "com.mldong.jeeflow.interceptor.impl.OperatorAssignmentHandler";

    private sealed class OrgProv : IOrgUserProvider
    {
        private static readonly Dictionary<string, List<string>?> Leaders = new()
        {
            ["D1"] = new() { "leader1", "leader2" },
            ["D2"] = new() { "leader2", "leader3" },
            ["0"] = new() { "zeroLeader" },
            ["blank"] = new() { null!, "", "   ", " padded ", "padded" },
            ["nullList"] = null!,
        };
        private static readonly Dictionary<string, List<string>?> MainLeaders = new()
        {
            ["D1"] = new() { "boss1", "boss2" },
            ["D2"] = new() { "boss2", "boss3" },
            ["0"] = new() { "zeroMain" },
        };
        private static readonly Dictionary<string, List<string>?> Roles = new()
        {
            ["R1"] = new() { "role1", "role2" },
            ["R2"] = new() { "role2", "role3" },
            ["0"] = new() { "zeroRole" },
            ["blank"] = new() { null!, "", "   ", " padded ", "padded" },
            ["nullList"] = null!,
        };

        public List<string> LeaderCalls { get; } = new();
        public List<string> MainLeaderCalls { get; } = new();
        public List<string> RoleCalls { get; } = new();
        public HashSet<string> LeaderFailures { get; } = new();
        public HashSet<string> MainLeaderFailures { get; } = new();
        public HashSet<string> RoleFailures { get; } = new();

        public Task<List<string>> FindDeptLeadersAsync(string deptId)
        {
            LeaderCalls.Add(deptId);
            if (LeaderFailures.Contains(deptId)) throw new InvalidOperationException("leader lookup failed");
            return Task.FromResult(Leaders.TryGetValue(deptId, out var ids) ? ids! : new List<string>());
        }

        public Task<List<string>> FindDeptMainLeadersAsync(string deptId)
        {
            MainLeaderCalls.Add(deptId);
            if (MainLeaderFailures.Contains(deptId)) throw new InvalidOperationException("main leader lookup failed");
            return Task.FromResult(MainLeaders.TryGetValue(deptId, out var ids) ? ids! : new List<string>());
        }

        public Task<List<string>> FindByRoleAsync(string roleCode)
        {
            RoleCalls.Add(roleCode);
            if (RoleFailures.Contains(roleCode)) throw new InvalidOperationException("role lookup failed");
            return Task.FromResult(Roles.TryGetValue(roleCode, out var ids) ? ids! : new List<string>());
        }
    }

    private sealed class PostProv : IPostUserProvider
    {
        private static readonly Dictionary<string, List<string>?> Posts = new()
        {
            ["P1"] = new() { "post1", "post2" },
            ["P2"] = new() { "post2", "post3" },
            ["0"] = new() { "zeroPost" },
            ["blank"] = new() { null!, "", "   ", " padded ", "padded" },
            ["nullList"] = null!,
        };

        public List<string> Calls { get; } = new();
        public HashSet<string> Failures { get; } = new();

        public Task<List<string>> FindByPostAsync(string postCode)
        {
            Calls.Add(postCode);
            if (Failures.Contains(postCode)) throw new InvalidOperationException("post lookup failed");
            return Task.FromResult(Posts.TryGetValue(postCode, out var ids) ? ids! : new List<string>());
        }
    }

    private static ServiceContext Context(IOrgUserProvider? org = null, IPostUserProvider? post = null,
        bool registerBuiltins = true)
    {
        var ctx = new ServiceContext(new MemoryRepository())
        {
            OrgUserProvider = org,
            PostUserProvider = post,
        };
        if (registerBuiltins)
        {
            BuiltinCandidateHandlers.RegisterBuiltins(ctx);
            ctx.RegisterAssignmentHandler(FqOperator, new BuiltinAssignmentHandlers.OperatorAssignmentHandler());
        }
        return ctx;
    }

    private static Execution Exec(ServiceContext ctx, FlowData? args = null, ProcessInstance? instance = null) =>
        new()
        {
            Context = ctx,
            Args = args ?? new FlowData(),
            ProcessInstance = instance ?? new ProcessInstance { Operator = "applicant1" },
            Operator = "operator1",
        };

    private static TaskModel Model(string name = "review") => new() { Name = name };

    private static async Task<List<string>> Ids(ICandidateHandler handler, TaskModel model, Execution execution)
    {
        var candidates = await handler.HandleAsync(model, execution);
        return (candidates ?? new List<Candidate>()).Select(c => c.ActorId!).ToList();
    }

    [Fact]
    public async Task GlobalMergesUsersThenRolesAndDedupesInFirstSeenOrder()
    {
        var org = new OrgProv();
        var model = Model();
        model.Ext["candidateUsers"] = " user1, user2,user1, , ";
        model.Ext["candidateGroups"] = "R1,R2,R1";
        var result = await Ids(new BuiltinCandidateHandlers.GlobalCandidateHandler(), model, Exec(Context(org)));
        Assert.Equal(new[] { "user1", "user2", "role1", "role2", "role3" }, result);
        Assert.Equal(new[] { "R1", "R2" }, org.RoleCalls);
    }

    [Fact]
    public async Task GlobalSkipsFailedRoleAndKeepsUsersAndOtherRoles()
    {
        var org = new OrgProv();
        org.RoleFailures.Add("R1");
        var model = Model();
        model.Ext["candidateUsers"] = "user1";
        model.Ext["candidateGroups"] = "R1,R2";
        Assert.Equal(new[] { "user1", "role2", "role3" },
            await Ids(new BuiltinCandidateHandlers.GlobalCandidateHandler(), model, Exec(Context(org))));
    }

    [Fact]
    public async Task GlobalHandlesArraysBlankIdsZeroAndMissingProvider()
    {
        var org = new OrgProv();
        var model = Model();
        model.Ext["candidateUsers"] = new object?[] { " user1 ", "", null, "user1" };
        model.Ext["candidateGroups"] = new object?[] { "0", "blank", "nullList" };
        Assert.Equal(new[] { "user1", "zeroRole", "padded" },
            await Ids(new BuiltinCandidateHandlers.GlobalCandidateHandler(), model, Exec(Context(org))));

        model.Ext["candidateGroups"] = "R1";
        Assert.Equal(new[] { "user1" },
            await Ids(new BuiltinCandidateHandlers.GlobalCandidateHandler(), model, Exec(Context())));
    }

    [Fact]
    public async Task OldGlobalSignatureRemainsUsableForStaticUsers()
    {
        var model = Model();
        model.Ext["candidateUsers"] = "user1,user2";
        var candidates = await new BuiltinCandidateHandlers.GlobalCandidateHandler().HandleAsync(model);
        Assert.Equal(new[] { "user1", "user2" }, candidates!.Select(c => c.ActorId));
    }

    [Fact]
    public async Task PostMergesMultiplePostsAndIsolatesSingleFailure()
    {
        var post = new PostProv();
        post.Failures.Add("P1");
        var model = Model();
        model.Ext["candidatePosts"] = new object?[] { "P1", "P2", "P2", "BAD" };
        Assert.Equal(new[] { "post2", "post3" },
            await Ids(new BuiltinCandidateHandlers.PostCandidateHandler(), model, Exec(Context(post: post))));
        Assert.Equal(new[] { "P1", "P2", "BAD" }, post.Calls);
    }

    [Fact]
    public async Task PostParsesCommaStringWithoutSplittingArrayElementsAgain()
    {
        var stringProvider = new PostProv();
        var model = Model();
        model.Ext["candidatePosts"] = " , P1, ,P2,P1, ";
        Assert.Equal(new[] { "post1", "post2", "post3" },
            await Ids(new BuiltinCandidateHandlers.PostCandidateHandler(), model, Exec(Context(post: stringProvider))));
        Assert.Equal(new[] { "P1", "P2" }, stringProvider.Calls);

        var arrayProvider = new PostProv();
        model.Ext["candidatePosts"] = new[] { "P1,P2" };
        Assert.Empty(await Ids(new BuiltinCandidateHandlers.PostCandidateHandler(), model,
            Exec(Context(post: arrayProvider))));
        Assert.Equal(new[] { "P1,P2" }, arrayProvider.Calls);
    }

    [Fact]
    public async Task PostKeepsZeroDropsBlankAndMissingProviderIsEmpty()
    {
        var post = new PostProv();
        var model = Model();
        model.Ext["candidatePosts"] = new object?[] { 0, "blank", "nullList" };
        Assert.Equal(new[] { "zeroPost", "padded" },
            await Ids(new BuiltinCandidateHandlers.PostCandidateHandler(), model, Exec(Context(post: post))));
        Assert.Equal(new[] { "0", "blank", "nullList" }, post.Calls);
        Assert.Empty(await Ids(new BuiltinCandidateHandlers.PostCandidateHandler(), model, Exec(Context())));
    }

    [Fact]
    public async Task DeptHandlersUseTheirOwnSpiAndKeepProviderOrder()
    {
        var org = new OrgProv();
        var model = Model();
        model.Ext["candidateDeptIds"] = "D1,D2,D1,BAD";
        Assert.Equal(new[] { "leader1", "leader2", "leader3" },
            await Ids(new BuiltinCandidateHandlers.DeptLeaderCandidateHandler(), model, Exec(Context(org))));
        Assert.Equal(new[] { "boss1", "boss2", "boss3" },
            await Ids(new BuiltinCandidateHandlers.DeptMainLeaderCandidateHandler(), model, Exec(Context(org))));
        Assert.Equal(new[] { "D1", "D2", "BAD" }, org.LeaderCalls);
        Assert.Equal(new[] { "D1", "D2", "BAD" }, org.MainLeaderCalls);
    }

    [Fact]
    public async Task DeptHandlersIsolateFailureAndAcceptArrayAndZero()
    {
        var org = new OrgProv();
        org.LeaderFailures.Add("D1");
        org.MainLeaderFailures.Add("D1");
        var model = Model();
        model.Ext["candidateDeptIds"] = new object?[] { "D1", "D2", 0 };
        Assert.Equal(new[] { "leader2", "leader3", "zeroLeader" },
            await Ids(new BuiltinCandidateHandlers.DeptLeaderCandidateHandler(), model, Exec(Context(org))));
        Assert.Equal(new[] { "boss2", "boss3", "zeroMain" },
            await Ids(new BuiltinCandidateHandlers.DeptMainLeaderCandidateHandler(), model, Exec(Context(org))));
        Assert.Empty(await Ids(new BuiltinCandidateHandlers.DeptLeaderCandidateHandler(), model, Exec(Context())));
        Assert.Empty(await Ids(new BuiltinCandidateHandlers.DeptMainLeaderCandidateHandler(), model, Exec(Context())));
    }

    [Fact]
    public async Task SameAsAssigneeUsesDefaultResolutionAndIgnoresNextNodeOperator()
    {
        var ctx = Context();
        var model = Model();
        model.Assignee = "applicant,leader";
        var args = new FlowData { [FlowConst.NextNodeOperator] = "wrong1,wrong2" };
        var execution = Exec(ctx, args);
        var previous = new TaskModel { Name = "previous" };
        execution.NodeModel = previous;
        Assert.Equal(new[] { "applicant1", "leader" },
            await Ids(new BuiltinCandidateHandlers.SameAsAssigneeCandidateHandler(), model, execution));
        Assert.Same(previous, execution.NodeModel);
    }

    [Fact]
    public async Task SameAsAssigneeSupportsVariableAssigneeAndAssignmentHandlerFallback()
    {
        var ctx = Context();
        var handler = new BuiltinCandidateHandlers.SameAsAssigneeCandidateHandler();
        var model = Model();
        model.Assignee = "approvers";
        var execution = Exec(ctx, new FlowData { ["approvers"] = new object?[] { "u1", "u2", "u1" } });
        Assert.Equal(new[] { "u1", "u2" }, await Ids(handler, model, execution));

        model.Assignee = null;
        model.AssignmentHandler = FqOperator;
        Assert.Equal(new[] { "applicant1" }, await Ids(handler, model, execution));

        model.Assignee = "fixed";
        Assert.Equal(new[] { "fixed" }, await Ids(handler, model, execution));
    }

    [Fact]
    public async Task SameAsAssigneeEmptyOrFailedResolutionReturnsEmpty()
    {
        var ctx = Context();
        var handler = new BuiltinCandidateHandlers.SameAsAssigneeCandidateHandler();
        var model = Model();
        Assert.Empty(await Ids(handler, model, Exec(ctx)));
        model.AssignmentHandler = "missing.handler";
        Assert.Empty(await Ids(handler, model, Exec(ctx)));
        Assert.Empty((await handler.HandleAsync(model))!);
    }

    [Theory]
    [InlineData("review", "f_review", "u1,u2", "review", "wrong", "u1,u2")]
    [InlineData("review", "review", "u2", "other", "u1", "u2")]
    [InlineData("manager#approver", "approver", "u3,u4", "f_approver", "wrong", "u3,u4")]
    [InlineData("manager#approver", "f_approver", "u4", "other", "u3", "u4")]
    [InlineData("review_01", "f_review", "u5", "review", "wrong", "u5")]
    [InlineData("review_01", "review", "u6", "other", "u5", "u6")]
    public async Task FormFieldUsesFourTierLookupInPriorityOrder(
        string nodeKey, string key1, string value1, string key2, string value2, string expected)
    {
        var args = new FlowData().Set(key1, value1).Set(key2, value2);
        var result = await Ids(new BuiltinCandidateHandlers.FormFieldCandidateHandler(),
            Model(nodeKey), Exec(Context(), args));
        Assert.Equal(expected.Split(','), result);
    }

    [Fact]
    public async Task FormFieldHashUsesLastSegmentAndNumberSuffixUsesLazyBase()
    {
        var handler = new BuiltinCandidateHandlers.FormFieldCandidateHandler();
        Assert.Equal(new[] { "u1" }, await Ids(handler, Model("a#b#approver"),
            Exec(Context(), new FlowData().Set("approver", "u1").Set("f_approver", "wrong"))));
        Assert.Equal(new[] { "u2" }, await Ids(handler, Model("a_b_01"),
            Exec(Context(), new FlowData().Set("f_a_b", "u2").Set("a", "wrong"))));
        Assert.Empty(await Ids(handler, Model("_01"),
            Exec(Context(), new FlowData().Set("f_", "wrong"))));
    }

    [Fact]
    public async Task FormFieldPresentNullStopsFallbackAndMissingKeyIsEmpty()
    {
        var handler = new BuiltinCandidateHandlers.FormFieldCandidateHandler();
        Assert.Empty(await Ids(handler, Model("review"),
            Exec(Context(), new FlowData().Set("f_review", null).Set("review", "wrong"))));
        Assert.Empty(await Ids(handler, Model("manager#approver"),
            Exec(Context(), new FlowData().Set("approver", null).Set("f_approver", "wrong"))));
        Assert.Empty(await Ids(handler, Model("review"), Exec(Context(), new FlowData().Set("other", "u1"))));
    }

    [Fact]
    public async Task FormFieldArrayElementsAreNotResplitAndValuesAreTrimmedDeduped()
    {
        var model = Model("review");
        var args = new FlowData().Set("f_review", new object?[] { "u1,u2", " u3 ", "u3", "", null, 0 });
        Assert.Equal(new[] { "u1,u2", "u3", "0" },
            await Ids(new BuiltinCandidateHandlers.FormFieldCandidateHandler(), model, Exec(Context(), args)));
    }

    [Fact]
    public async Task ProcessModelUnionsDeclaredHandlerWithDefaultUsersAndRoles()
    {
        var ctx = Context(new OrgProv(), new PostProv());
        var model = Model();
        model.CandidateHandler = FqPost;
        model.Ext["candidateUsers"] = "user1";
        model.Ext["candidateGroups"] = "R1";
        model.Ext["candidatePosts"] = "P1";
        var result = await new ProcessModel().GetCandidatesAsync(model, ctx, Exec(ctx));
        Assert.Equal(new[] { "post1", "post2", "user1", "role1", "role2" },
            result.Select(c => c.ActorId));
    }

    [Fact]
    public async Task OldCustomCandidateHandlerRunsThroughDefaultContextOverload()
    {
        var ctx = Context(registerBuiltins: false);
        ctx.RegisterCandidateHandler("legacy.CandidateHandler", new LegacyCandidateHandler());
        var result = await new ProcessModel().GetCandidatesAsync(Model(), ctx);
        Assert.Equal(new[] { "legacyUser" }, result.Select(c => c.ActorId));
    }

    [Fact]
    public void MetadataAndRuntimeContainTheSameSixJavaNamesInOrder()
    {
        var metas = new HandlerRegistry().ListHandlers("CandidateHandler");
        Assert.Equal(new[] { FqGlobal, FqPost, FqDeptLeader, FqDeptMain, FqSame, FqForm },
            metas.Select(m => m.ClassName));
        Assert.Equal(new[] { -9999, 120, 130, 140, 150, 160 }, metas.Select(m => m.Order));
        Assert.Equal(new[]
        {
            "指定用户和角色候选人", "指定岗位候选人", "指定部门负责人候选人",
            "指定部门分管领导候选人", "与下一节点办理人一致候选人", "表单字段候选人",
        }, metas.Select(m => m.DisplayName));

        var ctx = Context();
        Assert.Equal(6, ctx.CandidateHandlers.Count);
        Assert.IsType<BuiltinCandidateHandlers.GlobalCandidateHandler>(ctx.FindCandidateHandler(FqGlobal));
        Assert.IsType<BuiltinCandidateHandlers.PostCandidateHandler>(ctx.FindCandidateHandler(FqPost));
        Assert.IsType<BuiltinCandidateHandlers.DeptLeaderCandidateHandler>(ctx.FindCandidateHandler(FqDeptLeader));
        Assert.IsType<BuiltinCandidateHandlers.DeptMainLeaderCandidateHandler>(ctx.FindCandidateHandler(FqDeptMain));
        Assert.IsType<BuiltinCandidateHandlers.SameAsAssigneeCandidateHandler>(ctx.FindCandidateHandler(FqSame));
        Assert.IsType<BuiltinCandidateHandlers.FormFieldCandidateHandler>(ctx.FindCandidateHandler(FqForm));
    }

    [Fact]
    public async Task EveryMetadataEntryActuallyExecutesThroughRuntimeRegistry()
    {
        var ctx = Context(new OrgProv(), new PostProv());
        var model = Model();
        model.Assignee = "fixed";
        model.Ext["candidateUsers"] = "user1";
        model.Ext["candidatePosts"] = "P1";
        model.Ext["candidateDeptIds"] = "D1";
        var execution = Exec(ctx, new FlowData().Set("f_review", "formUser"));

        Assert.Equal(new[] { "user1" },
            (await ctx.FindCandidateHandler(FqGlobal).HandleAsync(model, execution))!.Select(c => c.ActorId));
        Assert.Equal(new[] { "post1", "post2" },
            (await ctx.FindCandidateHandler(FqPost).HandleAsync(model, execution))!.Select(c => c.ActorId));
        Assert.Equal(new[] { "leader1", "leader2" },
            (await ctx.FindCandidateHandler(FqDeptLeader).HandleAsync(model, execution))!.Select(c => c.ActorId));
        Assert.Equal(new[] { "boss1", "boss2" },
            (await ctx.FindCandidateHandler(FqDeptMain).HandleAsync(model, execution))!.Select(c => c.ActorId));
        Assert.Equal(new[] { "fixed" },
            (await ctx.FindCandidateHandler(FqSame).HandleAsync(model, execution))!.Select(c => c.ActorId));
        Assert.Equal(new[] { "formUser" },
            (await ctx.FindCandidateHandler(FqForm).HandleAsync(model, execution))!.Select(c => c.ActorId));
    }

    [Fact]
    public void ParserPreservesCandidateArraysAndSourceDetectionDistinguishesEmpty()
    {
        var root = FlowRoot(new Dictionary<string, object?>
        {
            ["candidateUsers"] = "",
            ["candidateGroups"] = "   ",
            ["candidatePosts"] = new object?[] { "P1", "P2" },
            ["candidateDeptIds"] = new object?[] { "D1" },
        });
        var model = ModelParser.Parse(System.Text.Encoding.UTF8.GetBytes(
            DefaultJsonProvider.Instance.ToJson(root)), new ServiceContext(new MemoryRepository()));
        var task = Assert.Single(model.Tasks, t => t.Name == "review");
        Assert.IsType<List<object?>>(task.CandidatePosts);
        Assert.IsType<List<object?>>(task.CandidateDeptIds);
        Assert.True(CandidateSupport.HasCandidateSource(task));

        var emptyRoot = FlowRoot(new Dictionary<string, object?>
        {
            ["candidateUsers"] = new object?[] { null, "", "   " },
            ["candidateGroups"] = ", ,",
            ["candidatePosts"] = Array.Empty<object?>(),
            ["candidateDeptIds"] = Array.Empty<object?>(),
        });
        var emptyModel = ModelParser.Parse(System.Text.Encoding.UTF8.GetBytes(
            DefaultJsonProvider.Instance.ToJson(emptyRoot)), new ServiceContext(new MemoryRepository()));
        Assert.False(CandidateSupport.HasCandidateSource(
            Assert.Single(emptyModel.Tasks, t => t.Name == "review")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CandidateHandlerBlankIsNotConfigured(string? handler)
    {
        var model = Model();
        model.CandidateHandler = handler;
        Assert.False(CandidateSupport.HasCandidateSource(model));
    }

    [Fact]
    public void CandidateHandlerAndStaticSourceMarkConfiguredEvenWhenLookupWillBeEmpty()
    {
        var model = Model();
        model.CandidateHandler = FqPost;
        Assert.True(CandidateSupport.HasCandidateSource(model));
        model.CandidateHandler = null;
        model.Ext["candidatePosts"] = "missing";
        Assert.True(CandidateSupport.HasCandidateSource(model));
    }

    private static Dictionary<string, object?> FlowRoot(Dictionary<string, object?> reviewProperties)
    {
        Dictionary<string, object?> Node(string id, string type, Dictionary<string, object?> properties) =>
            new()
            {
                ["id"] = id,
                ["type"] = "snaker:" + type,
                ["text"] = new Dictionary<string, object?> { ["value"] = id },
                ["properties"] = properties,
            };
        return new Dictionary<string, object?>
        {
            ["name"] = "candidate-parser",
            ["nodes"] = new List<object?>
            {
                Node("start", "start", new Dictionary<string, object?>()),
                Node("apply", "task", new Dictionary<string, object?> { ["assignee"] = "applicant" }),
                Node("review", "task", reviewProperties),
                Node("end", "end", new Dictionary<string, object?>()),
            },
            ["edges"] = new List<object?>
            {
                Edge("e0", "start", "apply"), Edge("e1", "apply", "review"), Edge("e2", "review", "end"),
            },
        };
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

    private sealed class LegacyCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(new List<Candidate> { new("legacyUser", "legacyUser", "user") });
    }
}
