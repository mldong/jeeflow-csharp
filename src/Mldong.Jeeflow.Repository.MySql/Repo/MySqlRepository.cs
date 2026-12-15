using System.Data;
using System.Text;
using Mldong.Jeeflow.Core;
using MySqlConnector;

namespace Mldong.Jeeflow.Repository.MySql;

/// <summary>
/// MySQL 聚合仓储（对齐 jeeflow-repository-jdbc JdbcProcessRepository 的 SQL 与行为，全 async）。
/// 连接即取即用（autocommit，联邦现状）；ITransactionTemplate 注入时走环境连接（AsyncLocal）
/// ——同事务内所有仓储方法共用同一连接（spec/05）。
/// NULL 读侧显式 DBNull 处理（T10/C21）；LIMIT/OFFSET 内联非负整数（C21）。
/// </summary>
public class MySqlRepository : IProcessRepository, IInstanceLockRepository
{
    private readonly MySqlConnectionFactory _factory;
    private ServiceContext? _ctx;
    internal readonly AsyncLocal<MySqlConnection?> AmbientConn = new();

    /// <summary>环境事务（ITransactionTemplate 注入时设置；命令必须绑定活动事务——MySqlConnector 强制）。</summary>
    internal readonly AsyncLocal<MySqlTransaction?> AmbientTx = new();

    private MySqlCommand NewCmd(string sql, MySqlConnection conn)
    {
        var cmd = new MySqlCommand(sql, conn);
        var tx = AmbientTx.Value;
        if (tx != null) cmd.Transaction = tx;
        return cmd;
    }

    public MySqlRepository(MySqlConnectionFactory factory, ServiceContext? ctx = null)
    {
        _factory = factory;
        _ctx = ctx;
    }

    /// <summary>两阶段接线：ServiceContext 构造后回填（打破 ctx↔repo 循环）。</summary>
    public void Configure(ServiceContext ctx) => _ctx = ctx;

    /// <summary>当前 async 作用域的动作事务载体（audit8 R9 C99 ⑥）：集成层持久写腿接线用
    /// （writer.AmbientTxProvider ← 本属性，借连接不释放）；无事务时 null＝写入自开连接逐句自动提交。</summary>
    public (System.Data.Common.DbConnection Connection, System.Data.Common.DbTransaction? Transaction)? CurrentAmbientTx
    {
        get
        {
            var conn = AmbientConn.Value;
            if (conn == null) return null;
            return (conn, AmbientTx.Value);
        }
    }

    // ── JSON（引擎 SPI 收口；仓储侧默认内置 provider）──
    private IJsonProvider Json => _ctx?.JsonProvider ?? DefaultJsonProvider.Instance;

    private IClock Clock => _ctx?.ClockOrDefault ?? SystemClock.Instance;

    private IIdGenerator IdGen => _ctx?.IdGeneratorOrDefault ?? new AtomicIdGenerator(0L);

    // ═══ 连接租用 ═══

    private async Task<ConnLease> RentAsync(CancellationToken ct = default)
    {
        var ambient = AmbientConn.Value;
        if (ambient != null) return new ConnLease(ambient, owned: false);
        var conn = await _factory.OpenAsync(ct);
        return new ConnLease(conn, owned: true);
    }

    internal sealed class ConnLease : IAsyncDisposable
    {
        public MySqlConnection Conn { get; }
        private readonly bool _owned;

        public ConnLease(MySqlConnection conn, bool owned)
        {
            Conn = conn;
            _owned = owned;
        }

        public async ValueTask DisposeAsync()
        {
            if (_owned) await Conn.DisposeAsync();
        }
    }

