using Mldong.Jeeflow.Core;
using Mldong.Jeeflow.Persist;

namespace Mldong.Jeeflow.Facade;

/// <summary>40+ action 实现：流程设计 / 委托代理 / bizData / 统计（对齐 Java JeeflowFacade）。</summary>
public partial class JeeflowFacade
{
    // ═══ 流程设计（需扩展仓储）═══

    private async Task<Dictionary<string, object?>> DesignPageAsync(FlowData args)
    {
        var query = new JeeflowQueryParser().Parse(args);
        var page = await Ext().PageDesignsAsync(query);
        return PageResultOut(page);
    }

    private async Task<Dictionary<string, object?>> DesignDetailAsync(FlowData args)
    {
        var id = ToLong(args.GetObj("id"));
        var design = await Ext().FindDesignByIdAsync(id);
        if (design == null) return Error("流程设计不存在");
        var data = new Dictionary<string, object?>
        {
            ["id"] = design.Id,
            ["name"] = design.Name,
            ["displayName"] = design.DisplayName,
            ["type"] = design.Type,
            ["icon"] = design.Icon,
            ["isDeployed"] = design.IsDeployed,
            ["remark"] = design.Remark,
        };
        // 最新设计稿内容 + 历史列表
        var hisList = await Ext().ListDesignHisAsync(design.Id!.Value);
        Dictionary<string, object?>? jsonObject = null;
        if (hisList.Count > 0) jsonObject = ParseGraph(hisList[0].Content);
        // issues/07：jsonObject 缺失基本信息时从设计表补齐
        jsonObject ??= new Dictionary<string, object?>();
        if (!jsonObject.ContainsKey("name")) jsonObject["name"] = design.Name;
        if (!jsonObject.ContainsKey("displayName")) jsonObject["displayName"] = design.DisplayName;
        if (!jsonObject.ContainsKey("type")) jsonObject["type"] = design.Type;
        if (!jsonObject.ContainsKey("processDesignId")) jsonObject["processDesignId"] = design.Id;
        data["jsonObject"] = jsonObject;
        data["his"] = hisList.Select(h => (object?)new Dictionary<string, object?>
        {
            ["id"] = h.Id,
            ["processDesignId"] = h.ProcessDesignId,
            ["createTime"] = FmtTime(h.CreateTime),
            ["createUser"] = h.CreateUser,
        }).ToList();
        return Ok(data);
    }

    private async Task<Dictionary<string, object?>> DesignSaveAsync(FlowData args)
    {
        var ext = Ext();
        var op = OperatorArg(args);
        var id = ToLong(args.GetObj("id"));
        ProcessDesign design;
        if (id == null)
        {
            design = new ProcessDesign
            {
                Name = ToStr(args.GetObj("name")),
                DisplayName = ToStr(args.GetObj("displayName")),
                Type = ToStr(args.GetObj("type"), "approval"),
                Icon = ToStr(args.GetObj("icon")),
                Remark = ToStr(args.GetObj("remark")),
                IsDeployed = 0,
                CreateUser = op,
                UpdateUser = op,
            };
            await ext.SaveDesignAsync(design);
        }
        else
        {
            design = await ext.FindDesignByIdAsync(id);
            if (design == null) return Error("流程设计不存在");
            if (args.GetObj("displayName") != null) design.DisplayName = ToStr(args.GetObj("displayName"));
            if (args.GetObj("type") != null) design.Type = ToStr(args.GetObj("type"));
            if (args.GetObj("icon") != null) design.Icon = ToStr(args.GetObj("icon"));
            if (args.GetObj("remark") != null) design.Remark = ToStr(args.GetObj("remark"));
            design.UpdateUser = op;
            // 内容快照变更 → 置为未部署（issues/08）
            if (ContentBytes(args) != null) design.IsDeployed = 0;
            await ext.UpdateDesignAsync(design);
        }
        // 内容快照（设计稿内容存历史表）
        var content = ContentBytes(args);
        if (content != null)
        {
            var his = new ProcessDesignHis
            {
                ProcessDesignId = design.Id,
                Content = content,
                CreateUser = op,
            };
            await ext.SaveDesignHisAsync(his);
        }
        return Ok(new Dictionary<string, object?> { ["id"] = design.Id });
    }

    private async Task<Dictionary<string, object?>> DesignRemoveAsync(FlowData args)
    {
        foreach (var id in IdListArgs(args))
        {
            await Ext().RemoveDesignAsync(id);
        }
        return Ok();
    }

