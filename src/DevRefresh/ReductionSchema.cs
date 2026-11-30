using System.Text.RegularExpressions;

namespace DevRefresh;

internal static class ReductionSchema
{
    // Use the same links for validation and deletion, including currently empty child tables.
    internal static IEnumerable<(AnalyzedTable Source,string Column,AnalyzedTable Target,string? TypeColumn)> MasterLinks(
        IEnumerable<AnalyzedTable> tables,IReadOnlyCollection<AnalyzedTable> masters)
    {
        foreach(var source in tables.Where(t=>(t.Role is "Part" or "Changes" or "Journal") && !ReductionExecutor.IsRegister(t)))
        foreach(var column in source.Columns.Where(c=>c.SqlType=="binary"&&c.Length==16&&c.Name.EndsWith("RRef",StringComparison.OrdinalIgnoreCase)))
        {
            if(column.Name=="_IDRRef" && source.Role=="Part")continue;
            var field=source.Fields.FirstOrDefault(f=>f.Column.Equals(column.Name,StringComparison.OrdinalIgnoreCase));
            var linked=source.Role=="Part"&&field?.Name=="Ссылка"
                || source.Role=="Changes"&&column.Name=="_IDRRef" || source.Role=="Journal"&&column.Name=="_DocumentRRef";
            if(!linked)continue;
            var match=field is null?Match.Empty:Regex.Match(field.LogicalType,@"^entity\((\d+)\)$");
            var type=match.Success?int.Parse(match.Groups[1].Value):0;
            var candidate=column.Name.EndsWith("RRRef",StringComparison.OrdinalIgnoreCase)?column.Name[..^5]+"RTRef":column.Name[..^4]+"TRef";
            var typeColumn=source.Columns.Any(c=>c.Name.Equals(candidate,StringComparison.OrdinalIgnoreCase))?candidate:null;
            foreach(var target in masters.Where(t=>type==0 || t.TypeCode==type))
                yield return (source,column.Name,target,typeColumn);
        }
    }

    private static Dictionary<string,AnalyzedTable> Scope(AnalysisData analysis,ReductionRule[] rules)
    {
        var keys=rules.Select(rule=>rule.Key).ToHashSet(StringComparer.Ordinal);
        var selected=analysis.Tables.Where(table=>keys.Contains(table.Key)).ToArray();
        var scope=selected.ToDictionary(table=>table.Key,StringComparer.Ordinal);
        var parents=selected.Where(table=>table.DateParentKey is not null && rules.Any(rule=>rule.Key==table.Key && rule.Before is not null))
            .Select(table=>table.DateParentKey).ToHashSet(StringComparer.Ordinal);
        var registers=selected.Where(table=>table.Role=="Main" && ReductionExecutor.IsRegister(table)).Select(table=>table.Key).ToHashSet(StringComparer.Ordinal);
        foreach(var table in analysis.Tables.Where(table=>parents.Contains(table.Key)
            || registers.Contains(table.RootKey) && table.Role is "Totals" or "DimValues" or "Changes" or "SliceFirst" or "SliceLast"))
            scope[table.Key]=table;
        var masters=selected.Where(ReductionExecutor.Master).ToArray();
        foreach(var link in MasterLinks(analysis.Tables,masters))scope[link.Source.Key]=link.Source;
        return scope;
    }

    private static bool Same(AnalyzedTable left,AnalyzedTable right) =>
        left.Schema==right.Schema && left.Table==right.Table && left.Kind==right.Kind && left.RootKey==right.RootKey
        && left.Role==right.Role && left.TypeCode==right.TypeCode && left.CanSelect==right.CanSelect
        && left.DateColumn==right.DateColumn && left.DateParentKey==right.DateParentKey
        && left.ParentLinkColumn==right.ParentLinkColumn && left.YearOffset==right.YearOffset
        && left.Keys.SequenceEqual(right.Keys,StringComparer.Ordinal)
        && left.Columns.OrderBy(column=>column.Name,StringComparer.Ordinal).SequenceEqual(right.Columns.OrderBy(column=>column.Name,StringComparer.Ordinal))
        && left.Fields.OrderBy(field=>field.Column,StringComparer.Ordinal).ThenBy(field=>field.Name,StringComparer.Ordinal)
            .SequenceEqual(right.Fields.OrderBy(field=>field.Column,StringComparer.Ordinal).ThenBy(field=>field.Name,StringComparer.Ordinal));

    internal static string? Difference(AnalysisData original,AnalysisData current,ReductionRule[] rules)
    {
        if(original.Configuration!=current.Configuration)return "Конфигурация бэкапа отличается от конфигурации профиля.";
        var before=Scope(original,rules);var after=Scope(current,rules);
        foreach(var key in before.Keys.Union(after.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if(!before.TryGetValue(key,out var previous))
                return $"Добавлена связанная таблица «{after[key].LogicalName}» ({after[key].Schema}.{after[key].Table}).";
            if(!after.TryGetValue(key,out var fresh))
                return current.Tables.Any(table=>table.Key==key)
                    ? $"Связь таблицы сокращения «{previous.LogicalName}» ({previous.Schema}.{previous.Table}) изменилась."
                    : $"Отсутствует таблица сокращения «{previous.LogicalName}» ({previous.Schema}.{previous.Table}).";
            if(!Same(previous,fresh))return $"Структура таблицы сокращения «{fresh.LogicalName}» ({fresh.Schema}.{fresh.Table}) изменилась.";
        }
        return null;
    }
}
