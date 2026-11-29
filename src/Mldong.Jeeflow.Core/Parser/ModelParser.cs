namespace Mldong.Jeeflow.Core;

/// <summary>
/// 模型解析器——将 LogicFlow JSON 流程定义解析为 ProcessModel（对齐 Java ModelParser + 各 NodeParser）。
/// 注册表形态承载 Java 的 NodeParser SPI：node.type（snaker:*）→ 模型构造，零反射。
/// </summary>
public static class ModelParser
{
    public const string NodeNamePrefix = "snaker:";

    // 节点 properties 键（对齐 Java NodeParser 常量）
    public const string TextValueKey = "value";
    public const string WidthKey = "width";
    public const string HeightKey = "height";
    public const string PreInterceptorsKey = "preInterceptors";
    public const string PostInterceptorsKey = "postInterceptors";
    public const string ExprKey = "expr";
    public const string HandleClassKey = "handleClass";
    public const string FormKey = "form";
    public const string AssigneeKey = "assignee";
    public const string AssignmentHandleKey = "assignmentHandler";
    public const string TaskTypeKey = "taskType";
    public const string PerformTypeKey = "performType";
    public const string ReminderTimeKey = "reminderTime";
    public const string ReminderRepeatKey = "reminderRepeat";
    public const string ExpireTimeKey = "expireTime";
    public const string AuthExecuteKey = "autoExecute";
    public const string CallbackKey = "callback";
    public const string ExtFieldKey = "field";
    public const string CandidateUsersKey = "candidateUsers";
    public const string CandidateGroupsKey = "candidateGroups";
    public const string CandidatePostsKey = "candidatePosts";
    public const string CandidateDeptIdsKey = "candidateDeptIds";
    public const string CandidateHandlerKey = "candidateHandler";
    public const string CountersignTypeKey = "countersignType";
    public const string CountersignCompletionConditionKey = "countersignCompletionCondition";
    /// <summary>退回发起人后的重提方式（NORMAL 缺省 / RETURN_TO_SOURCE；非法值解析期报错）。</summary>
    public const string ReapplyModeKey = ReapplySupport.PropReapplyMode;
    /// <summary>后加签开关（缺省 false；非法值解析期报错，规范 02 §4.3）。</summary>
    public const string AllowAddSignKey = AddSignSupport.PropAllowAddSign;
    /// <summary>后加签轮次上限（0＝不限，缺省 0；非法值解析期报错，规范 02 §4.3）。</summary>
    public const string AddSignMaxRoundsKey = AddSignSupport.PropAddSignMaxRounds;
    /// <summary>已办撤回开关（缺省 false；非法值解析期报错，规范 02 §4.4 · issues/246）。</summary>
    public const string AllowRecallKey = RecallSupport.PropAllowRecall;
    /// <summary>动态会签（征询模式）开关（缺省 false；非法值解析期报错，规范 02 §4.4 · issues/247）。</summary>
    public const string DynamicCountersignKey = CollectSupport.PropDynamicCountersign;
    public const string ClassKey = "clazz";
    public const string MethodNameKey = "methodName";
    public const string ArgsKey = "args";
    public const string ReturnValKey = "val";
    public const string VersionKey = "version";
    public const string ProcessNameKey = "processName";

    /// <summary>将流程定义 JSON 字节解析为流程模型。</summary>
    public static ProcessModel Parse(byte[]? bytes, ServiceContext context)
    {
        if (bytes == null || bytes.Length == 0)
            throw new JeeflowException("读取流程定义 JSON 失败");
        var json = context.JsonProviderOrDefault;
        string jsonStr;
        try
        {
            jsonStr = System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception)
        {
            throw new JeeflowException("读取流程定义 JSON 失败");
        }
        Dictionary<string, object?>? root;
        try
        {
            root = json.FromJson(jsonStr) as Dictionary<string, object?>;
        }
        catch (Exception e)
        {
            // issues/137-G／139 的 c# 主腿：这里此前**没有** try/catch，System.Text.Json 的原文
            // （带行列号，如 "'{' is invalid after a value..."）会一路冒到门面顶层
            // `JeeflowFacade.cs` 的 `Error(e.Message)` ⇒ 内部详情直接进用户面 msg。
            // 改成与上面两档同一条 java 逐字基准文案，原文交 LogWarning 落 stderr（cause 分离）。
            // 注：**不在 DefaultJsonProvider 里兜**——那是全栈共用的 JSON SPI（变量、设计 content 等
            // 都走它），把"读取流程定义 JSON 失败"写进 provider 会误标别的调用方。
            context.LogWarning("读取流程定义 JSON 失败：" + e);
            throw new JeeflowException(-1, "读取流程定义 JSON 失败", e);
        }
        if (root is null)
            // 合法 JSON 但不是对象（`[]`／`null`／裸标量）：保持既有形状——给空模型，不报错。
            return new ProcessModel();
        return Parse(root, context);
    }