    private async Task<Dictionary<string, object?>> DesignDeployAsync(FlowData args)
    {
        var ext = Ext();
        var designId = ToLong(args.GetObj("id"));
        var design = await ext.FindDesignByIdAsync(designId);
        if (design == null) return Error("流程设计不存在");
        var hisList = await ext.ListDesignHisAsync(designId!.Value);
        if (hisList.Count == 0) return Error("流程设计没有内容，无法发布");
        var bytes = hisList[0].Content;
        var model = ModelParser.Parse(bytes, _context);
        // issues/179 R13：缺 name 不得落「空值当没填」放行（对齐 go/py/node）
        if (string.IsNullOrWhiteSpace(model.Name)) return Error("流程定义缺少 name");
        var defineId = await SaveDeployedDefineAsync(model, bytes!);
        design.IsDeployed = 1;
        design.UpdateUser = ToStr(args.GetObj("operator"), "system");
        await ext.UpdateDesignAsync(design);
        return Ok(new Dictionary<string, object?> { [FlowConst.ProcessDefineIdKey] = defineId });
    }

    /// <summary>修改流程设计基本信息（对齐 boot3 ProcessDesignController.update，不写设计稿快照）。</summary>
    private async Task<Dictionary<string, object?>> DesignUpdateAsync(FlowData args)
    {
        var ext = Ext();
        var id = ToLong(args.GetObj("id"));
        var design = await ext.FindDesignByIdAsync(id);
        if (design == null) return Error("流程设计不存在");
        if (args.GetObj("name") != null) design.Name = ToStr(args.GetObj("name"));
        if (args.GetObj("displayName") != null) design.DisplayName = ToStr(args.GetObj("displayName"));
        if (args.GetObj("type") != null) design.Type = ToStr(args.GetObj("type"));
        if (args.GetObj("icon") != null) design.Icon = ToStr(args.GetObj("icon"));
        if (args.GetObj("remark") != null) design.Remark = ToStr(args.GetObj("remark"));
        design.UpdateUser = ToStr(args.GetObj("operator"), "system");
        await ext.UpdateDesignAsync(design);
        return Ok();
    }

    /// <summary>更新流程设计定义（issues/08）：content 快照入库 + 同步 name/displayName/type + 置未部署。</summary>
    private async Task<Dictionary<string, object?>> DesignUpdateDefineAsync(FlowData args)
    {
        var ext = Ext();
        var designId = ToLong(args.GetObj(FlowConst.ProcessDesignIdKey));
        var design = await ext.FindDesignByIdAsync(designId);
        if (design == null) return Error("流程设计不存在");
        var bytes = ContentBytes(args);
        if (bytes == null) return Error("content 缺失");
        // 与最新一条相同则不重复入库（对齐 boot3 updateDefine）
        var hisList = await ext.ListDesignHisAsync(designId!.Value);
        if (hisList.Count == 0 || !hisList[0].Content.AsSpan().SequenceEqual(bytes))
        {
            var his = new ProcessDesignHis
            {
                ProcessDesignId = designId,
                Content = bytes,
                CreateUser = ToStr(args.GetObj("operator"), "system"),
            };
            await ext.SaveDesignHisAsync(his);
        }
        // 同步设计基本信息 + 内容变更 → 未部署
        try
        {
            var model = ModelParser.Parse(bytes, _context);
            // issues/179 R13-2：缺名快照允许入库（拒收边界在 deploy/redeploy）——逐字段判空，缺 name
            // 直接赋值会撞 wf_process_design.name NOT NULL（与 Java 同形，真机 SQL 失败⇒动作回滚）
            if (model.Name != null) design.Name = model.Name;
            if (model.DisplayName != null) design.DisplayName = model.DisplayName;
            if (model.Type != null) design.Type = model.Type;
        }
        catch
        {
            // 解析容错
        }
        design.IsDeployed = 0;
        design.UpdateUser = ToStr(args.GetObj("operator"), "system");
        await ext.UpdateDesignAsync(design);
        return Ok();
    }

