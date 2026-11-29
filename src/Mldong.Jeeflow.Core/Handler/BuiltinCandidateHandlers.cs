namespace Mldong.Jeeflow.Core;

/// <summary>
/// 六枚内置候选人处理器（issues/260）。注册名逐字使用 Java FQCN；
/// 元数据与运行时注册共用 <see cref="Metadata"/>，避免字典有、运行时取不到。
/// </summary>
public static class BuiltinCandidateHandlers
{
    public const string GlobalName = "com.mldong.jeeflow.interceptor.impl.GlobalCandidateHandler";
    public const string PostName = "com.mldong.jeeflow.interceptor.impl.PostCandidateHandler";
    public const string DeptLeaderName = "com.mldong.jeeflow.interceptor.impl.DeptLeaderCandidateHandler";
    public const string DeptMainLeaderName = "com.mldong.jeeflow.interceptor.impl.DeptMainLeaderCandidateHandler";
    public const string SameAsAssigneeName = "com.mldong.jeeflow.interceptor.impl.SameAsAssigneeCandidateHandler";
    public const string FormFieldName = "com.mldong.jeeflow.interceptor.impl.FormFieldCandidateHandler";

    private static readonly HandlerMeta[] MetadataInternal =
    {
        new("CandidateHandler", GlobalName, "指定用户和角色候选人", -9999),
        new("CandidateHandler", PostName, "指定岗位候选人", 120),
        new("CandidateHandler", DeptLeaderName, "指定部门负责人候选人", 130),
        new("CandidateHandler", DeptMainLeaderName, "指定部门分管领导候选人", 140),
        new("CandidateHandler", SameAsAssigneeName, "与下一节点办理人一致候选人", 150),
        new("CandidateHandler", FormFieldName, "表单字段候选人", 160),
    };

    private static readonly Dictionary<string, Func<ICandidateHandler>> Factories = new()
    {
        [GlobalName] = () => new GlobalCandidateHandler(),
        [PostName] = () => new PostCandidateHandler(),
        [DeptLeaderName] = () => new DeptLeaderCandidateHandler(),
        [DeptMainLeaderName] = () => new DeptMainLeaderCandidateHandler(),
        [SameAsAssigneeName] = () => new SameAsAssigneeCandidateHandler(),
        [FormFieldName] = () => new FormFieldCandidateHandler(),
    };

    /// <summary>内置候选人元数据单一事实源（显示名与 order）。</summary>
    public static IReadOnlyList<HandlerMeta> Metadata => MetadataInternal;

    /// <summary>把六枚内置处理器按 Java FQCN 注册进运行时。</summary>
    public static void RegisterBuiltins(ServiceContext context)
    {
        foreach (var meta in MetadataInternal)
            context.RegisterCandidateHandler(meta.ClassName, Factories[meta.ClassName]());
    }

    /// <summary>默认用户 + 角色并集；角色逐条查询，单条失败跳过。</summary>
    public sealed class GlobalCandidateHandler : ICandidateHandler
    {
        // 旧签名没有执行上下文，仍兼容返回静态用户；角色来源由上下文重载补齐。
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(CandidateSupport.ToCandidates(
                CandidateSupport.SplitValues(Value(taskModel, "candidateUsers"))));

        public async Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution)
        {
            if (taskModel == null) return new List<Candidate>();
            var result = CandidateSupport.ToCandidates(
                CandidateSupport.SplitValues(Value(taskModel, "candidateUsers")));
            var org = execution?.Context.OrgUserProvider;
            if (org == null) return result;

            foreach (var roleCode in CandidateSupport.SplitValues(Value(taskModel, "candidateGroups")))
            {
                try
                {
                    var userIds = await org.FindByRoleAsync(roleCode);
                    if (userIds != null) result.AddRange(CandidateSupport.ToCandidates(userIds));
                }
                catch
                {
                    // 单角色失败不影响其余角色与静态用户。
                }
            }
            return result.Distinct().ToList();
        }

