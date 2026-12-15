using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Mldong.Jeeflow.Core;
using Mldong.Jeeflow.Repository.MySql;

namespace Mldong.Jeeflow.Tests;

/// <summary>
/// issues/262：<c>SaveTaskActorsAsync</c> 不得在二级索引 <c>idx_process_task_actor_ptid</c> 上
/// 无条件 DELETE（MySQL RR 下零匹配也留 gap 锁，雪花号让并发新建 task 全落同一最右 gap，
/// 与 INSERT 的 insert intention 互等成 1213 死锁）。修后：一致性读主键 → 无行不发 DELETE →
/// 有行按主键 <c>id IN (...)</c> 删。
///
/// <para>本文件为真库一路（<c>[Trait("Category", "mysql-smoke")]</c>）：① 行为腿——saveTask /
/// updateTask 全量覆写参与者语义不变；② 并发腿——24 笔事务内并发 saveTask，0 失败且 48 行参与者全落库
/// （旧形状在本腿应复现 1213，见 jeeflow-python 同名真库腿口径：必须套事务，否则 autocommit 下
/// gap 锁当场释放＝假绿）。</para>
/// </summary>
[Collection("mysql")]
[Trait("Category", "mysql-smoke")]
public class MySqlTaskActorReplace262Tests : IAsyncLifetime
{
    private const long SegLo = 962000000;
    private const long SegHi = 962999999;
    private static int _seq;

    private readonly MySqlConnectionFactory _factory;
    private readonly MySqlRepository _repo;
    private readonly MySqlTransactionTemplate _tx;

    public MySqlTaskActorReplace262Tests(MySqlFixture fx)
    {
        _factory = fx.Factory;
        _repo = new MySqlRepository(_factory);
        var ctx = new ServiceContext(_repo)
        {
            Clock = new FixedClock(new DateTime(2026, 12, 15, 9, 0, 0)),
            // 独立 worker 段 262；ID 生成器时钟用 SystemClock，避免固定时钟下 4096 序列耗尽自旋
            IdGenerator = new AtomicIdGenerator(262L, SystemClock.Instance),
        };
        _repo.Configure(ctx);
        _tx = new MySqlTransactionTemplate(_factory, _repo);
    }

    public async Task InitializeAsync() => await PurgeAsync();
    public async Task DisposeAsync() => await PurgeAsync();

    private async Task PurgeAsync()
    {
        await using var conn = await _factory.OpenAsync();
        foreach (var sql in new[]
        {
            $"DELETE FROM wf_process_task_actor WHERE process_task_id BETWEEN {SegLo} AND {SegHi}",
            $"DELETE FROM wf_process_task WHERE id BETWEEN {SegLo} AND {SegHi}",
        })
        {
            await using var cmd = new MySqlConnector.MySqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static long NextId() => SegLo + 1 + Interlocked.Increment(ref _seq);

    private static ProcessTask NewTask(long taskId, params string[] actors) => new()
    {
        TaskId = taskId,
        ProcessInstanceId = taskId,
        TaskName = "i262-task",
        DisplayName = "i262-task",
        TaskType = WfTaskType.Major,
        PerformType = WfPerformType.Normal,
        TaskState = 10,
        ActorIds = actors.ToList(),
        CreateTime = DateTime.Now,
        CreateUser = "tester",
        UpdateTime = DateTime.Now,
        UpdateUser = "tester",
    };

    private async Task<List<string>> ActorsAsync(long taskId)
    {
        var rows = new List<string>();
        await using var conn = await _factory.OpenAsync();
        await using var cmd = new MySqlConnector.MySqlCommand(
            "SELECT actor_id FROM wf_process_task_actor WHERE process_task_id = @t", conn);
        cmd.Parameters.AddWithValue("@t", taskId);
        await using var rs = await cmd.ExecuteReaderAsync();
        while (await rs.ReadAsync()) rows.Add(rs.GetString(0));
        return rows.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    /// <summary>行为腿：新建任务写参与者 → 更新任务全量覆写（走「先读主键、有行按主键删」腿）→ 再覆写。</summary>
    [Fact]
    public async Task SqlReplaceReplacesActorsAcrossSaveAndUpdate()
    {
        var taskId = NextId();
        var task = NewTask(taskId, "u262a", "u262b");

        await _repo.SaveTaskAsync(task);
        Assert.Equal(new List<string> { "u262a", "u262b" }, await ActorsAsync(taskId));

        task.ActorIds = new List<string> { "u262c" };
        await _repo.UpdateTaskAsync(task);
        Assert.Equal(new List<string> { "u262c" }, await ActorsAsync(taskId));

        task.ActorIds = new List<string> { "u262d", "u262e" };
        await _repo.UpdateTaskAsync(task);
        Assert.Equal(new List<string> { "u262d", "u262e" }, await ActorsAsync(taskId));
    }

    /// <summary>并发腿：24 笔事务内并发 saveTask，零失败＋48 行参与者全落库。</summary>
    [Fact]
    public async Task ConcurrentSaveTaskWithActorsDoesNotDeadlock()
    {
        const int n = 24;
        var ids = Enumerable.Range(0, n).Select(_ => NextId()).ToArray();
        var failures = new List<string>();
        var gate = new object();
        // 栅栏：24 笔事务都 BEGIN 并越过栅栏后再写，旧形状（二级索引无条件 DELETE）更易复现 gap 锁互等
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;

        var tasks = ids.Select(id => Task.Run(async () =>
        {
            try
            {
                await _tx.ExecuteInTxAsync<bool>(async () =>
                {
                    if (Interlocked.Increment(ref arrived) == n) ready.TrySetResult();
                    await ready.Task;
                    await _repo.SaveTaskAsync(NewTask(id, "u262x", "u262y"));
                    return true;
                });
            }
            catch (Exception ex)
            {
                lock (gate) failures.Add(ex.GetType().Name + ": " + ex.Message);
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        Assert.True(failures.Count == 0,
            $"并发 saveTask 出现失败（issues/262）: {string.Join(" | ", failures.Take(3))}");
        foreach (var id in ids)
            Assert.Equal(new List<string> { "u262x", "u262y" }, await ActorsAsync(id));
    }
}
