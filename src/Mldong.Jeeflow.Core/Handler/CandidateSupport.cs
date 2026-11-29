using System.Text.RegularExpressions;

namespace Mldong.Jeeflow.Core;

/// <summary>
/// 候选人处理类共享判据（issues/260，对齐 Java CandidateSupport）。
/// 值解析只认 null／trim 后空串为空；字符串拆英文逗号，数组与集合逐元素读取且不二次拆。
/// </summary>
public static class CandidateSupport
{
    private static readonly Regex NumberSuffix = new("^(.+?)_(\\d+)$", RegexOptions.Compiled);

    /// <summary>用户 ID 列表转候选人；空值丢弃，顺序保持。</summary>
    public static List<Candidate> ToCandidates(IEnumerable<string?>? userIds)
    {
        var result = new List<Candidate>();
        if (userIds == null) return result;
        foreach (var userId in userIds)
        {
            var id = Trim(userId);
            if (id.Length > 0) result.Add(new Candidate(id, id, "user"));
        }
        return result;
    }

    /// <summary>
    /// 逗号串／数组／集合／标量统一解析：trim 后丢空，保留 "0"，按首次出现顺序去重。
    /// 数组元素不再二次拆逗号；字典没有单值语义，整体忽略。
    /// </summary>
    public static List<string> SplitValues(object? value)
    {
        var result = new List<string>();
        if (value == null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(object? item)
        {
            var text = Trim(item);
            if (text.Length > 0 && seen.Add(text)) result.Add(text);
        }

        if (value is string text)
        {
            foreach (var item in text.Split(',')) Add(item);
        }
        else if (value is System.Collections.IDictionary)
        {
            // 字典不能作为一个用户／岗位／部门值，避免落成 CLR 类型名。
        }
        else if (value is System.Collections.IEnumerable items)
        {
            foreach (var item in items) Add(item);
        }
        else
        {
            Add(value);
        }
        return result;
    }

    /// <summary>
    /// 表单字段四档查找，顺序即优先级；键存在即命中，值为 null 也命中：
    /// f_&lt;nodeKey&gt;、&lt;nodeKey&gt;、最后一个 # 右侧字段（裸名再 f_）、
    /// 惰性数字后缀 base（f_ 再裸名）。
    /// </summary>
    public static object? FindFieldValue(FlowData? args, string? nodeKey)
    {
        if (args == null || string.IsNullOrEmpty(nodeKey)) return null;
        if (args.TryGetValue("f_" + nodeKey, out var prefixed)) return prefixed;
        if (args.TryGetValue(nodeKey, out var bare)) return bare;

        var hash = nodeKey.LastIndexOf('#');
        if (hash >= 0 && hash < nodeKey.Length - 1)
        {
            var field = nodeKey[(hash + 1)..];
            if (args.TryGetValue(field, out var rightBare)) return rightBare;
            if (args.TryGetValue("f_" + field, out var rightPrefixed)) return rightPrefixed;
        }

        var match = NumberSuffix.Match(nodeKey);
        if (match.Success)
        {
            var baseName = match.Groups[1].Value;
            if (args.TryGetValue("f_" + baseName, out var basePrefixed)) return basePrefixed;
            if (args.TryGetValue(baseName, out var baseBare)) return baseBare;
        }
        return null;
    }

    /// <summary>目标节点是否配置了候选源；用于区分“未配置”与“配置后解析为空”。</summary>
    public static bool HasCandidateSource(TaskModel? model)
    {
        if (model == null) return false;
        if (SplitValues(Value(model, "candidateUsers")).Count > 0
            || SplitValues(Value(model, "candidateGroups")).Count > 0
            || SplitValues(model.CandidatePosts).Count > 0
            || SplitValues(model.CandidateDeptIds).Count > 0)
            return true;

        var handler = model.CandidateHandlerName;
        return !string.IsNullOrWhiteSpace(handler);
    }

    private static object? Value(TaskModel model, string key) =>
        model.Ext.TryGetValue(key, out var value) ? value : null;

    private static string Trim(object? value)
    {
        if (value == null) return "";
        if (value is System.IFormattable formattable)
            return formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture)?.Trim() ?? "";
        return value.ToString()?.Trim() ?? "";
    }
}