    /// <summary>重新部署（issues/08）：替换最新定义内容 + 置已部署；替换分支继承原 version（C29/issues/59，禁 null→1 漂移）。</summary>
    private async Task<Dictionary<string, object?>> DesignRedeployAsync(FlowData args)
    {
        var ext = Ext();
        var designId = ToLong(args.GetObj("id"));
        var design = await ext.FindDesignByIdAsync(designId);
        if (design == null) return Error("流程设计不存在");
        var hisList = await ext.ListDesignHisAsync(designId!.Value);
        if (hisList.Count == 0) return Error("流程设计没有内容，无法发布");
        var bytes = hisList[0].Content;
        var model = ModelParser.Parse(bytes, _context);
        // issues/179 R13：缺 name 不得落「空值当没填」放行——替换分支会盗改他流程内容
        if (string.IsNullOrWhiteSpace(model.Name)) return Error("流程定义缺少 name");
        // 按 name 取最新定义：有则替换内容（version 不变），无则新建
        var query = new PageQuery(1, 1).Add("t.name", "EQ", model.Name);
        query.OrderBy = "t.version desc";
        var page = await _repository.PageDefinesAsync(query);
        long defineId;
        if (page.Rows.Count == 0)
        {
            defineId = await SaveDeployedDefineAsync(model, bytes!);
        }
        else
        {
            var last = page.Rows[0];
            var def = new ProcessDefine
            {
                Id = last.Id,
                Name = model.Name,
                DisplayName = model.DisplayName,
                Type = model.Type,
                Content = bytes,
                // issues/59：保留原 version（替换语义，不递增）；缺失时兜底会误写 1
                Version = last.Version,
                // audit8 R5/spec 06：替换语义同保 state，不得被 SQL 腿兜底复活（停用定义 redeploy 后仍停用）
                State = last.State,
                UpdateUser = ToStr(args.GetObj("operator"), "system"),
            };
            await _repository.UpdateDefineAsync(def);
            defineId = last.Id!.Value;
        }
        design.IsDeployed = 1;
        design.UpdateUser = ToStr(args.GetObj("operator"), "system");
        await ext.UpdateDesignAsync(design);
        return Ok(new Dictionary<string, object?> { [FlowConst.ProcessDefineIdKey] = defineId });
    }

    /// <summary>
    /// 按类型分组列出流程设计（issues/28）：组序=type 数值升序、组内 id DESC（C14 moon T7 listByType 有序）。
    /// **issues/261：只出「可发起」项**——每 name 取「state=1 的定义中 version 最大」的一条（先过滤状态再比版本，
    /// 与内置版 ProcessDefineMapper.selectLastByName 的 <c>where state=1 order by version desc limit 1</c> 同序）：
    /// 禁用版不参与竞选，故「最新一版禁用＋更早还有启用版」回落到更早的启用版；
    /// 无任何启用定义的设计整条 item 不出现（processDefineId/processDefineState 不再吐 null，null 不是合法出口值）；
    /// 某 type 过滤后无 item 则该组 key 不出现。
    /// </summary>
    private async Task<Dictionary<string, object?>> DesignListByTypeAsync(FlowData args)
    {
        var ext = Ext();
        var query = new JeeflowQueryParser().Parse(args);
        query.PageNum = 1;
        query.PageSize = int.MaxValue - 1;
        var page = await ext.PageDesignsAsync(query);
        // issues/261：每 name 最新的「启用」define（version 最大）——先 where state=1 再比 version，
        // 禁用版不进竞选（对齐 java JeeflowFacade.designListByType / spec 06-facade）
        var defQuery = new PageQuery(1, int.MaxValue - 1);
        var defPage = await _repository.PageDefinesAsync(defQuery);
        var latestEnabledByName = new Dictionary<string, IProcessRepository.DefineRow>();
        foreach (var row in defPage.Rows)
        {
            if (row.Name == null) continue;
            // state 缺失或非 1 一律不算可发起（内置版 SQL 只捞 state=1）
            if (row.State is not 1) continue;
            if (!latestEnabledByName.TryGetValue(row.Name, out var prev) || (row.Version ?? 0) > (prev.Version ?? 0))
                latestEnabledByName[row.Name] = row;
        }
        var groups = new Dictionary<string, object?>();
        foreach (var d in page.Rows)
        {
            // issues/261：无可发起定义 ⇒ 整条不出现（旧形状吐 processDefineId=null，
            // 前端 processDefineState !== 0 挡不住 null，露出「看得见点不动」的坏卡片）
            if (!latestEnabledByName.TryGetValue(d.Name ?? "", out var latest)) continue;
            var type = d.Type ?? "";
            var items = groups.TryGetValue(type, out var g) && g is List<object?> l
                ? l
                : new List<object?>();
            // 有 item 才建组：过滤后为空的 type 组不出现在出口
            if (!groups.ContainsKey(type)) groups[type] = items;
            var item = new Dictionary<string, object?>
            {
                ["processDesignId"] = d.Id,
                ["name"] = d.Name,
                ["displayName"] = d.DisplayName,
                ["icon"] = d.Icon,
                ["remark"] = d.Remark,
                ["processDefineId"] = latest.Id,
                // issues/261：竞选入口已过滤 state=1 ⇒ 该字段恒为 1（保留字段供前端兜底与历史断言读取）
                ["processDefineState"] = latest.State,
            };
            // jsonObject：最新设计稿内容（设计器回显）
            var his = await ext.ListDesignHisAsync(d.Id!.Value);
            if (his.Count > 0) item["jsonObject"] = ParseGraph(his[0].Content);
            items.Add(item);
        }
        return Ok(groups);
    }