    /// <summary>将流程定义对象图解析为流程模型。</summary>
    public static ProcessModel Parse(Dictionary<string, object?> root, ServiceContext context)
    {
        var processModel = new ProcessModel
        {
            Name = Str(root, "name"),
            DisplayName = Str(root, "displayName"),
            Type = Str(root, "type"),
            InstanceUrl = Str(root, "instanceUrl"),
            InstanceNoClass = Str(root, "instanceNoClass"),
            PostInterceptors = Str(root, "postInterceptors"),
            PreInterceptors = Str(root, "preInterceptors"),
            RelTableName = Str(root, "relTableName"),
            PersistMode = Str(root, "persistMode"),
            // issues/137 A · 裁定 A（批二 §3-4）· **这一行就是本栈的断链**：
            // `JeeflowEngine.cs:59-61` 读的是 `model.ExpireTime`（流程定义**顶层**的「期望完成时间」
            // 表达式，spec 02:21/55），而本初始化器此前逐字段搬了九项、**唯独漏了 ExpireTime**
            // （`ProcessModel.cs:8` 那个属性一直在，全仓无一处给它赋值）⇒ 引擎那句判空守卫永远读到 null、
            // `wf_process_instance.expire_time` 在本栈**恒 NULL**——"形状是 A、链路断在解析这一跳"。
            // java 参考实现同病（批二 §3-4 的 go 腿普查查出，已随 jeeflow-java `d5d0395` 补上），
            // 故 §3-4 真正的整改面是**八栈**而不是案文写的六栈。
            // 取证格＝`InstanceExpireTime137Tests.ParserCarriesRootExpireTimeIntoProcessModel`
            // （摘掉本行 ⇒ 该类 9 格里 7 格红，红的全是"配了该有值"那几格；剩下 2 格是"该留 NULL"那两族，
            //  在断链状态下反而恒绿——这就是本案为什么必须有一枚解析层的格子）。
            ExpireTime = Str(root, "expireTime"),
        };
        if (root.TryGetValue("ext", out var extObj) && extObj is Dictionary<string, object?> extDict)
        {
            foreach (var kv in extDict) processModel.Ext[kv.Key] = kv.Value;
        }

        var nodes = root.TryGetValue("nodes", out var n) && n is List<object?> nl ? nl : null;
        var edges = root.TryGetValue("edges", out var e) && e is List<object?> el ? el : null;

        if (nodes == null || nodes.Count == 0 || edges == null || edges.Count == 0)
            return processModel;

        // 解析各节点（type 去掉 snaker: 前缀 → 分发）
        foreach (var nodeObj in nodes)
        {
            if (nodeObj is not Dictionary<string, object?> node) continue;
            var nodeModel = ParseNode(node, edges, context);
            if (nodeModel == null) continue;
            processModel.Nodes.Add(nodeModel);
            if (nodeModel is TaskModel taskModel) processModel.Tasks.Add(taskModel);
        }

        // 构造输入边、输出边的 source/target 引用
        foreach (var node in processModel.Nodes)
        {
            foreach (var transition in node.Outputs)
            {
                var to = transition.To;
                foreach (var node2 in processModel.Nodes)
                {
                    if (to != null && to.Equals(node2.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        node2.Inputs.Add(transition);
                        transition.Target = node2;
                    }
                }
            }
        }

        // 后加签两条解析期硬校验（规范 02 §4.3）——配了就直接报错，不做运行时降级：
        // 静默跑下去会让配置者以为开关生效，实际两档推进闸各裁各的。
        // 排在引用构造之后，因为"是不是首任务节点"要沿 start 的出边看（需要 target 已接好）。
        foreach (var task in processModel.Tasks)
        {
            if (!task.AllowAddSign) continue;
            if (task.PerformType == WfPerformType.Countersign)
                throw new JeeflowException(
                    string.Format(AddSignSupport.MsgCountersignNode, task.Name));
            if (FlowUtil.IsFirstTaskName(processModel, task.Name))
                throw new JeeflowException(
                    string.Format(AddSignSupport.MsgFirstTaskNode, task.Name));
        }

        // 已办撤回两条解析期硬校验（规范 02 §4.4，issues/246）：会签节点撤"谁的一票"语义不清；
        // 申请节点走实例撤回＋重新发起（既有通道），不需要同实例复活。位序照 java：后加签 → 已办撤回。
        foreach (var task in processModel.Tasks)
        {
            if (!task.AllowRecall) continue;
            if (task.PerformType == WfPerformType.Countersign)
                throw new JeeflowException(
                    string.Format(RecallSupport.MsgCountersignNode, task.Name));
            if (FlowUtil.IsFirstTaskName(processModel, task.Name))
                throw new JeeflowException(
                    string.Format(RecallSupport.MsgFirstTaskNode, task.Name));
        }

        // 动态会签三条解析期硬校验（规范 02 §4.4，issues/247）：与 allowAddSign 双开＝共用参数
        // tf_addSignOperators 的行为歧义；会签节点推进语义与征询挂起语义打架；申请节点不需要征询。
        foreach (var task in processModel.Tasks)
        {
            if (!task.DynamicCountersign) continue;
            if (task.AllowAddSign)
                throw new JeeflowException(
                    string.Format(CollectSupport.MsgMutexAddSign, task.Name));
            if (task.PerformType == WfPerformType.Countersign)
                throw new JeeflowException(
                    string.Format(CollectSupport.MsgCountersignNode, task.Name));
            if (FlowUtil.IsFirstTaskName(processModel, task.Name))
                throw new JeeflowException(
                    string.Format(CollectSupport.MsgApplyNode, task.Name));
        }

        return processModel;
    }

    private static NodeModel? ParseNode(
        Dictionary<string, object?> node, List<object?> edges, ServiceContext context)
    {
        var id = Str(node, "id");
        var rawType = Str(node, "type") ?? "";
        var type = rawType.Replace(NodeNamePrefix, "");
        var nodeModel = type switch
        {
            "start" => new StartModel(),
            "end" => new EndModel(),
            "task" => new TaskModel(),
            "decision" => new DecisionModel(),
            "fork" => new ForkModel(),
            "join" => new JoinModel(),
            "custom" => new CustomModel(),
            // 小写规范名（spec 02 的表立的就是它）＋ java 历史两档同值别名，一并接受（G4 义务 3）。
            // 只认大写时，照文档写小写的定义会在本栈被当未知档丢弃——java 3d1fc98 已补，这里是 c# 补票。
            "subprocess" or "wfSubProcess" or "subProcess" => new SubProcessModel(),
            // 未知类型：与 Java findByName==null 一样跳过（不进模型），但**必须先留一条可诊断记录**
            _ => (NodeModel?)null,
        };
        if (nodeModel == null)
        {
            // issues/141 G4 义务 2（spec 02「类型键的三条义务」第 2 条）补票：本栈此前是**无声**丢节点
            // ⇒ 一条被设计器写坏的定义在 c# 上跑起来"什么也没发生"，排查只能靠猜。
            // java（ModelParser.java:84-88）与 php（ModelParser.php:112-113）同批已有，这里是补齐第三角。
            // 文案三件齐：nodeId ＋ 实得类型串（含 snaker: 前缀原样）＋ 剥前缀后的查表键。
            context.LogWarning(
                "流程定义里的节点类型没有对应解析器，该节点及其出边将被跳过: "
                + $"nodeId={id}, type={rawType}, lookupKey={type}");
            return null;
        }

        // 基本属性
        nodeModel.Name = id;
        if (node.TryGetValue("text", out var textObj) && textObj is Dictionary<string, object?> text)
            nodeModel.DisplayName = Str(text, TextValueKey);

        var properties = node.TryGetValue("properties", out var p) && p is Dictionary<string, object?> pd
            ? pd
            : new Dictionary<string, object?>();

        // 布局属性
        var x = IntOf(node, "x");
        var y = IntOf(node, "y");
        var w = IntOf(properties, WidthKey);
        var h = IntOf(properties, HeightKey);
        nodeModel.Layout = $"{x},{y},{w},{h}";
        nodeModel.PreInterceptors = Str(properties, PreInterceptorsKey);
        nodeModel.PostInterceptors = Str(properties, PostInterceptorsKey);

        // 输出边
        foreach (var edgeObj in edges)
        {
            if (edgeObj is not Dictionary<string, object?> edge) continue;
            if (!string.Equals(Str(edge, "sourceNodeId"), id, StringComparison.Ordinal)) continue;
            var tm = new TransitionModel
            {
                Name = Str(edge, "id"),
                To = Str(edge, "targetNodeId"),
                Source = nodeModel,
            };
            if (edge.TryGetValue("properties", out var ep) && ep is Dictionary<string, object?> edgeProps)
                tm.Expr = Str(edgeProps, ExprKey);
            if (edge.TryGetValue("pointsList", out var pl) && pl is List<object?> points && points.Count > 0)
            {
                var parts = new List<string>();
                foreach (var pt in points)
                    if (pt is Dictionary<string, object?> point)
                        parts.Add($"{IntOf(point, "x")},{IntOf(point, "y")}");
                tm.G = string.Join(";", parts);
            }
            else if (edge.TryGetValue("startPoint", out var sp) && sp is Dictionary<string, object?> startPoint
                     && edge.TryGetValue("endPoint", out var ep2) && ep2 is Dictionary<string, object?> endPoint)
            {
                tm.G = $"{IntOf(startPoint, "x")},{IntOf(startPoint, "y")};{IntOf(endPoint, "x")},{IntOf(endPoint, "y")}";
            }
            nodeModel.Outputs.Add(tm);
        }

        // 类型特定属性
        switch (nodeModel)
        {
            case TaskModel task:
                task.Form = Str(properties, FormKey);
                task.Assignee = Str(properties, AssigneeKey);
                task.AssignmentHandler = Str(properties, AssignmentHandleKey);
                task.TaskType = Enums.TaskTypeCodeOf(Obj(properties, TaskTypeKey));
                // 节点级协办禁配（规范 02 §4.4，issues/252）：上面那张容错表把 1／"1"／
                // "Secondary"（忽略大小写）／"协办" 都折成 Secondary(1)，凡折到这一档一律
                // **解析期报错**，不做运行时降级——snaker 原义下协办节点办结不驱动且跳转同闸，
                // 配了就是"流程悬挂"陷阱；协办档今后只由运行期 processTask/aidant 派生（issues/253）。
                // 判据挂在 codeOf 的**返回值**上（不另写一份别名清单），容错表将来加条目也自动覆盖。
                // 其余不可识别值（"Aidant" 等）维持既有静默回落 Major，不扩成 fail-fast（issues/245）。
                // RECORD(2) 与 custom 记录行不受影响（本刀只在 TaskModel 这一支）。
                if (task.TaskType == WfTaskType.Secondary)
                    throw new JeeflowException(
                        string.Format(Enums.MsgTaskTypeAssistForbidden, task.Name));
                task.PerformType = Enums.PerformTypeCodeOf(Obj(properties, PerformTypeKey));
                task.ReminderTime = Str(properties, ReminderTimeKey);
                task.ReminderRepeat = Str(properties, ReminderRepeatKey);
                task.ExpireTime = Str(properties, ExpireTimeKey);
                task.AutoExecute = Str(properties, AuthExecuteKey);
                task.Callback = Str(properties, CallbackKey);
                task.CandidateHandler = Str(properties, CandidateHandlerKey);
                task.CountersignType = Enums.CountersignTypeCodeOf(Str(properties, CountersignTypeKey));
                task.CountersignCompletionCondition = Str(properties, CountersignCompletionConditionKey);
                // 退回发起人后的重提方式：缺省 NORMAL，非法值在解析期报配置错误（不静默当缺省）
                task.ReapplyMode = ReapplySupport.ParseMode(
                    Obj(properties, ReapplyModeKey), task.Name);
                // 后加签两开关（规范 02 §4.3）：缺省关／0＝不限，非法值解析期报配置错误，不得静默当缺省。
                // 声明成 TaskModel 字段后，下面"非模型字段的键镜像进 ext"那条腿不再收它们（双源就此断掉）。
                task.AllowAddSign = AddSignSupport.ParseAllow(
                    Obj(properties, AllowAddSignKey), task.Name, AllowAddSignKey);
                // 已办撤回开关（规范 02 §4.4，issues/246）：同尺解析，非法值解析期报配置错误
                task.AllowRecall = AddSignSupport.ParseAllow(
                    Obj(properties, AllowRecallKey), task.Name, AllowRecallKey);
                // 动态会签（征询模式）开关（规范 02 §4.4，issues/247）：同尺解析
                task.DynamicCountersign = AddSignSupport.ParseAllow(
                    Obj(properties, DynamicCountersignKey), task.Name, DynamicCountersignKey);
                task.AddSignMaxRounds = AddSignSupport.ParseMaxRounds(
                    Obj(properties, AddSignMaxRoundsKey), task.Name);
                // 候选人四源保留原始对象图：字符串由 handler 拆逗号，数组／集合不二次拆。
                if (properties.TryGetValue(CandidateUsersKey, out var candidateUsers))
                    task.Ext[CandidateUsersKey] = candidateUsers;
                if (properties.TryGetValue(CandidateGroupsKey, out var candidateGroups))
                    task.Ext[CandidateGroupsKey] = candidateGroups;
                if (properties.TryGetValue(CandidatePostsKey, out var candidatePosts))
                    task.Ext[CandidatePostsKey] = candidatePosts;
                if (properties.TryGetValue(CandidateDeptIdsKey, out var candidateDeptIds))
                    task.Ext[CandidateDeptIdsKey] = candidateDeptIds;
                // field 扩展（字段权限/会签属性优先从 ext 取）
                if (properties.TryGetValue(ExtFieldKey, out var fieldObj))
                {
                    if (fieldObj is Dictionary<string, object?> field)
                    {
                        foreach (var kv in field) task.Ext[kv.Key] = kv.Value;
                        if (field.TryGetValue(CandidateHandlerKey, out var ch) && ch != null)
                            task.CandidateHandler = ch.ToString();
                        if (field.TryGetValue(CountersignTypeKey, out var cst) && cst != null)
                            task.CountersignType = Enums.CountersignTypeCodeOf(cst);
                        if (field.TryGetValue(CountersignCompletionConditionKey, out var csc) && csc != null)
                            task.CountersignCompletionCondition = csc.ToString();
                    }
                }
                // 其余 properties（非 TaskModel 字段）进 ext
                foreach (var key in properties.Keys)
                {
                    if (!TaskModelPropertyKeys.Contains(key)) task.Ext[key] = Obj(properties, key);
                }
                break;
            case DecisionModel decision:
                decision.Expr = Str(properties, ExprKey);
                decision.HandleClass = Str(properties, HandleClassKey);
                break;
            case CustomModel custom:
                custom.Clazz = Str(properties, ClassKey);
                custom.MethodName = Str(properties, MethodNameKey);
                custom.Args = Str(properties, ArgsKey);
                custom.Var = Str(properties, ReturnValKey) ?? FlowConst.CustomReturnVal;
                break;
            case SubProcessModel sub:
                // issues/257 裁决 A：定义查找键固定 processName → properties.name → 节点 id。
                // form 仅保留给调用方，不参与查找；subProcessName 不是新契约键。
                sub.ProcessName = Str(properties, ProcessNameKey);
                if (string.IsNullOrWhiteSpace(sub.ProcessName)) sub.ProcessName = Str(properties, FlowConst.ProcessNameKey);
                if (string.IsNullOrWhiteSpace(sub.ProcessName)) sub.ProcessName = sub.Name;
                sub.Form = Str(properties, FormKey);
                if (properties.TryGetValue(VersionKey, out var versionValue) && versionValue != null
                    && !string.IsNullOrWhiteSpace(versionValue.ToString()))
                    sub.Version = IntOf(properties, VersionKey);
                else
                    sub.Version = null;
                break;
        }
        return nodeModel;
    }

    /// <summary>TaskModel 具名属性键（其余 properties 进 ext——issues/231 R63 补 width/height/pre/postInterceptors 四枚：已解析进模型，不得再镜像进 ext）。</summary>
    private static readonly HashSet<string> TaskModelPropertyKeys = new()
    {
        FormKey, AssigneeKey, AssignmentHandleKey, TaskTypeKey, PerformTypeKey,
        ReminderTimeKey, ReminderRepeatKey, ExpireTimeKey, AuthExecuteKey, CallbackKey,
        CandidateHandlerKey, CandidateUsersKey, CandidateGroupsKey,
        CandidatePostsKey, CandidateDeptIdsKey,
        CountersignTypeKey, CountersignCompletionConditionKey, ExtFieldKey,
        WidthKey, HeightKey, PreInterceptorsKey, PostInterceptorsKey,
        ReapplyModeKey, AllowAddSignKey, AddSignMaxRoundsKey,
        AllowRecallKey, DynamicCountersignKey,
    };

    private static string? Str(Dictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) ? v?.ToString() : null;

    private static object? Obj(Dictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) ? v : null;

    private static int IntOf(Dictionary<string, object?> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v == null) return 0;
        if (v is int i) return i;
        if (v is long l) return (int)l;
        if (v is double db) return (int)db;
        return int.TryParse(v.ToString(), out var parsed) ? parsed : 0;
    }
}