    private async Task<int> ExecAsync(MySqlConnection conn, string sql, Action<MySqlCommand>? bind)
    {
        await using var cmd = NewCmd(sql, conn);
        bind?.Invoke(cmd);
        return await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(MySqlConnection conn, string sql, Action<MySqlCommand>? bind)
    {
        await using var cmd = NewCmd(sql, conn);
        bind?.Invoke(cmd);
        var r = await cmd.ExecuteScalarAsync();
        return r is DBNull ? null : r;
    }

    // ═══ 流程定义 ═══

    public virtual async Task<ProcessDefine?> FindDefineByIdAsync(long? defineId)
    {
        if (defineId == null) return null;
        await using var lease = await RentAsync();
        const string sql = "SELECT id, name, display_name, type, state, content, version, " +
                           "create_time, create_user, update_time, update_user FROM wf_process_define WHERE id = ?";
        await using var cmd = NewCmd(sql, lease.Conn);
        cmd.Parameters.Add(new MySqlParameter { Value = defineId.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        if (!await rs.ReadAsync()) return null;
        return MapDefine(rs);
    }

    public virtual async Task<ProcessDefine?> FindDefineByNameAndVersionAsync(string? processName, int? version)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        await using var lease = await RentAsync();
        const string sql = "SELECT id, name, display_name, type, state, content, version, " +
                           "create_time, create_user, update_time, update_user FROM wf_process_define " +
                           "WHERE name = ? AND (? IS NULL OR version = ?) ORDER BY version DESC, id DESC LIMIT 1";
        await using var cmd = NewCmd(sql, lease.Conn);
        cmd.Parameters.Add(new MySqlParameter { Value = processName });
        cmd.Parameters.Add(new MySqlParameter { Value = version.HasValue ? version.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = version.HasValue ? version.Value : DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        return await rs.ReadAsync() ? MapDefine(rs) : null;
    }

    private static ProcessDefine MapDefine(IDataRecord rs) => new()
    {
        Id = GetLong(rs, "id"),
        Name = GetStr(rs, "name"),
        DisplayName = GetStr(rs, "display_name"),
        Type = GetStr(rs, "type"),
        State = GetInt(rs, "state"),
        Content = GetBytes(rs, "content"),
        Version = GetInt(rs, "version"),
        CreateTime = GetDateTime(rs, "create_time"),
        CreateUser = GetStr(rs, "create_user"),
        UpdateTime = GetDateTime(rs, "update_time"),
        UpdateUser = GetStr(rs, "update_user"),
    };

    public virtual async Task SaveDefineAsync(ProcessDefine define)
    {
        if (define.Id == null) define.Id = IdGen.NextId();
        await using var lease = await RentAsync();
        const string sql = "INSERT INTO wf_process_define " +
                           "(id, name, display_name, type, state, content, version, create_time, create_user, update_time, update_user) " +
                           "VALUES (?,?,?,?,?,?,?,?,?,?,?)";
        await ExecAsync(lease.Conn, sql, cmd =>
        {
            cmd.Parameters.Add(new MySqlParameter { Value = define.Id!.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = define.Name ?? "" });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.DisplayName ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.Type ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = define.State ?? 1 });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.Content ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = define.Version ?? 1 });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(define.CreateTime ?? Clock.Now) });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.CreateUser ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(define.UpdateTime ?? Clock.Now) });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.UpdateUser ?? DBNull.Value });
        });
    }

    public virtual async Task UpdateDefineAsync(ProcessDefine define)
    {
        if (define.Id == null) return;
        await using var lease = await RentAsync();
        // 替换语义 version 不递增（issues/59 designRedeploy；version 列 NOT NULL 兜底 1）
        const string sql = "UPDATE wf_process_define SET name=?, display_name=?, type=?, state=?, content=?, " +
                           "version=?, update_time=?, update_user=? WHERE id=?";
        await ExecAsync(lease.Conn, sql, cmd =>
        {
            cmd.Parameters.Add(new MySqlParameter { Value = define.Name ?? "" });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.DisplayName ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.Type ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = define.State ?? 1 });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.Content ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = define.Version ?? 1 });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(Clock.Now) });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)define.UpdateUser ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = define.Id!.Value });
        });
    }

    public virtual async Task UpdateDefineStateAsync(long defineId, int state)
    {
        await using var lease = await RentAsync();
        await ExecAsync(lease.Conn,
            "UPDATE wf_process_define SET state=?, update_time=? WHERE id=?",
            cmd =>
            {
                cmd.Parameters.Add(new MySqlParameter { Value = state });
                cmd.Parameters.Add(new MySqlParameter { Value = ToDb(Clock.Now) });
                cmd.Parameters.Add(new MySqlParameter { Value = defineId });
            });
    }

    public virtual async Task RemoveDefineAsync(long defineId)
    {
        await using var lease = await RentAsync();
        await ExecAsync(lease.Conn, "DELETE FROM wf_process_define WHERE id=?",
            cmd => cmd.Parameters.Add(new MySqlParameter { Value = defineId }));
    }

    public virtual async Task<bool> HasInstancesByDefineIdAsync(long defineId)
    {
        await using var lease = await RentAsync();
        var r = await ScalarAsync(lease.Conn, "SELECT COUNT(*) FROM wf_process_instance WHERE process_define_id=?",
            cmd => cmd.Parameters.Add(new MySqlParameter { Value = defineId }));
        return Convert.ToInt64(r ?? 0) > 0;
    }

    // ═══ 流程实例 ═══

    public virtual async Task<ProcessInstance?> FindInstanceByIdAsync(long? instanceId)
    {
        if (instanceId == null) return null;
        await using var lease = await RentAsync();
        const string sql = "SELECT id, parent_id, process_define_id, state, parent_node_name, business_no, " +
                           "operator, expire_time, variable, create_time, create_user, update_time, update_user " +
                           "FROM wf_process_instance WHERE id = ?";
        await using var cmd = NewCmd(sql, lease.Conn);
        cmd.Parameters.Add(new MySqlParameter { Value = instanceId.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        if (!await rs.ReadAsync()) return null;
        var inst = MapInstance(rs);
        await rs.DisposeAsync();
        // issues/89 聚合水合：加载关联任务（ORDER BY create_time ASC，与 JDBC 同）
        inst.Tasks = await FindTasksInternalAsync(lease.Conn, instanceId.Value, null, null);
        return inst;
    }

    public virtual async Task SaveInstanceAsync(ProcessInstance instance)
    {
        if (instance.InstanceId == null) instance.InstanceId = IdGen.NextId();
        await using var lease = await RentAsync();
        const string sql = "INSERT INTO wf_process_instance " +
                           "(id, parent_id, process_define_id, state, parent_node_name, business_no, operator, " +
                           "expire_time, variable, create_time, create_user, update_time, update_user) " +
                           "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)";
        await ExecAsync(lease.Conn, sql, cmd => BindInstance(cmd, instance));
    }

    public virtual async Task UpdateInstanceAsync(ProcessInstance instance)
    {
        if (instance.InstanceId == null) return;
        await using var lease = await RentAsync();
        var conn = lease.Conn;
        const string sql = "UPDATE wf_process_instance SET state=?, parent_node_name=?, expire_time=?, " +
                           "variable=?, update_time=?, update_user=? WHERE id=?";
        await ExecAsync(conn, sql, cmd =>
        {
            cmd.Parameters.Add(new MySqlParameter { Value = instance.State ?? 10 });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.ParentNodeName ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(instance.ExpireTime) });
            cmd.Parameters.Add(new MySqlParameter { Value = ToJson(instance.Variables) });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(Clock.Now) });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.UpdateUser ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = instance.InstanceId.Value });
        });
        // v1.0.1：级联持久化聚合内任务状态（同连接保证一致）
        if (instance.Tasks != null)
        {
            foreach (var task in instance.Tasks)
            {
                if (task.TaskId != null) await UpdateTaskWithConnAsync(conn, task);
            }
        }
    }

    // ═══ 流程任务 ═══

    public virtual async Task<ProcessTask?> FindTaskByIdAsync(long? taskId)
    {
        if (taskId == null) return null;
        await using var lease = await RentAsync();
        const string sql = "SELECT * FROM wf_process_task WHERE id = ?";
        await using var cmd = NewCmd(sql, lease.Conn);
        cmd.Parameters.Add(new MySqlParameter { Value = taskId.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        if (!await rs.ReadAsync()) return null;
        var task = MapTask(rs);
        await rs.DisposeAsync();
        task.ActorIds = await FindTaskActorsInternalAsync(lease.Conn, taskId.Value);
        return task;
    }

    /// <summary>实例级事务排他（spec 04 · 并发保护）：实例行 SELECT … FOR UPDATE，
    /// 锁随最外层事务提交/回滚释放；行不存在不新造失败面。</summary>
    public async Task LockInstanceAsync(long instanceId)
    {
        await using var lease = await RentAsync();
        const string sql = "SELECT id FROM wf_process_instance WHERE id = ? FOR UPDATE";
        await using var cmd = NewCmd(sql, lease.Conn);
        cmd.Parameters.Add(new MySqlParameter { Value = instanceId });
        await cmd.ExecuteScalarAsync();
    }

    public virtual async Task SaveTaskAsync(ProcessTask task)
    {
        if (task.TaskId == null) task.TaskId = IdGen.NextId();
        await using var lease = await RentAsync();
        const string sql = "INSERT INTO wf_process_task " +
                           "(id, process_instance_id, task_name, display_name, task_type, perform_type, task_state, " +
                           "operator, finish_time, expire_time, form_key, task_parent_id, variable, " +
                           "create_time, create_user, update_time, update_user) " +
                           "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        await ExecAsync(lease.Conn, sql, cmd =>
        {
            BindTask(cmd, task);
        });
        // 同步参与人（全量覆盖语义）
        await SaveTaskActorsAsync(lease.Conn, task.TaskId.Value, task.ActorIds, task.CreateUser);
    }

    public virtual async Task UpdateTaskAsync(ProcessTask task)
    {
        if (task.TaskId == null) return;
        await using var lease = await RentAsync();
        await UpdateTaskWithConnAsync(lease.Conn, task);
    }

    private async Task UpdateTaskWithConnAsync(MySqlConnection conn, ProcessTask task)
    {
        if (task.TaskId == null) return;
        const string sql = "UPDATE wf_process_task SET task_state=?, operator=?, finish_time=?, expire_time=?, " +
                           "variable=?, update_time=?, update_user=? WHERE id=?";
        await ExecAsync(conn, sql, cmd =>
        {
            cmd.Parameters.Add(new MySqlParameter { Value = task.TaskState ?? 10 });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.ActorId ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(task.FinishTime) });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(task.ExpireTime) });
            cmd.Parameters.Add(new MySqlParameter { Value = ToJson(task.Variables) });
            cmd.Parameters.Add(new MySqlParameter { Value = ToDb(Clock.Now) });
            cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.UpdateUser ?? DBNull.Value });
            cmd.Parameters.Add(new MySqlParameter { Value = task.TaskId.Value });
        });
        await SaveTaskActorsAsync(conn, task.TaskId.Value, task.ActorIds, task.UpdateUser);
    }

    public virtual async Task<List<ProcessTask>> FindDoingTasksAsync(long instanceId, string[]? taskNames) =>
        await QueryInstanceTasksAsync(instanceId, (int)WfTaskState.Doing, taskNames);

    public virtual async Task<List<ProcessTask>> FindDoneTasksAsync(long instanceId, string[]? taskNames) =>
        await QueryInstanceTasksAsync(instanceId, null, taskNames, doneOnly: true);

    public virtual async Task<List<ProcessTask>> FindHistoryTasksAsync(long instanceId) =>
        await QueryInstanceTasksAsync(instanceId, null, null);

    private async Task<List<ProcessTask>> QueryInstanceTasksAsync(
        long instanceId, int? state, string[]? taskNames, bool doneOnly = false)
    {
        await using var lease = await RentAsync();
        var tasks = await FindTasksInternalAsync(lease.Conn, instanceId, state, taskNames, doneOnly);
        return tasks;
    }

    private async Task<List<ProcessTask>> FindTasksInternalAsync(
        MySqlConnection conn, long instanceId, int? state, string[]? taskNames, bool doneOnly = false)
    {
        var sql = new StringBuilder("SELECT * FROM wf_process_task WHERE process_instance_id = ?");
        var bind = new List<object?> { instanceId };
        if (state != null)
        {
            sql.Append(" AND task_state = ?");
            bind.Add(state.Value);
        }
        if (doneOnly)
        {
            sql.Append(" AND task_state <> 10");
        }
        if (taskNames is { Length: > 0 })
        {
            sql.Append(" AND task_name IN (");
            for (var i = 0; i < taskNames.Length; i++) sql.Append(i == 0 ? "?" : ",?");
            sql.Append(')');
            bind.AddRange(taskNames);
        }
        sql.Append(" ORDER BY create_time ASC");
        var tasks = new List<ProcessTask>();
        await using var cmd = NewCmd(sql.ToString(), conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync()) tasks.Add(MapTask(rs));
        await rs.DisposeAsync();
        foreach (var t in tasks)
        {
            if (t.TaskId != null) t.ActorIds = await FindTaskActorsInternalAsync(conn, t.TaskId.Value);
        }
        return tasks;
    }

    // ═══ 抄送 ═══

    public virtual async Task CreateCcInstanceAsync(long instanceId, string creator, params string[] actorIds)
    {
        await using var lease = await RentAsync();
        const string sql = "INSERT INTO wf_process_cc_instance " +
                           "(id, process_instance_id, actor_id, state, create_time, create_user, update_time, update_user) " +
                           "VALUES (?,?,?,0,?,?,?,?)";
        // issues/141 G2 写侧判重＝幂等空操作（spec 06 §4）：同一 (实例, 被抄送人) 已有 cc 行时
        // 直接跳过——不新增行、不重置未读（state 保持原值）、不更新原行时间（不碰 UPDATE，
        // create_time/update_time 逐字不变）。判重放在写侧而不是查询侧：查询保持现状不引入
        // DISTINCT（owner 2026-09-29 拍），历史重复行也不清理。
        var existing = await FindCcActorIdsInternalAsync(lease.Conn, instanceId);
        var now = ToDb(Clock.Now);
        // issues/141 G10「空不创建行」（spec 06 §2.10）写侧兜底：与内存仓同一条判据（共用
        // PageQuery.NormalizeActors）——空串/纯空白/null 一律丢弃，落库值取 trim 后的串。
        // 绕过引擎漏斗／门面直连仓储的调用方也建不出 actor_id='' 的行，且 " 123 " 与 "123"
        // 判为同一人（与上面的写侧判重同一条尺子；旧形状实测 actorIds={"","   ",null,"8801"}
        // 真落 3 行，其中两行的 actor_id 是 '' 与 '   '）。
        foreach (var actorId in PageQuery.NormalizeActors(actorIds))
        {
            if (existing.Contains(actorId)) continue;
            var id = IdGen.NextId();
            await ExecAsync(lease.Conn, sql, cmd =>
            {
                cmd.Parameters.Add(new MySqlParameter { Value = id });
                cmd.Parameters.Add(new MySqlParameter { Value = instanceId });
                cmd.Parameters.Add(new MySqlParameter { Value = actorId });
                cmd.Parameters.Add(new MySqlParameter { Value = now });
                cmd.Parameters.Add(new MySqlParameter { Value = creator });
                cmd.Parameters.Add(new MySqlParameter { Value = now });
                cmd.Parameters.Add(new MySqlParameter { Value = creator });
            });
            // 同一次调用内的重复也算“已存在”，只落一行
            existing.Add(actorId);
        }
    }

    /// <summary>
    /// issues/141 G2：某实例已有的 cc 行 actor id（写侧判重的读侧，SQL 仓读真实行，不靠内存猜测）。
    /// 返回<b>可修改</b>的 List——<see cref="CreateCcInstanceAsync"/> 要在插入过程中往里追加。
    /// </summary>
    public virtual async Task<List<string>> FindCcActorIdsAsync(long instanceId)
    {
        await using var lease = await RentAsync();
        return await FindCcActorIdsInternalAsync(lease.Conn, instanceId);
    }

    private async Task<List<string>> FindCcActorIdsInternalAsync(MySqlConnection conn, long instanceId)
    {
        const string sql = "SELECT actor_id FROM wf_process_cc_instance WHERE process_instance_id = ? ORDER BY id ASC";
        var actorIds = new List<string>();
        await using var cmd = NewCmd(sql, conn);
        cmd.Parameters.Add(new MySqlParameter { Value = instanceId });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            var s = GetStr(rs, "actor_id");
            if (s != null) actorIds.Add(s);
        }
        return actorIds;
    }

    public virtual async Task UpdateCcStatusAsync(long instanceId, string actorId)
    {
        await using var lease = await RentAsync();
        await ExecAsync(lease.Conn,
            "UPDATE wf_process_cc_instance SET state=1, update_time=? WHERE process_instance_id=? AND actor_id=?",
            cmd =>
            {
                cmd.Parameters.Add(new MySqlParameter { Value = ToDb(Clock.Now) });
                cmd.Parameters.Add(new MySqlParameter { Value = instanceId });
                cmd.Parameters.Add(new MySqlParameter { Value = actorId });
            });
    }

    // ═══ 参与人 ═══

    public virtual async Task<List<string>> FindTaskActorsAsync(long taskId)
    {
        await using var lease = await RentAsync();
        return await FindTaskActorsInternalAsync(lease.Conn, taskId);
    }

    private async Task<List<string>> FindTaskActorsInternalAsync(MySqlConnection conn, long taskId)
    {
        const string sql = "SELECT actor_id FROM wf_process_task_actor WHERE process_task_id = ? ORDER BY id ASC";
        var actors = new List<string>();
        await using var cmd = NewCmd(sql, conn);
        cmd.Parameters.Add(new MySqlParameter { Value = taskId });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            var s = GetStr(rs, "actor_id");
            if (s != null) actors.Add(s);
        }
        return actors;
    }

    /// <summary>
    /// 参与者追加（去重追加语义，对齐 JDBC addTaskActor：existing 差集插入）。
    /// <para><b>issues/142 B 批 · spec 06 §2.11「两仓 addTaskActor 写侧兜底」</b>：入参先过归属值
    /// 判据单点 <c>PageQuery.NormalizeActors</c>（与内存仓、cc 侧、
    /// 门面腿同一枚尺子）——空串/纯空白/null 丢弃、<b>落库值取 trim 后的串</b>，
    /// 绕过门面/引擎直连仓储的调用方也灌不进空归属值，<c>" 123 "</c> 与 <c>"123"</c> 判为同一个人。
    /// 历史脏行（<c>actor_id=''</c>／带空格）不清理（owner 拍：判重在写侧、查询侧不引入 DISTINCT）。</para>
    /// <para><b>主键另判一档</b>（§2.11）：<c>taskId</c> 缺失/非正数响亮报错，不得拿 <c>0</c> 当 id
    /// 往 <c>wf_process_task_actor</c> 钉孤儿行。与内存仓同一条判据、同一个答案。</para>
    /// </summary>
    public virtual async Task AddTaskActorAsync(long taskId, List<string> actors)
    {
        FlowUtil.RequireTaskId(taskId);
        await using var lease = await RentAsync();
        // 去重追加（对齐 JDBC addTaskActor：existing 差集插入）
        var existing = await FindTaskActorsInternalAsync(lease.Conn, taskId);
        var toAdd = PageQuery.NormalizeActors(actors).Where(a => !existing.Contains(a)).ToList();
        await InsertTaskActorsAsync(lease.Conn, taskId, toAdd, null);
    }

    /// <summary>
    /// 参与者删除（issues/137 §3-6 · spec 06 §processTask/removeTaskActor 语义 6「原值 ∪ trim 值」两形并集；
    /// <b>与写侧 <see cref="AddTaskActorAsync"/> 的"只取 trim 形"不同，别照抄</b>）：
    /// 删除列表先过删除腿单点 <see cref="PageQuery.ActorDeleteForms"/>（与内存仓同一枚）——空值一律丢弃、
    /// 非空值同时以「原值」与「trim 值」两形进 <c>IN</c>（<c>IN</c> 占位符数量按并集条数算）。
    /// <para>为什么不能只取一头（各有一种假成功）：① 只取 <b>trim 形</b>（本腿 1.8.36 之前的旧形状）
    /// ⇒ 门面按语义 6 交出的历史脏行原值 <c>" 9101 "</c> 被削成 <c>9101</c>，真库（MySQL NO PAD 排序规则）下
    /// 那一行删不掉而门面报成功（被摘的人待办还在）；② 只取 <b>原值形</b> ⇒ 第三方绕过门面直连仓储传
    /// <c>" 8601 "</c> 时删不掉写侧归一后落库的规范行 <c>8601</c>（issues/142 §9.2 那一路，仍要对）。
    /// 两形并集同时满足两侧：脏行按原值命中、规范行按 trim 形命中。</para>
    /// <para>并集为空 ⇒ <b>一条 DELETE 都不发</b>（早退）——空串入参会批量误删历史 <c>actor_id=''</c> 脏行
    /// （issues/129 那族的删除位对偶）。与内存仓同一条判据、同一个答案（issues/117 场景 27 那把尺子）。</para>
    /// </summary>
    public virtual async Task RemoveTaskActorAsync(long taskId, List<string> actors)
    {
        var forms = PageQuery.ActorDeleteForms(actors);
        if (forms.Count == 0) return;   // 并集为空 ⇒ 一条 DELETE 都不发（早退）
        await using var lease = await RentAsync();
        var inList = string.Join(",", forms.Select((_, i) => $"@a{i}"));
        await ExecAsync(lease.Conn,
            $"DELETE FROM wf_process_task_actor WHERE process_task_id = ? AND actor_id IN ({inList})",
            cmd =>
            {
                cmd.Parameters.Add(new MySqlParameter { Value = taskId });
                for (var i = 0; i < forms.Count; i++)
                    cmd.Parameters.Add(new MySqlParameter($"@a{i}", forms[i]));
            });
    }

    /// <summary>全量覆盖语义（saveTask/updateTask 同步"任务聚合副本"的参与者）。</summary>
    private async Task SaveTaskActorsAsync(MySqlConnection conn, long taskId, List<string>? actors, string? createUser)
    {
        if (actors == null || actors.Count == 0) return;
        // issues/262：不在二级索引 idx_process_task_actor_ptid 上无条件 DELETE（MySQL RR 下
        // 零匹配也留 gap 锁，雪花号让并发新建的 task_id 全落同一最右 gap，与 INSERT 的
        // insert intention 互等成 1213 死锁）。先一致性读主键：无行就不发 DELETE，有行按主键
        // id IN (...) 删（唯一索引等值不留 gap）；SELECT 不加锁。
        var existingIds = new List<long>();
        await using (var scmd = NewCmd("SELECT id FROM wf_process_task_actor WHERE process_task_id = ?", conn))
        {
            scmd.Parameters.Add(new MySqlParameter { Value = taskId });
            await using var srs = await scmd.ExecuteReaderAsync();
            while (await srs.ReadAsync()) existingIds.Add(srs.GetInt64(0));
        }
        if (existingIds.Count > 0)
        {
            var inList = new StringBuilder();
            for (var i = 0; i < existingIds.Count; i++)
            {
                if (i > 0) inList.Append(',');
                inList.Append("@k").Append(i);
            }
            await ExecAsync(conn, $"DELETE FROM wf_process_task_actor WHERE id IN ({inList})", cmd =>
            {
                for (var i = 0; i < existingIds.Count; i++)
                    cmd.Parameters.Add(new MySqlParameter($"@k{i}", existingIds[i]));
            });
        }
        await InsertTaskActorsAsync(conn, taskId, actors, createUser);
    }

    private async Task InsertTaskActorsAsync(MySqlConnection conn, long taskId, List<string>? actors, string? createUser)
    {
        if (actors == null || actors.Count == 0) return;
        const string sql = "INSERT INTO wf_process_task_actor (id, process_task_id, actor_id, create_time, create_user) VALUES (?,?,?,?,?)";
        foreach (var actorId in actors)
        {
            var id = IdGen.NextId();
            var now = ToDb(Clock.Now);
            await ExecAsync(conn, sql, cmd =>
            {
                cmd.Parameters.Add(new MySqlParameter { Value = id });
                cmd.Parameters.Add(new MySqlParameter { Value = taskId });
                cmd.Parameters.Add(new MySqlParameter { Value = actorId });
                cmd.Parameters.Add(new MySqlParameter { Value = now });
                cmd.Parameters.Add(new MySqlParameter { Value = (object?)createUser ?? DBNull.Value });
            });
        }
    }

    // ═══ 前端分页查询（五键 + 白名单 + 内联 LIMIT/OFFSET）═══

    public virtual Task<PageResult<IProcessRepository.TaskRow>> PageTodoTasksAsync(PageQuery query) =>
        PageTasksAsync(query, done: false);

    public virtual Task<PageResult<IProcessRepository.TaskRow>> PageDoneTasksAsync(PageQuery query) =>
        PageTasksAsync(query, done: true);

    public virtual Task<PageResult<IProcessRepository.InstanceRow>> PageInstancesAsync(PageQuery query) =>
        PageInstancesAsync(query, cc: false);

    public virtual Task<PageResult<IProcessRepository.InstanceRow>> PageCcInstancesAsync(PageQuery query)
    {
        // issues/141 G1 归属条件必填（spec 06 §2.5「抄送分页同一条尺子」）：cc.actor_id 缺失或为空值
        // ⇒ 空页。旧形状是 LEFT JOIN wf_process_cc_instance 不带条件时返回**全部实例**
        // （php PDO 那面反面教材），而它自家内存仓只放“有 cc 行的实例”——同一栈两个仓储两个答案
        // 正是 issues/117 场景 27 立过法的那一类，所以 SQL 仓与内存仓必须钉在同一条判据上
        // （共用 PageQuery.HasEffectiveCondition，判据逐字同一条）。
        // 空值档另由 PageQuery.OwnershipColumns（issues/129，BuildWhere 里）兜，这一格补的是“条件整条没给”。
        if (!PageQuery.HasEffectiveCondition(query, "cc.actor_id"))
        {
            return Task.FromResult(PageResult<IProcessRepository.InstanceRow>.Of(
                query.PageNum, query.PageSize, 0, new List<IProcessRepository.InstanceRow>()));
        }
        return PageInstancesAsync(query, cc: true);
    }

    public virtual async Task<PageResult<IProcessRepository.DefineRow>> PageDefinesAsync(PageQuery query)
    {
        await using var lease = await RentAsync();
        var conn = lease.Conn;
        var where = new StringBuilder(" FROM wf_process_define t WHERE 1=1");
        var bind = new List<object?>();
        BuildWhere(where, bind, query, DefineWhitelist);

        var total = Convert.ToInt32(
            await ScalarAsync(conn, "SELECT COUNT(*)" + where,
                cmd => { foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value }); }));

        var order = BuildOrder(query, "t.", DefineWhitelist);
        var limitSql = where + order + $" LIMIT {SafeLimit(query.PageSize)} OFFSET {SafeOffset(query.PageNum, query.PageSize)}";
        var dataBind = new List<object?>(bind);
        const string dataSelect = "SELECT t.*";
        var rows = new List<IProcessRepository.DefineRow>();
        await using var cmd = NewCmd(dataSelect + limitSql, conn);
        foreach (var b in dataBind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new IProcessRepository.DefineRow
            {
                Id = GetLong(rs, "id"),
                Name = GetStr(rs, "name"),
                DisplayName = GetStr(rs, "display_name"),
                Type = GetStr(rs, "type"),
                State = GetInt(rs, "state"),
                Version = GetInt(rs, "version"),
                CreateTime = GetDateTime(rs, "create_time"),
                CreateUser = GetStr(rs, "create_user"),
                UpdateTime = GetDateTime(rs, "update_time"),
                UpdateUser = GetStr(rs, "update_user"),
            });
        }
        return PageResult<IProcessRepository.DefineRow>.Of(query.PageNum, query.PageSize, total, rows);
    }

    private async Task<PageResult<IProcessRepository.TaskRow>> PageTasksAsync(PageQuery query, bool done)
    {
        await using var lease = await RentAsync();
        var conn = lease.Conn;
        var where = new StringBuilder(
            " FROM wf_process_task t " +
            "LEFT JOIN wf_process_instance pi ON t.process_instance_id = pi.id " +
            "LEFT JOIN wf_process_define pd ON pi.process_define_id = pd.id " +
            "LEFT JOIN wf_process_task_actor pta ON t.id = pta.process_task_id " +
            "WHERE 1=1");
        var bind = new List<object?>();
        where.Append(done ? " AND t.task_state <> 10" : " AND t.task_state = 10");
        BuildWhere(where, bind, query, TaskWhitelist);

        var total = Convert.ToInt32(
            await ScalarAsync(conn, "SELECT COUNT(DISTINCT t.id)" + where,
                cmd => { foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value }); }));

        var order = BuildOrder(query, "t.", TaskWhitelist);
        var limitSql = where + order + $" LIMIT {SafeLimit(query.PageSize)} OFFSET {SafeOffset(query.PageNum, query.PageSize)}";
        // issues/250：pi.state 补投成 instance_state——列表本来就 LEFT JOIN 了实例表，只是没把这一列
        // 投出来，前端无从预判「实例已非进行中」（已办行撤回按钮每行可点、点了才被引擎拒）。
        // 待办/已办共用这条 SELECT ⇒ 两个列表都带；不新增关联、不改任何撤回判据。
        const string dataSelect =
            "SELECT DISTINCT t.*, pd.name AS process_define_name, pd.display_name AS process_define_display_name, " +
            "pd.version AS process_define_version, pi.variable AS instance_variable, pi.create_time AS instance_create_time, " +
            "pi.state AS instance_state";
        var rows = new List<IProcessRepository.TaskRow>();
        await using var cmd = NewCmd(dataSelect + limitSql, conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new IProcessRepository.TaskRow
            {
                Id = GetLong(rs, "id"),
                ProcessInstanceId = GetLong(rs, "process_instance_id"),
                TaskName = GetStr(rs, "task_name"),
                DisplayName = GetStr(rs, "display_name"),
                TaskType = GetInt(rs, "task_type"),
                PerformType = GetInt(rs, "perform_type"),
                TaskState = GetInt(rs, "task_state"),
                Operator = GetStr(rs, "operator"),
                FinishTime = GetDateTime(rs, "finish_time"),
                ExpireTime = GetDateTime(rs, "expire_time"),
                FormKey = GetStr(rs, "form_key"),
                TaskParentId = GetLong(rs, "task_parent_id"),
                Variable = GetStr(rs, "variable"),
                CreateTime = GetDateTime(rs, "create_time"),
                CreateUser = GetStr(rs, "create_user"),
                UpdateTime = GetDateTime(rs, "update_time"),
                UpdateUser = GetStr(rs, "update_user"),
                ProcessDefineName = GetStr(rs, "process_define_name"),
                ProcessDefineDisplayName = GetStr(rs, "process_define_display_name"),
                ProcessDefineVersion = GetInt(rs, "process_define_version"),
                InstanceVariable = GetStr(rs, "instance_variable"),
                InstanceCreateTime = GetDateTime(rs, "instance_create_time"),
                // issues/250：state 列是 INT NULL（非 tinyint(1)，连接串另钉 TreatTinyAsBoolean=False），
                // GetInt 的 GetInt32 形状对得上；LEFT JOIN 落空 ⇒ IsDBNull ⇒ null，不硬兜 0/10。
                InstanceState = GetInt(rs, "instance_state"),
            });
        }
        return PageResult<IProcessRepository.TaskRow>.Of(query.PageNum, query.PageSize, total, rows);
    }

    private async Task<PageResult<IProcessRepository.InstanceRow>> PageInstancesAsync(PageQuery query, bool cc)
    {
        await using var lease = await RentAsync();
        var conn = lease.Conn;
        var where = new StringBuilder(
            " FROM wf_process_instance t LEFT JOIN wf_process_define pd ON t.process_define_id = pd.id ");
        if (cc) where.Append("LEFT JOIN wf_process_cc_instance cc ON t.id = cc.process_instance_id ");
        where.Append("WHERE 1=1");
        var bind = new List<object?>();
        BuildWhere(where, bind, query, cc ? CcInstanceWhitelist : InstanceWhitelist);

        var total = Convert.ToInt32(
            await ScalarAsync(conn, "SELECT COUNT(*)" + where,
                cmd => { foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value }); }));

        var order = BuildOrder(query, "t.", cc ? CcInstanceWhitelist : InstanceWhitelist);
        var limitSql = where + order + $" LIMIT {SafeLimit(query.PageSize)} OFFSET {SafeOffset(query.PageNum, query.PageSize)}";
        // C29：跨表 SELECT 列加别名（pd_ 前缀）防后列覆盖
        const string dataSelect =
            "SELECT pd.name AS pd_name, pd.display_name AS pd_display_name, pd.version AS pd_version, t.*";
        var rows = new List<IProcessRepository.InstanceRow>();
        await using var cmd = NewCmd(dataSelect + limitSql, conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new IProcessRepository.InstanceRow
            {
                Id = GetLong(rs, "id"),
                ParentId = GetLong(rs, "parent_id"),
                ProcessDefineId = GetLong(rs, "process_define_id"),
                State = GetInt(rs, "state"),
                ParentNodeName = GetStr(rs, "parent_node_name"),
                BusinessNo = GetStr(rs, "business_no"),
                Operator = GetStr(rs, "operator"),
                ExpireTime = GetDateTime(rs, "expire_time"),
                Variable = GetStr(rs, "variable"),
                CreateTime = GetDateTime(rs, "create_time"),
                CreateUser = GetStr(rs, "create_user"),
                UpdateTime = GetDateTime(rs, "update_time"),
                UpdateUser = GetStr(rs, "update_user"),
                ProcessDefineName = GetStr(rs, "pd_name"),
                ProcessDefineDisplayName = GetStr(rs, "pd_display_name"),
                ProcessDefineVersion = GetInt(rs, "pd_version"),
            });
        }
        return PageResult<IProcessRepository.InstanceRow>.Of(query.PageNum, query.PageSize, total, rows);
    }

    public virtual async Task<int> CountTodoTasksAsync(long? userId)
    {
        await using var lease = await RentAsync();
        const string sql = "SELECT COUNT(*) FROM wf_process_task t " +
                           "LEFT JOIN wf_process_task_actor pta ON t.id = pta.process_task_id " +
                           "WHERE t.task_state = 10 AND pta.actor_id = ?";
        var r = await ScalarAsync(lease.Conn, sql,
            cmd => cmd.Parameters.Add(new MySqlParameter { Value = userId?.ToString() ?? "" }));
        return Convert.ToInt32(r ?? 0);
    }

    // ═══ 统计查询（全纯列，C23）═══

    private const string InstanceTimeFieldWhitelist = "create_time";

    public virtual async Task<List<IProcessRepository.InstanceStatsRow>> QueryInstancesForStatsAsync(
        List<int>? stateIn, string timeField, DateTime? start, DateTime? end)
    {
        await using var lease = await RentAsync();
        var sql = new StringBuilder("SELECT id, state, create_time, process_define_id, operator FROM wf_process_instance WHERE 1=1");
        var bind = new List<object?>();
        if (stateIn is { Count: > 0 })
        {
            sql.Append(" AND state IN (").Append(string.Join(",", stateIn.Select(_ => "?"))).Append(')');
            bind.AddRange(stateIn.Cast<object?>());
        }
        var tf = timeField == InstanceTimeFieldWhitelist ? timeField : "create_time"; // 白名单
        if (start != null)
        {
            sql.Append(" AND ").Append(tf).Append(" >= ?");
            bind.Add(ToDb(start));
        }
        if (end != null)
        {
            sql.Append(" AND ").Append(tf).Append(" < ?");
            bind.Add(ToDb(end.Value.AddSeconds(1))); // JDBC 语义：end+1s 开区间
        }
        var rows = new List<IProcessRepository.InstanceStatsRow>();
        await using var cmd = NewCmd(sql.ToString(), lease.Conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new IProcessRepository.InstanceStatsRow
            {
                Id = GetLong(rs, "id"),
                State = GetInt(rs, "state"),
                CreateTime = GetDateTime(rs, "create_time"),
                ProcessDefineId = GetLong(rs, "process_define_id"),
                Operator = GetStr(rs, "operator"),
            });
        }
        return rows;
    }

    public virtual async Task<List<IProcessRepository.TaskStatsRow>> QueryTasksForStatsAsync(
        int? state, DateTime? start, DateTime? end)
    {
        await using var lease = await RentAsync();
        var sql = new StringBuilder(
            "SELECT id, process_instance_id, task_state, perform_type, operator, display_name, " +
            "create_time, finish_time, expire_time FROM wf_process_task WHERE 1=1");
        var bind = new List<object?>();
        if (state != null)
        {
            sql.Append(" AND task_state = ?");
            bind.Add(state.Value);
        }
        var timeCol = state == (int)WfTaskState.Finished ? "finish_time" : "create_time";
        if (start != null)
        {
            sql.Append(" AND ").Append(timeCol).Append(" >= ?");
            bind.Add(ToDb(start));
        }
        if (end != null)
        {
            sql.Append(" AND ").Append(timeCol).Append(" < ?");
            bind.Add(ToDb(end.Value.AddSeconds(1)));
        }
        var rows = new List<IProcessRepository.TaskStatsRow>();
        await using var cmd = NewCmd(sql.ToString(), lease.Conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new IProcessRepository.TaskStatsRow
            {
                Id = GetLong(rs, "id"),
                ProcessInstanceId = GetLong(rs, "process_instance_id"),
                TaskState = GetInt(rs, "task_state"),
                PerformType = GetInt(rs, "perform_type"),
                Operator = GetStr(rs, "operator"),
                DisplayName = GetStr(rs, "display_name"),
                CreateTime = GetDateTime(rs, "create_time"),
                FinishTime = GetDateTime(rs, "finish_time"),
                ExpireTime = GetDateTime(rs, "expire_time"),
            });
        }
        return rows;
    }

    public virtual async Task<int> StatsAvgCompletedDurationSecondsAsync(DateTime? start, DateTime? end)
    {
        await using var lease = await RentAsync();
        var sql = new StringBuilder(
            "SELECT ROUND(AVG(dur)) FROM (" +
            " SELECT TIMESTAMPDIFF(SECOND, i.create_time, MAX(t.finish_time)) AS dur" +
            " FROM wf_process_instance i" +
            " JOIN wf_process_task t ON t.process_instance_id = i.id" +
            " WHERE i.state = 20");
        var bind = new List<object?>();
        if (start != null)
        {
            sql.Append(" AND i.create_time >= ?");
            bind.Add(ToDb(start));
        }
        if (end != null)
        {
            sql.Append(" AND i.create_time < DATE_ADD(?, INTERVAL 1 SECOND)");
            bind.Add(ToDb(end));
        }
        sql.Append(" GROUP BY i.id) x WHERE dur IS NOT NULL");
        var r = await ScalarAsync(lease.Conn, sql.ToString(),
            cmd => { foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value }); });
        return r == null ? 0 : Convert.ToInt32(r);
    }

    public virtual async Task<int[]> StatsPendingAndOverdueCountAsync()
    {
        await using var lease = await RentAsync();
        // issues/125：逾期判据的 now 由引擎侧时钟出口供给并绑参（`Clock` 就是本类写 create_time/update_time
        // 用的那把，内存仓 MemoryRepository 也用它），SQL 文本里不留 NOW()——
        // MySQL 的 NOW() 取的是 @@session.time_zone 的墙钟，与 expire_time 所写的引擎钟可以差一个时区偏移。
        const string sql = "SELECT COUNT(*) AS pending, " +
                           "SUM(CASE WHEN expire_time IS NOT NULL AND expire_time < ? THEN 1 ELSE 0 END) AS overdue " +
                           "FROM wf_process_task WHERE task_state = 10";
        await using var cmd = NewCmd(sql, lease.Conn);
        var now = Clock.Now; // 只取一次，pending/overdue 两半共用同一个瞬间
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(now) });
        await using var rs = await cmd.ExecuteReaderAsync();
        if (!await rs.ReadAsync()) return new[] { 0, 0 };
        var pending = rs.GetInt32("pending");
        var overdue = rs.IsDBNull(rs.GetOrdinal("overdue")) ? 0 : rs.GetInt32("overdue");
        return new[] { pending, overdue };
    }

    public virtual async Task<int[]> StatsCompletedTaskAggregateAsync()
    {
        await using var lease = await RentAsync();
        const string sql = "SELECT COUNT(*) AS total, " +
                           "SUM(CASE WHEN perform_type = 1 THEN 1 ELSE 0 END) AS countersign, " +
                           "SUM(CASE WHEN expire_time IS NOT NULL AND finish_time <= expire_time THEN 1 ELSE 0 END) AS ontime, " +
                           "SUM(CASE WHEN expire_time IS NOT NULL THEN 1 ELSE 0 END) AS ontimedenom " +
                           "FROM wf_process_task WHERE task_state = 20";
        await using var cmd = NewCmd(sql, lease.Conn);
        await using var rs = await cmd.ExecuteReaderAsync();
        if (!await rs.ReadAsync()) return new[] { 0, 0, 0, 0 };
        int Get(string col) => rs.IsDBNull(rs.GetOrdinal(col)) ? 0 : rs.GetInt32(col);
        return new[] { Get("total"), Get("countersign"), Get("ontime"), Get("ontimedenom") };
    }

    public virtual async Task<List<Dictionary<string, object?>>> StatsStuckNodeGroupAsync(int limit)
    {
        await using var lease = await RentAsync();
        const string sql = "SELECT display_name AS `key`, COUNT(*) AS `count` " +
                           "FROM wf_process_task WHERE task_state = 10 " +
                           "GROUP BY display_name ORDER BY `count` DESC ";
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = NewCmd(sql + $"LIMIT {SafeLimit(limit)}", lease.Conn);
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["key"] = GetStr(rs, "key"),
                ["count"] = rs.GetInt32("count"),
            });
        }
        return rows;
    }

    public virtual async Task<List<Dictionary<string, object?>>> StatsStuckApproverGroupAsync(int limit)
    {
        await using var lease = await RentAsync();
        const string sql = "SELECT a.actor_id AS `key`, COUNT(*) AS `count` " +
                           "FROM wf_process_task_actor a " +
                           "JOIN wf_process_task t ON t.id = a.process_task_id " +
                           "WHERE t.task_state = 10 " +
                           "GROUP BY a.actor_id ORDER BY `count` DESC ";
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = NewCmd(sql + $"LIMIT {SafeLimit(limit)}", lease.Conn);
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["key"] = GetStr(rs, "key"),
                ["count"] = rs.GetInt32("count"),
            });
        }
        return rows;
    }

    public virtual async Task<List<Dictionary<string, object?>>> StatsDefineGroupAsync(
        DateTime? start, DateTime? end, int limit)
    {
        await using var lease = await RentAsync();
        // D 口径：count 全实例不过滤 state、avg 仅对 state=20 实例聚合、inner join define、子查询取每实例 MAX(finish_time)
        var sql = new StringBuilder(
            "SELECT pd.name AS `key`, pd.display_name AS label, COUNT(*) AS `count`, " +
            "ROUND(AVG(CASE WHEN i.state = 20 AND sub.maxft IS NOT NULL " +
            "THEN TIMESTAMPDIFF(SECOND, i.create_time, sub.maxft) END)) AS avgDurationSeconds " +
            "FROM wf_process_instance i " +
            "JOIN wf_process_define pd ON i.process_define_id = pd.id " +
            "LEFT JOIN (SELECT process_instance_id, MAX(finish_time) AS maxft " +
            "FROM wf_process_task GROUP BY process_instance_id) sub ON sub.process_instance_id = i.id");
        var bind = new List<object?>();
        if (start != null)
        {
            sql.Append(" WHERE i.create_time >= ?");
            bind.Add(ToDb(start));
        }
        if (end != null)
        {
            sql.Append(start != null ? " AND " : " WHERE ").Append("i.create_time < DATE_ADD(?, INTERVAL 1 SECOND)");
            bind.Add(ToDb(end));
        }
        sql.Append(" GROUP BY pd.id, pd.name, pd.display_name ORDER BY `count` DESC ");
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = NewCmd(sql + $"LIMIT {SafeLimit(limit)}", lease.Conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            var avg = GetLong(rs, "avgDurationSeconds");
            // issues/105：avg 出参 int
            rows.Add(new Dictionary<string, object?>
            {
                ["key"] = GetStr(rs, "key"),
                ["label"] = GetStr(rs, "label"),
                ["count"] = rs.GetInt32("count"),
                ["avgDurationSeconds"] = avg == null ? null : (int)avg,
            });
        }
        return rows;
    }

    public virtual async Task<List<int>> StatsCompletedInstanceDurationsAsync(DateTime? start, DateTime? end)
    {
        await using var lease = await RentAsync();
        var sql = new StringBuilder(
            "SELECT TIMESTAMPDIFF(SECOND, i.create_time, " +
            "(SELECT MAX(t2.finish_time) FROM wf_process_task t2 WHERE t2.process_instance_id = i.id)) AS dur " +
            "FROM wf_process_instance i " +
            "WHERE i.state = 20");
        var bind = new List<object?>();
        if (start != null)
        {
            sql.Append(" AND i.create_time >= ?");
            bind.Add(ToDb(start));
        }
        if (end != null)
        {
            sql.Append(" AND i.create_time < DATE_ADD(?, INTERVAL 1 SECOND)");
            bind.Add(ToDb(end));
        }
        var durations = new List<int>();
        await using var cmd = NewCmd(sql.ToString(), lease.Conn);
        foreach (var b in bind) cmd.Parameters.Add(new MySqlParameter { Value = b ?? DBNull.Value });
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync())
        {
            var dur = GetLong(rs, "dur");
            if (dur != null) durations.Add((int)dur);
        }
        return durations;
    }

    // ═══ buildWhere / buildOrder（白名单 + 操作符，对齐 JDBC）═══

    protected internal virtual void BuildWhere(
        StringBuilder sql, List<object?> bind, PageQuery query, HashSet<string> whitelist)
    {
        foreach (var cond in query.Conditions)
        {
            var col = cond.Column;
            if (!whitelist.Contains(col)) continue; // 不在白名单，丢弃
            var val = cond.Value;
            // issues/129 案 A 第二层：归属谓词列拿到空值 ⇒ 空页，而不是“这条条件不加”。
            // 门面已把空串归一化成缺省（JeeflowFacade.OperatorArg），这一道防绕过门面直接调仓储的
            // 调用方与将来的门面改动——只留门面那半不算修完（java 同形两层）。
            // 只收归属列：下面那句“空值当作没填”是 m_LIKE_* 等<b>可选过滤</b>的通用放行，
            // 照字面改成“空值即空页”会把可选过滤一起改坏。
            if ((val == null || (val is string vs && vs.Trim().Length == 0))
                    && string.Equals(cond.Operator, "EQ", StringComparison.OrdinalIgnoreCase)
                    && PageQuery.OwnershipColumns.Contains(col))
            {
                sql.Append(" AND 1=0");
                continue;
            }
            if (val == null || (val is string s && s.Length == 0)) continue;

            switch (cond.Operator?.ToUpperInvariant())
            {
                case "EQ":
                    sql.Append(" AND ").Append(col).Append(" = ?");
                    bind.Add(val);
                    break;
                case "NE":
                    sql.Append(" AND ").Append(col).Append(" <> ?");
                    bind.Add(val);
                    break;
                case "LIKE":
                case "LLIKE":
                case "RLIKE":
                    sql.Append(" AND ").Append(col).Append(" LIKE ?");
                    var v = val.ToString() ?? "";
                    bind.Add(cond.Operator?.ToUpperInvariant() switch
                    {
                        "LLIKE" => "%" + v,
                        "RLIKE" => v + "%",
                        _ => "%" + v + "%",
                    });
                    break;
                case "GT":
                    sql.Append(" AND ").Append(col).Append(" > ?");
                    bind.Add(val);
                    break;
                case "GE":
                    sql.Append(" AND ").Append(col).Append(" >= ?");
                    bind.Add(val);
                    break;
                case "LT":
                    sql.Append(" AND ").Append(col).Append(" < ?");
                    bind.Add(val);
                    break;
                case "LE":
                    sql.Append(" AND ").Append(col).Append(" <= ?");
                    bind.Add(val);
                    break;
                case "IN":
                case "NIN":
                    if (val is System.Collections.IEnumerable en and not string)
                    {
                        var list = en.Cast<object?>().ToList();
                        if (list.Count == 0) continue;
                        sql.Append(" AND ").Append(col)
                           .Append("IN".Equals(cond.Operator, StringComparison.OrdinalIgnoreCase) ? " IN (" : " NOT IN (");
                        for (var i = 0; i < list.Count; i++)
                        {
                            sql.Append(i == 0 ? "?" : ",?");
                            bind.Add(list[i]);
                        }
                        sql.Append(')');
                    }
                    break;
                case "BT":
                    if (val is System.Collections.IEnumerable en2 and not string)
                    {
                        var list2 = en2.Cast<object?>().ToList();
                        if (list2.Count == 2)
                        {
                            sql.Append(" AND ").Append(col).Append(" BETWEEN ? AND ?");
                            bind.Add(list2[0]);
                            bind.Add(list2[1]);
                        }
                    }
                    break;
            }
        }
    }

    protected internal virtual string BuildOrder(PageQuery query, string defaultAlias, HashSet<string> whitelist)
    {
        var orderBy = query.OrderBy;
        if (string.IsNullOrEmpty(orderBy))
            return $" ORDER BY {defaultAlias}id DESC";
        var order = new StringBuilder();
        foreach (var partRaw in orderBy.Split(','))
        {
            var part = partRaw.Trim().Split(' ');
            if (part.Length == 0 || part[0].Length == 0) continue;
            var col = part[0];
            var dir = part.Length > 1 ? part[1].ToUpperInvariant() : "ASC";
            if (!whitelist.Contains(col) && !whitelist.Contains(defaultAlias + col))
            {
                col = defaultAlias + col;
                if (!whitelist.Contains(col)) continue;
            }
            if (order.Length > 0) order.Append(", ");
            order.Append(col).Append(' ').Append(dir);
        }
        return order.Length > 0 ? $" ORDER BY {order}" : $" ORDER BY {defaultAlias}id DESC";
    }

    // C21：LIMIT/offset 内联非负整数（白名单化，非占位符路径）
    protected internal static int SafeLimit(int pageSize) => Math.Clamp(pageSize <= 0 ? 10 : pageSize, 1, 1_000_000);
    protected internal static int SafeOffset(int pageNum, int pageSize) =>
        Math.Max(pageNum <= 0 ? 0 : (pageNum - 1) * SafeLimit(pageSize), 0);

    // ═══ 白名单（对齐 JDBC 常量）═══

    protected internal static readonly HashSet<string> TaskWhitelist = new()
    {
        "t.id", "t.task_name", "t.display_name", "t.task_type", "t.perform_type", "t.task_state",
        "t.operator", "t.form_key", "t.create_time", "t.finish_time", "t.expire_time",
        "t.process_instance_id", "t.task_parent_id", "t.variable",
        "pi.id", "pi.business_no", "pi.operator", "pi.create_time", "pi.state",
        "pd.name", "pd.display_name", "pd.type",
        "pta.actor_id", "pta.process_task_id",
    };

    protected internal static readonly HashSet<string> InstanceWhitelist = new()
    {
        "t.id", "t.parent_id", "t.process_define_id", "t.state", "t.business_no",
        "t.operator", "t.create_time", "t.expire_time", "t.variable",
        "pd.name", "pd.display_name", "pd.type", "pd.version",
    };

    protected internal static readonly HashSet<string> CcInstanceWhitelist = new()
    {
        "t.id", "t.process_define_id", "t.state", "t.business_no", "t.operator",
        "t.create_time", "t.variable",
        "pd.name", "pd.display_name", "pd.type", "pd.version",
        "cc.actor_id", "cc.state",
    };

    protected internal static readonly HashSet<string> DefineWhitelist = new()
    {
        "t.id", "t.name", "t.display_name", "t.type", "t.state", "t.version",
        "t.create_time", "t.update_time",
    };

    // ═══ 绑定 / 映射 / NULL 安全读（T10：NULL→零值；DATETIME 独立解析不依赖 DSN）═══

    private void BindInstance(MySqlCommand cmd, ProcessInstance instance)
    {
        cmd.Parameters.Add(new MySqlParameter { Value = instance.InstanceId!.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = instance.ParentId.HasValue ? instance.ParentId.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = instance.DefineId.HasValue ? instance.DefineId.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = instance.State ?? 10 });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.ParentNodeName ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.BusinessNo ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.Operator ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(instance.ExpireTime) });
        cmd.Parameters.Add(new MySqlParameter { Value = ToJson(instance.Variables) });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(instance.CreateTime ?? Clock.Now) });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.CreateUser ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(instance.UpdateTime ?? Clock.Now) });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)instance.UpdateUser ?? DBNull.Value });
    }

    private void BindTask(MySqlCommand cmd, ProcessTask task)
    {
        cmd.Parameters.Add(new MySqlParameter { Value = task.TaskId!.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = task.ProcessInstanceId.HasValue ? task.ProcessInstanceId.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.TaskName ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.DisplayName ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = task.TaskType.HasValue ? (int)task.TaskType.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = task.PerformType.HasValue ? (int)task.PerformType.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = task.TaskState ?? 10 });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.ActorId ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(task.FinishTime) });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(task.ExpireTime) });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.FormKey ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = task.ParentTaskId.HasValue ? task.ParentTaskId.Value : DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = ToJson(task.Variables) });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(task.CreateTime ?? Clock.Now) });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.CreateUser ?? DBNull.Value });
        cmd.Parameters.Add(new MySqlParameter { Value = ToDb(task.UpdateTime ?? Clock.Now) });
        cmd.Parameters.Add(new MySqlParameter { Value = (object?)task.UpdateUser ?? DBNull.Value });
    }

    private static ProcessInstance MapInstance(IDataRecord rs)
    {
        var variables = new FlowData();
        var variableJson = GetStr(rs, "variable");
        if (!string.IsNullOrEmpty(variableJson) && DefaultJsonProvider.Instance.FromJson(variableJson) is Dictionary<string, object?> dict)
        {
            foreach (var kv in dict) variables[kv.Key] = kv.Value;
        }
        return new ProcessInstance
        {
            InstanceId = GetLong(rs, "id"),
            ParentId = GetLong(rs, "parent_id"),
            DefineId = GetLong(rs, "process_define_id"),
            State = GetInt(rs, "state"),
            ParentNodeName = GetStr(rs, "parent_node_name"),
            BusinessNo = GetStr(rs, "business_no"),
            Operator = GetStr(rs, "operator"),
            ExpireTime = GetDateTime(rs, "expire_time"),
            Variables = variables,
            CreateTime = GetDateTime(rs, "create_time"),
            CreateUser = GetStr(rs, "create_user"),
            UpdateTime = GetDateTime(rs, "update_time"),
            UpdateUser = GetStr(rs, "update_user"),
        };
    }

    private static ProcessTask MapTask(IDataRecord rs)
    {
        var variables = new FlowData();
        var variableJson = GetStr(rs, "variable");
        if (!string.IsNullOrEmpty(variableJson) && DefaultJsonProvider.Instance.FromJson(variableJson) is Dictionary<string, object?> dict)
        {
            foreach (var kv in dict) variables[kv.Key] = kv.Value;
        }
        var taskType = GetInt(rs, "task_type");
        var performType = GetInt(rs, "perform_type");
        return new ProcessTask
        {
            TaskId = GetLong(rs, "id"),
            ProcessInstanceId = GetLong(rs, "process_instance_id"),
            TaskName = GetStr(rs, "task_name"),
            DisplayName = GetStr(rs, "display_name"),
            TaskType = taskType == null ? null : (WfTaskType)taskType,
            PerformType = performType == null ? null : (WfPerformType)performType,
            TaskState = GetInt(rs, "task_state"),
            ActorId = GetStr(rs, "operator"),
            FinishTime = GetDateTime(rs, "finish_time"),
            ExpireTime = GetDateTime(rs, "expire_time"),
            FormKey = GetStr(rs, "form_key"),
            ParentTaskId = GetLong(rs, "task_parent_id"),
            Variables = variables,
            CreateTime = GetDateTime(rs, "create_time"),
            CreateUser = GetStr(rs, "create_user"),
            UpdateTime = GetDateTime(rs, "update_time"),
            UpdateUser = GetStr(rs, "update_user"),
        };
    }

    private string? ToJson(FlowData? data)
    {
        if (data == null || data.Count == 0) return null;
        return Json.ToJson(data);
    }

    // ── NULL / 列型安全读 ──
    // GetStr 不假设底层列型：宿主 schema 可能用 BIGINT 存 create_user/update_user（如 mldong 共享
    // schema），GetString 会 InvalidCastException（issues/109）——统一 GetValue + invariant 转字符串。

    protected internal static string? GetStr(IDataRecord rs, string col)
    {
        var i = rs.GetOrdinal(col);
        if (rs.IsDBNull(i)) return null;
        var v = rs.GetValue(i);
        return v is string s ? s : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    protected internal static long? GetLong(IDataRecord rs, string col)
    {
        var i = rs.GetOrdinal(col);
        return rs.IsDBNull(i) ? null : rs.GetInt64(i);
    }

    protected internal static int? GetInt(IDataRecord rs, string col)
    {
        var i = rs.GetOrdinal(col);
        return rs.IsDBNull(i) ? null : rs.GetInt32(i);
    }

    protected internal static DateTime? GetDateTime(IDataRecord rs, string col)
    {
        var i = rs.GetOrdinal(col);
        return rs.IsDBNull(i) ? null : rs.GetDateTime(i);
    }

    protected internal static byte[]? GetBytes(IDataRecord rs, string col)
    {
        var i = rs.GetOrdinal(col);
        return rs.IsDBNull(i) ? null : (byte[])rs.GetValue(i);
    }

    protected internal static object ToDb(DateTime? t) =>
        t.HasValue ? t.Value : DBNull.Value;
}