    /// <summary>按流程实例回显业务数据（issues/28）：MetaTableReader 未注册明确报错。</summary>
    private async Task<Dictionary<string, object?>> BizDataAsync(FlowData args)
    {
        var instanceIdRaw = args.GetObj(FlowConst.ProcessInstanceIdKey) ?? args.GetObj("id");
        var processInstanceId = ToLong(instanceIdRaw);
        if (processInstanceId == null) return Error("processInstanceId 缺失");
        // 表名：实例 → 定义 relTableName（回落流程 name）
        var inst = await _repository.FindInstanceByIdAsync(processInstanceId);
        if (inst == null) return Error("流程实例不存在");
        var define = await _repository.FindDefineByIdAsync(inst.DefineId);
        if (define == null) return Error("流程定义不存在");
        var tableName = ResolveRelTableName(define.Content);
        if (tableName == null) return Error("流程定义未配置 relTableName");
        // issues/23/28：BizDataReader 由集成方注册（装配点 ctx.BizDataReader），core 不依赖 persist
        if (_context.BizDataReader is not IBizDataReader reader)
        {
            return Error("业务数据读取器未注册（ctx.BizDataReader = new MetaTableReader(...)，需引入 Mldong.Jeeflow.Persist）");
        }
        try
        {
            var result = await reader.ReadByProcessInstanceAsync(tableName, processInstanceId.Value);
            return result == null ? Ok() : Ok(result);
        }
        catch (Exception e)
        {
            // issues/137-G 同族（java `JeeflowFacade.java` 的 bizData 腿逐字同形）：出口只给固定文案，
            // 反射/驱动原文只进 stderr。旧形状把 `InnerException.Message` 拼进 msg ⇒ 内部详情进用户面。
            // 本栈 Core 零第三方依赖（没有 ILogger），惯例是 stderr；`ServiceContext.LogWarning` 是
            // internal（仅对 Tests 开 InternalsVisibleTo），Facade 程序集取不到 ⇒ 用同一前缀直写。
            Console.Error.WriteLine("[jeeflow] WARN 业务数据读取失败：" + e);
            return Error("业务数据读取失败");
        }
    }

    /// <summary>从流程定义 content 顶层解析 relTableName（缺省回落 name）。</summary>
    private static string? ResolveRelTableName(byte[]? content)
    {
        if (content == null) return null;
        try
        {
            if (DefaultJsonProvider.Instance.FromJson(System.Text.Encoding.UTF8.GetString(content))
                is not Dictionary<string, object?> meta) return null;
            var tableName = meta.TryGetValue("relTableName", out var rt) ? rt?.ToString()?.Trim() : null;
            if (string.IsNullOrEmpty(tableName))
                tableName = meta.TryGetValue("name", out var n) ? n?.ToString()?.Trim() : null;
            return string.IsNullOrEmpty(tableName) ? null : tableName;
        }
        catch
        {
            return null;
        }
    }

    // ═══ 委托代理（需扩展仓储）═══

    private async Task<Dictionary<string, object?>> SurrogatePageAsync(FlowData args)
    {
        var query = new JeeflowQueryParser().Parse(args);
        // issues/152 ②：t.operator 是归属列，与 InstancePageAsync 逐字同形注入（spec 06 §2.5 表 + §4.5 归属不变式）。
        // 修前这里是契约空白——「我的委托只看自己授出的行」全靠集成壳注入 operator，换宿主／直调 SPI 就退化成全库台账。
        query.Add("t.operator", "EQ", OperatorArg(args));
        var page = await Ext().PageSurrogatesAsync(query);
        return PageResultOut(page);
    }