        // Global 由 ProcessModel 作为默认兼容源统一调用，避免注册池与默认源重复查询。
        public bool RunForEveryNode => false;
    }

    /// <summary>candidatePosts 多岗位成员并集。</summary>
    public sealed class PostCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(new List<Candidate>());

        public async Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution)
        {
            if (taskModel == null) return new List<Candidate>();
            var provider = execution?.Context.PostUserProvider;
            if (provider == null) return new List<Candidate>();
            var result = new List<Candidate>();
            foreach (var postCode in CandidateSupport.SplitValues(taskModel.CandidatePosts))
            {
                try
                {
                    var userIds = await provider.FindByPostAsync(postCode);
                    if (userIds != null) result.AddRange(CandidateSupport.ToCandidates(userIds));
                }
                catch
                {
                    // 单岗位失败只跳过该岗位。
                }
            }
            return result.Distinct().ToList();
        }
    }

    /// <summary>candidateDeptIds 多部门负责人并集。</summary>
    public sealed class DeptLeaderCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(new List<Candidate>());

        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution) =>
            ResolveAsync(taskModel, execution, false);

        internal static async Task<List<Candidate>?> ResolveAsync(
            TaskModel? taskModel, Execution? execution, bool mainLeader)
        {
            if (taskModel == null) return new List<Candidate>();
            var provider = execution?.Context.OrgUserProvider;
            if (provider == null) return new List<Candidate>();
            var result = new List<Candidate>();
            foreach (var deptId in CandidateSupport.SplitValues(taskModel.CandidateDeptIds))
            {
                try
                {
                    var userIds = mainLeader
                        ? await provider.FindDeptMainLeadersAsync(deptId)
                        : await provider.FindDeptLeadersAsync(deptId);
                    if (userIds != null) result.AddRange(CandidateSupport.ToCandidates(userIds));
                }
                catch
                {
                    // 单部门失败只跳过该部门。
                }
            }
            return result.Distinct().ToList();
        }

        // 负责人／分管领导共用候选来源键，必须由节点明确选择，不能两档同时全局执行。
        public bool RunForEveryNode => false;
    }

    /// <summary>candidateDeptIds 多部门分管领导并集。</summary>
    public sealed class DeptMainLeaderCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(new List<Candidate>());

        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution) =>
            DeptLeaderCandidateHandler.ResolveAsync(taskModel, execution, true);

        public bool RunForEveryNode => false;
    }

    /// <summary>复用下一节点默认参与者解析；显式忽略 tf_nextNodeOperator。</summary>
    public sealed class SameAsAssigneeCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(new List<Candidate>());

        public async Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution)
        {
            if (taskModel == null || execution == null) return new List<Candidate>();
            var previous = execution.NodeModel;
            execution.NodeModel = taskModel;
            try
            {
                var actors = await CreateTaskHandler.ResolveDefaultActorsAsync(taskModel, execution);
                return CandidateSupport.ToCandidates(actors);
            }
            catch
            {
                // 候选人查询失败不向流程抛异常；任务创建仍保留原有显式错误语义。
                return new List<Candidate>();
            }
            finally
            {
                execution.NodeModel = previous;
            }
        }

        public bool RunForEveryNode => false;
    }

    /// <summary>表单字段四档查找后转用户 ID 列表。</summary>
    public sealed class FormFieldCandidateHandler : ICandidateHandler
    {
        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel) =>
            Task.FromResult<List<Candidate>?>(new List<Candidate>());

        public Task<List<Candidate>?> HandleAsync(TaskModel taskModel, Execution? execution)
        {
            if (taskModel == null || execution == null)
                return Task.FromResult<List<Candidate>?>(new List<Candidate>());
            var value = CandidateSupport.FindFieldValue(execution.Args, taskModel.Name);
            return Task.FromResult<List<Candidate>?>(
                CandidateSupport.ToCandidates(CandidateSupport.SplitValues(value)));
        }

        public bool RunForEveryNode => false;
    }

    private static object? Value(TaskModel? model, string key) =>
        model != null && model.Ext.TryGetValue(key, out var value) ? value : null;
}
