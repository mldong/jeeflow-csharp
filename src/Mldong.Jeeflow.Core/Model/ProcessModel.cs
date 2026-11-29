namespace Mldong.Jeeflow.Core;

/// <summary>流程模型——整个流程定义的顶层对象（对齐 Java ProcessModel）。</summary>
public class ProcessModel : BaseModel
{
    public string? Type { get; set; }
    public string? InstanceUrl { get; set; }
    public string? ExpireTime { get; set; }
    public string? InstanceNoClass { get; set; }
    public string? PreInterceptors { get; set; }
    public string? PostInterceptors { get; set; }
    public string? RelTableName { get; set; }
    /// <summary>持久化模式：缺省 ARCHIVE（结束归档）/ SYNC（发起入库→节点推进→结束定稿）。</summary>
    public string? PersistMode { get; set; }
    public FlowData Ext { get; set; } = new();
    public List<NodeModel> Nodes { get; set; } = new();
    public List<TaskModel> Tasks { get; set; } = new();

    /// <summary>获取开始节点。</summary>
    public StartModel? GetStart()
    {
        foreach (var node in Nodes)
            if (node is StartModel start)
                return start;
        return null;
    }

    /// <summary>根据名称获取节点。</summary>
    public NodeModel? GetNode(string? nodeName)
    {
        foreach (var node in Nodes)
            if (nodeName != null && nodeName.Equals(node.Name, StringComparison.Ordinal))
                return node;
        return null;
    }

    /// <summary>获取下一个任务节点模型集合。</summary>
    public List<TaskModel> GetNextTaskModels(string? nodeName)
    {
        var res = new List<TaskModel>();
        var node = GetNode(nodeName);
        if (node == null) return res;
        foreach (var tm in node.Outputs)
            if (tm.Target is TaskModel direct)
                res.Add(direct);
        if (res.Count == 0)
        {
            foreach (var tm in node.Outputs)
                if (tm.Target != null)
                    res.AddRange(GetNextTaskModels(tm.Target.Name));
        }
        return res;
    }

    /// <summary>获取下一个任务节点的候选人（旧签名保留）。</summary>
    public Task<List<Candidate>> GetNextTaskModelCandidatesAsync(string? nodeName, ServiceContext context) =>
        GetNextTaskModelCandidatesAsync(nodeName, context, null);

    /// <summary>获取下一个任务节点的候选人；统一把目标节点与执行上下文传给 handler。</summary>
    public async Task<List<Candidate>> GetNextTaskModelCandidatesAsync(
        string? nodeName, ServiceContext context, Execution? execution)
    {
        var res = new List<Candidate>();
        var handlerExecution = execution ?? new Execution { Context = context };
        var previousNode = handlerExecution.NodeModel;
        try
        {
            foreach (var tm in GetNextTaskModels(nodeName))
            {
                handlerExecution.NodeModel = tm;
                res.AddRange(await GetCandidatesAsync(tm, context, handlerExecution));
            }
        }
        finally
        {
            handlerExecution.NodeModel = previousNode;
        }
        return res.Distinct().ToList();
    }

    /// <summary>根据任务模型获取候选人（旧签名保留）。</summary>
    public Task<List<Candidate>> GetCandidatesAsync(TaskModel taskModel, ServiceContext context) =>
        GetCandidatesAsync(taskModel, context, null);

    /// <summary>
    /// 根据任务模型获取候选人（issues/260）：全局池 → 节点声明 handler → 默认用户+角色并集。
    /// 单来源失败隔离，不丢掉其余来源；最终按用户 ID 去重并保留首次出现顺序。
    /// </summary>
    public async Task<List<Candidate>> GetCandidatesAsync(
        TaskModel taskModel, ServiceContext context, Execution? execution)
    {
        var res = new List<Candidate>();
        if (taskModel == null) return res;
        var handlerExecution = execution ?? new Execution { Context = context };
        var globallyExecuted = new HashSet<string>(StringComparer.Ordinal);

        // ① 全局 CandidateHandler 池。需要节点显式选择的动态 handler 不在此自动执行。
        foreach (var entry in context.CandidateHandlers)
        {
            if (!entry.Value.RunForEveryNode) continue;
            globallyExecuted.Add(entry.Key);
            await AppendHandlerCandidatesAsync(res, entry.Value, taskModel, handlerExecution);
        }

        // ② 节点声明的 candidateHandler；声明名不可解析或执行失败按空候选隔离。
        var handlerName = taskModel.CandidateHandlerName;
        if (!string.IsNullOrWhiteSpace(handlerName))
        {
            var name = handlerName.Trim();
            if (name != BuiltinCandidateHandlers.GlobalName && !globallyExecuted.Contains(name))
            {
                try
                {
                    var handler = context.FindCandidateHandler(name);
                    await AppendHandlerCandidatesAsync(res, handler, taskModel, handlerExecution);
                }
                catch
                {
                    // 候选人查询失败不向流程抛异常。
                }
            }
        }

        // ③ 默认用户 + 角色并集（未注册内置 handler 的旧上下文也保持兼容）。
        await AppendHandlerCandidatesAsync(res,
            new BuiltinCandidateHandlers.GlobalCandidateHandler(), taskModel, handlerExecution);
        return res.Distinct().ToList();
    }

    private static async Task AppendHandlerCandidatesAsync(
        List<Candidate> result, ICandidateHandler handler, TaskModel taskModel, Execution execution)
    {
        try
        {
            var candidates = await handler.HandleAsync(taskModel, execution);
            if (candidates != null) result.AddRange(candidates);
        }
        catch
        {
            // 单来源失败只丢该来源，其余来源继续合并。
        }
    }

    /// <summary>获取指定类型的所有节点（从 start 沿图遍历）。</summary>
    public List<T> GetModels<T>() where T : NodeModel
    {
        var models = new List<T>();
        var start = GetStart();
        if (start != null)
            BuildModels(models, start.GetNextModels<T>());
        return models;
    }

    private void BuildModels<T>(List<T> models, List<T> nextModels) where T : NodeModel
    {
        foreach (var nextModel in nextModels)
        {
            if (!models.Contains(nextModel))
            {
                models.Add(nextModel);
                BuildModels(models, nextModel.GetNextModels<T>());
            }
        }
    }
}