    private async Task<Dictionary<string, object?>> SurrogateSaveAsync(FlowData args)
    {
        var ext = Ext();
        var op = OperatorArg(args);
        var id = ToLong(args.GetObj("id"));
        ProcessSurrogate surrogate;
        if (id == null)
        {
            surrogate = new ProcessSurrogate
            {
                CreateUser = op,
                CreateTime = Clock.Now,
                Operator = op, // 授权人 = 操作人（新建必有）
            };
        }
        else
        {
            surrogate = await ext.FindSurrogateByIdAsync(id);
            if (surrogate == null) return Error("委托记录不存在");
        }
        ApplySurrogateFields(surrogate, args, op);
        if (id == null)
        {
            await ext.SaveSurrogateAsync(surrogate);
        }
        else
        {
            await ext.UpdateSurrogateAsync(surrogate);
        }
        return Ok(new Dictionary<string, object?> { ["id"] = surrogate.Id });
    }

    /// <summary>委托更新（issues/77）：按 id 全字段更新，授权人缺省时保留原值。</summary>
    private async Task<Dictionary<string, object?>> SurrogateUpdateAsync(FlowData args)
    {
        var ext = Ext();
        var op = OperatorArg(args);
        var id = ToLong(args.GetObj("id"));
        if (id == null) return Error("id 缺失");
        var surrogate = await ext.FindSurrogateByIdAsync(id);
        if (surrogate == null) return Error("委托记录不存在");
        ApplySurrogateFields(surrogate, args, op);
        await ext.UpdateSurrogateAsync(surrogate);
        return Ok(new Dictionary<string, object?> { ["id"] = surrogate.Id });
    }

    /// <summary>委托详情（issues/77）：按 id 查单条，返回行结构（时间格式化）。</summary>
    private async Task<Dictionary<string, object?>> SurrogateDetailAsync(FlowData args)
    {
        var id = ToLong(args.GetObj("id"));
        var surrogate = await Ext().FindSurrogateByIdAsync(id);
        if (surrogate == null) return Error("委托记录不存在");
        return Ok(SurrogateRowToMap(surrogate));
    }

    /// <summary>委托写入公共字段。授权人仅在显式传入<b>非空</b>值时覆盖（避免 update 清空原授权人）。</summary>
    private static void ApplySurrogateFields(ProcessSurrogate s, FlowData args, string op)
    {
        s.ProcessName = ToStr(args.GetObj("processName"));
        // issues/152 ③（本栈形状是「含键即覆写」，空串/全空白同样落进 operator）：只认非空的显式值。
        // 空白档落进 operator 就是「死行」——getSurrogate 的 WHERE operator = ? 永不命中，
        // 台账看得见、待办永远不并人（spec 06 §2.5 空串＝缺键同档）。
        // save 路径的 op 形参已是归一值（缺省 user1，见 SurrogateSaveAsync），空白档保留它即可；
        // update 路径的 op 同样是归一值，但原授权人不能被空白值抹掉 ⇒ 空白档保留 s.Operator。
        if (args.ContainsKey("operator"))
        {
            var explicitOperator = PageQuery.NormalizeActorValue(args.GetObj("operator"));
            if (explicitOperator != null) s.Operator = explicitOperator;
        }
        // surrogate 列 NOT NULL（compose 现读）⇒ 缺键清空落空串，不能落 null；
        // 读侧把 null 与 '' 同档（spec 06 §processSurrogate/update 四腿清空）
        s.Surrogate = ToStr(args.GetObj("surrogate")) ?? "";
        s.StartTime = ParseTime(args.GetObj("startTime"));
        s.EndTime = ParseTime(args.GetObj("endTime"));
        // 写侧判据（06 §4.5 条款 5「写侧」，与读侧「只有 1 生效」同一套语义）：
        // · 缺键 / 显式 null → 1（save/update 参数表「enabled 默认 1」）；
        // · 空串 ""、"abc"、"1x" 等解析不出整数的脏值 → 0（不得当启用），且不得抛错；
        // · 布尔按 true→1 / false→0 —— 必须先拦一层：ToInt 走 ToString() 得到 "True"，
        //   TryParse 失败会把它落成 0，与契约方向相反。
        // 对齐 Java `enabledArg == null ? 1 : toInt(enabledArg, 0)` 与 PHP `SurrogateRule::normalizeEnabledArg`；
        // 原先 `ToInt(enabled, 1)` 让脏值静默变启用，与 PHP 方向相反（跨栈双仓同答案门禁红点）。
        var enabledArg = args.GetObj("enabled");
        s.Enabled = enabledArg switch
        {
            null => 1,
            bool b => b ? 1 : 0,
            _ => ToInt(enabledArg, 0),
        };
        s.UpdateUser = op;
    }

    private async Task<Dictionary<string, object?>> SurrogateRemoveAsync(FlowData args)
    {
        foreach (var id in IdListArgs(args))
        {
            await Ext().RemoveSurrogateAsync(id);
        }
        return Ok();
    }
}
